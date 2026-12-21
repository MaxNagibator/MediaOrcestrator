using MediaOrcestrator.Modules;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;
using YoutubeExplode;
using YoutubeExplode.Channels;
using YoutubeExplode.Common;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;

namespace MediaOrcestrator.Youtube;

internal sealed class YoutubeExplodeReadService(
    IHttpClientFactory httpClientFactory,
    ILogger<YoutubeExplodeReadService> logger)
{
    public async Task<string?> GetChannelIdAsync(
        string channelUrl,
        CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient(YoutubeServiceFactory.ApiClientName);
        var client = new YoutubeClient(httpClient);

        logger.ResolvingChannel(channelUrl);

        var channel = await ChannelUrlResolver.ResolveAsync<Channel>(channelUrl,
            async id => await client.Channels.GetAsync(new(id), cancellationToken),
            async slug => await client.Channels.GetBySlugAsync(new(slug), cancellationToken),
            async handle => await client.Channels.GetByHandleAsync(new(handle), cancellationToken),
            async userName => await client.Channels.GetByUserAsync(new(userName), cancellationToken));

        if (channel is not null)
        {
            logger.ChannelResolved(channel.Title, channel.Id.Value);
            return channel.Id.Value;
        }

        logger.ChannelResolveFailed(channelUrl);
        return null;
    }

    public async IAsyncEnumerable<MediaDto> GetMediaAsync(
        string channelId,
        bool isFull,
        IYoutubeChannelStreamsReader? streamsFallback,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var streamIds = streamsFallback is not null
            ? await GetStreamIdsAsync(channelId, streamsFallback, cancellationToken)
            : new HashSet<string>();

        using var httpClient = httpClientFactory.CreateClient(YoutubeServiceFactory.ApiClientName);
        var client = new YoutubeClient(httpClient);

        var uploads = client.Channels.GetUploadsAsync(new(channelId), cancellationToken);

        await foreach (var video in uploads)
        {
            logger.ProcessingVideo(video.Title, video.Id.Value);

            if (streamIds.Contains(video.Id.Value))
            {
                yield return MediaDtoFactory.CreateExcluded(video.Id.Value, video.Title);
            }
            else if (isFull)
            {
                var fullVideo = await client.Videos.GetAsync(video.Id, cancellationToken);
                yield return CreateFullMediaDto(fullVideo);
            }
            else
            {
                yield return CreateBasicMediaDto(video);
            }
        }
    }

    internal async Task<IReadOnlySet<string>> GetStreamIdsAsync(
        string channelId,
        IYoutubeChannelStreamsReader streamsFallback,
        CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient(YoutubeServiceFactory.ApiClientName);
        var client = new YoutubeClient(httpClient);

        var streamsPlaylistId = new PlaylistId("UULV" + channelId[2..]);
        var streamIds = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            await foreach (var video in client.Playlists.GetVideosAsync(streamsPlaylistId, cancellationToken))
            {
                streamIds.Add(video.Id.Value);
            }
        }
        catch (PlaylistUnavailableException) when (streamIds.Count == 0)
        {
            logger.StreamsPlaylistUnavailable(channelId);
            return await streamsFallback.GetChannelStreamIdsAsync(channelId, cancellationToken);
        }

        return streamIds;
    }

    public async Task<MediaDto?> GetVideoByIdAsync(
        string videoId,
        CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient(YoutubeServiceFactory.ApiClientName);
        var client = new YoutubeClient(httpClient);

        var video = await client.Videos.GetAsync(videoId, cancellationToken);
        return video is not null ? CreateFullMediaDto(video) : null;
    }

    private static MediaDto CreateFullMediaDto(
        Video video,
        string? tempDataPath = null)
    {
        var previewUrl = video.Thumbnails.TryGetWithHighestResolution()?.Url ?? "";

        return MediaDtoFactory.CreateFull(video.Id.Value,
            video.Title,
            video.Url,
            previewUrl,
            video.Description,
            video.Duration,
            video.Author.ChannelTitle,
            video.UploadDate.ToString("O"),
            video.Engagement.ViewCount,
            tempDataPath);
    }

    private static MediaDto CreateBasicMediaDto(PlaylistVideo video)
    {
        var previewUrl = video.Thumbnails.TryGetWithHighestResolution()?.Url ?? "";

        return MediaDtoFactory.CreateBasic(video.Id.Value,
            video.Title,
            video.Url,
            previewUrl,
            video.Duration,
            video.Author.ChannelTitle);
    }
}
