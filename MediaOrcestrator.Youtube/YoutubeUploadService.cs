using System.Globalization;
using Google.Apis.Upload;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using MediaOrcestrator.Modules;
using Microsoft.Extensions.Logging;
using UploadProgress = MediaOrcestrator.Modules.UploadProgress;

namespace MediaOrcestrator.Youtube;

internal sealed class YoutubeUploadService(ILogger<YoutubeUploadService> logger)
{
    public async Task<UploadResult> UploadVideoAsync(
        YouTubeService service,
        MediaDto media,
        Dictionary<string, string> settings,
        IProgress<UploadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var filePath = media.TempDataPath;

        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            return new()
            {
                Status = MediaStatusHelper.GetById(MediaStatus.Error),
                Message = $"Файл видео не найден: {filePath}",
            };
        }

        var video = CreateVideoResource(media, settings);
        var uploadBytesPerSecond = SpeedLimitHelper.ParseUploadBytesPerSecond(settings);

        logger.UploadStart(media.Title, video.Status?.PrivacyStatus);

        await using var rawFileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read);
        await using var throttledStream = new ThrottledStream(rawFileStream, uploadBytesPerSecond);
        var request = service.Videos.Insert(video, "snippet,status", throttledStream, "video/*");

        request.ChunkSize = rawFileStream.Length switch
        {
            < 10 * 1024 * 1024 => ResumableUpload.MinimumChunkSize * 4,
            < 100 * 1024 * 1024 => ResumableUpload.MinimumChunkSize * 16,
            _ => ResumableUpload.MinimumChunkSize * 40,
        };

        var bucketedProgress = UploadProgressLogger.CreateBucketed(logger, media.Id, external: progress);

        request.ProgressChanged += progress =>
        {
            if (progress.Status != UploadStatus.Uploading)
            {
                return;
            }

            var percent = rawFileStream.Length > 0
                ? (double)progress.BytesSent / rawFileStream.Length
                : 0;

            bucketedProgress.Report(percent);
        };

        var response = await request.UploadAsync(cancellationToken);

        if (response.Status == UploadStatus.Failed)
        {
            var errorMessage = response.Exception?.Message ?? "Неизвестная ошибка";

            if (IsUploadLimitError(errorMessage))
            {
                logger.QuotaExceeded();

                throw new NonRetriableException("Превышена квота YouTube API (лимит ~6 видео/день)",
                    response.Exception ?? new InvalidOperationException(errorMessage));
            }

            logger.UploadFailed(errorMessage);

            return new()
            {
                Status = MediaStatusHelper.GetById(MediaStatus.Error),
                Message = errorMessage,
            };
        }

        var uploadedVideo = request.ResponseBody;
        logger.UploadCompleted(uploadedVideo.Id);

        var warnings = new List<string>();
        if (video.Status?.PublishAtRaw is { } scheduledAt &&
            (!DateTimeOffset.TryParse(scheduledAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var expected) ||
             !DateTimeOffset.TryParse(uploadedVideo.Status?.PublishAtRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var actual) ||
             expected != actual))
        {
            warnings.Add("YouTube не подтвердил время публикации.");
        }

        if (!string.IsNullOrEmpty(media.TempPreviewPath) && File.Exists(media.TempPreviewPath))
        {
            try
            {
                if (settings.GetValueOrDefault("wait_for_thumbnail_processing") == "true")
                    await WaitForProcessingAsync(service, uploadedVideo.Id, cancellationToken);

                var thumbnailError = await UploadThumbnailAsync(service, uploadedVideo.Id, media.TempPreviewPath, cancellationToken);
                if (thumbnailError != null)
                    warnings.Add($"Ошибка загрузки обложки: {thumbnailError}");
            }
            catch (OperationCanceledException) when (settings.GetValueOrDefault("wait_for_thumbnail_processing") == "true")
            {
                warnings.Add("Ролик загружен, установка обложки отменена.");
            }

            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.ThumbnailUploadFailed(uploadedVideo.Id, ex.Message);
                warnings.Add($"Ошибка загрузки обложки: {ex.Message}");
            }
        }

        return new()
        {
            Status = MediaStatusHelper.Ok(),
            Id = uploadedVideo.Id,
            Message = warnings.Count > 0 ? string.Join(" ", warnings) : null,
        };
    }


    public async Task<UploadResult> UpdateVideoAsync(
        YouTubeService service,
        string externalId,
        MediaDto tempMedia,
        Dictionary<string, string> settings,
        CancellationToken cancellationToken)
    {
        logger.UpdateStart(externalId);

        var listRequest = service.Videos.List("snippet,status");
        listRequest.Id = externalId;
        var listResponse = await listRequest.ExecuteAsync(cancellationToken);

        var video = listResponse.Items?.FirstOrDefault();

        if (video is null)
        {
            return new()
            {
                Status = MediaStatusHelper.GetById(MediaStatus.Error),
                Message = $"Видео не найдено на YouTube: {externalId}",
            };
        }

        if (!string.IsNullOrEmpty(tempMedia.Title))
        {
            video.Snippet.Title = tempMedia.Title;
        }

        if (!string.IsNullOrEmpty(tempMedia.Description))
        {
            video.Snippet.Description = tempMedia.Description;
        }

        var updateRequest = service.Videos.Update(video, "snippet,status");
        var updated = await updateRequest.ExecuteAsync(cancellationToken);

        logger.UpdateCompleted(externalId);

        if (!string.IsNullOrEmpty(tempMedia.TempPreviewPath) && File.Exists(tempMedia.TempPreviewPath))
        {
            await UploadThumbnailAsync(service, externalId, tempMedia.TempPreviewPath, cancellationToken);
        }

        return new()
        {
            Status = MediaStatusHelper.Ok(),
            Id = externalId,
            ConfirmedTitle = updated?.Snippet?.Title,
        };
    }

    private static bool IsUploadLimitError(string errorMessage)
    {
        return errorMessage.Contains("quotaExceeded", StringComparison.OrdinalIgnoreCase)
               || errorMessage.Contains("uploadLimitExceeded", StringComparison.OrdinalIgnoreCase)
               || errorMessage.Contains("number of videos they may upload", StringComparison.OrdinalIgnoreCase);
    }

    private static Video CreateVideoResource(
        MediaDto media,
        Dictionary<string, string> settings)
    {
        var privacyStatus = settings.GetValueOrDefault("privacy_status", "private");
        var publishAt = ParsePublishAt(settings.GetValueOrDefault("publish_at"));

        if (publishAt.HasValue)
        {
            privacyStatus = "private";
        }

        var tags = settings.GetValueOrDefault("tags");
        var categoryId = settings.GetValueOrDefault("category_id");

        return new()
        {
            Snippet = new()
            {
                Title = media.Title,
                Description = media.Description ?? "",
                Tags = ParseTags(tags),
                CategoryId = string.IsNullOrEmpty(categoryId) ? null : categoryId,
            },
            Status = new()
            {
                PrivacyStatus = privacyStatus,
                PublishAtRaw = publishAt?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            },
        };
    }

    private static DateTime? ParsePublishAt(string? publishAt)
    {
        if (string.IsNullOrWhiteSpace(publishAt))
        {
            return null;
        }

        if (DateTimeOffset.TryParseExact(publishAt, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var absolute))
        {
            if (absolute <= DateTimeOffset.Now)
                throw new InvalidOperationException("Дата публикации должна быть в будущем.");

            return absolute.UtcDateTime;
        }

        if (publishAt.StartsWith('+') && int.TryParse(publishAt.AsSpan(1), out var relativeHours))
        {
            return DateTime.Now.AddHours(relativeHours);
        }

        if (!TimeOnly.TryParseExact(publishAt, "H:mm", out var time))
        {
            return null;
        }

        var today = DateTime.Today.Add(time.ToTimeSpan());
        return today > DateTime.Now ? today : today.AddDays(1);
    }

    private static List<string>? ParseTags(string? tags)
    {
        if (string.IsNullOrWhiteSpace(tags))
        {
            return null;
        }

        var parsed = tags
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length > 0)
            .ToList();

        return parsed.Count > 0 ? parsed : null;
    }

    private static async Task WaitForProcessingAsync(
        YouTubeService service,
        string videoId,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        try
        {
            while (true)
            {
                var request = service.Videos.List("processingDetails");
                request.Id = videoId;
                var response = await request.ExecuteAsync(timeout.Token);
                var status = response.Items?.FirstOrDefault()?.ProcessingDetails?.ProcessingStatus;

                switch (status)
                {
                    case "succeeded":
                        return;
                    case "failed":
                    case "terminated":
                        throw new InvalidOperationException($"Обработка видео завершилась со статусом {status}.");
                }

                await Task.Delay(TimeSpan.FromSeconds(10), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("YouTube не завершил обработку видео за 5 минут.");
        }
    }


    private async Task<string?> UploadThumbnailAsync(
        YouTubeService service,
        string videoId,
        string thumbnailPath,
        CancellationToken cancellationToken)
    {
        logger.ThumbnailUploadStart(videoId);

        var contentType = Path.GetExtension(thumbnailPath).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".gif" => "image/gif",
            _ => "image/jpeg",
        };

        await using var thumbStream = new FileStream(thumbnailPath, FileMode.Open, FileAccess.Read);
        var thumbRequest = service.Thumbnails.Set(videoId, thumbStream, contentType);
        var thumbResponse = await thumbRequest.UploadAsync(cancellationToken);

        if (thumbResponse.Status == UploadStatus.Failed)
        {
            logger.ThumbnailUploadFailed(videoId, thumbResponse.Exception?.Message);
            return thumbResponse.Exception?.Message ?? "YouTube отклонил обложку.";
        }
        else
        {
            logger.ThumbnailUploaded(videoId);
            return null;
        }
    }
}
