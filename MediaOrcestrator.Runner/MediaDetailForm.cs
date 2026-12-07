using MediaOrcestrator.Domain;
using MediaOrcestrator.Domain.Comments;
using MediaOrcestrator.Modules;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp.PixelFormats;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MediaOrcestrator.Runner;

public partial class MediaDetailForm : Form
{
    private readonly ILogger? _logger;
    private readonly CommentsService? _commentsService;
    private readonly Orcestrator _orcestrator;
    private readonly ActionHolder _actionHolder;
    private readonly Media _media;
    private readonly Font _titleFont;
    private readonly Font _headerFont;
    private readonly Font _groupFont;
    private readonly Font _boldFont;
    private readonly Font _regularFont;
    private bool _commentsRendered;

    public MediaDetailForm(Media media, Orcestrator orcestrator, ActionHolder actionHolder, CommentsService? commentsService = null, ILogger? logger = null)
    {
        _logger = logger;
        _commentsService = commentsService;
        _orcestrator = orcestrator;
        _actionHolder = actionHolder;
        _media = media;
        InitializeComponent();

        _titleFont = new(Font.FontFamily, 11, FontStyle.Bold);
        _headerFont = new(Font.FontFamily, 10, FontStyle.Bold);
        _groupFont = new(Font.FontFamily, 9.5f, FontStyle.Bold);
        _boldFont = new(Font.FontFamily, 9, FontStyle.Bold);
        _regularFont = new(Font.FontFamily, 9, FontStyle.Regular);

        _logger?.LogDebug("Открытие окна деталей для медиа '{Title}' (Sources: {Count}, Metadata: {MetaCount})",
            media.Title, media.Sources.Count, media.Metadata.Count);

        Text = $"Подробная информация: {media.Title}";
        uiTitleLabel.Text = media.Title ?? "";
        uiTitleLabel.Font = _titleFont;
        uiDescriptionLabel.Text = media.Description ?? "";

        var sourceDict = orcestrator.GetSources().ToDictionary(s => s.Id);
        PopulateSources(media, sourceDict);
        TryLoadPreview(media);

        uiCommentsBrowser.FetchRequested += async (_, req) =>
        {
            await FetchForLinkAsync(req.SourceId, req.ExternalId);
            _commentsRendered = true;
            RenderComments();
        };

        uiTabControl.Selected += OnTabSelected;

        uiTitleLabel.ContextMenuStrip = CreateCopyMenu(uiTitleLabel);
        uiDescriptionLabel.ContextMenuStrip = CreateCopyMenu(uiDescriptionLabel);
        uiHeaderPanel_Resize(null, EventArgs.Empty);
    }

    private void OnTabSelected(object? sender, TabControlEventArgs e)
    {
        if (e.TabPage != uiCommentsTab || _commentsRendered)
        {
            return;
        }

        _commentsRendered = true;
        RenderComments();
    }

    private void uiHeaderPanel_Resize(object? sender, EventArgs e)
    {
        if (_titleFont == null)
        {
            return;
        }

        var padding = uiHeaderPanel.Padding;
        var contentWidth = uiHeaderPanel.ClientSize.Width - padding.Left - padding.Right;
        if (contentWidth > 217)
        {
            contentWidth = 217;
        }

        uiPreviewBox.Location = new(padding.Left, padding.Top);
        uiPreviewBox.Width = contentWidth;

        if (uiPreviewBox.Image != null)
        {
            var aspectRatio = (double)uiPreviewBox.Image.Height / uiPreviewBox.Image.Width;
            uiPreviewBox.Height = Math.Clamp((int)(contentWidth * aspectRatio), 100, 500);
        }

        uiTitleLabel.Location = new(padding.Left, uiPreviewBox.Bottom + 8);
        uiTitleLabel.Size = new(contentWidth, _titleFont.Height + 4);

        uiDescriptionLabel.Location = new(padding.Left, uiTitleLabel.Bottom + 4);
        uiDescriptionLabel.Size = new(contentWidth, _regularFont.Height * 2);

        var desiredHeight = uiDescriptionLabel.Bottom + padding.Bottom;
        if (Math.Abs(uiHeaderPanel.Height - desiredHeight) > 1)
        {
            uiHeaderPanel.Height = desiredHeight;
        }
    }

    private static Label CreateLabel(string text, Font font, Color? foreColor = null, string? copyValue = null)
    {
        var label = new Label
        {
            Text = text,
            Font = font,
            AutoSize = true,
            Padding = new(2),
        };

        if (foreColor.HasValue)
        {
            label.ForeColor = foreColor.Value;
        }

        label.ContextMenuStrip = CreateCopyMenu(label, copyValue);
        return label;
    }

    private static string FormatMetadataValue(MetadataItem meta)
    {
        if (string.IsNullOrEmpty(meta.Value) || string.IsNullOrEmpty(meta.DisplayType))
        {
            return meta.Value ?? "";
        }

        if (meta.DisplayType == "ByteSize" && long.TryParse(meta.Value, out var bytes))
        {
            return OptimizedMediaGridView.FormatFileSize(bytes);
        }

        if (meta.DisplayType == "Bitrate" && long.TryParse(meta.Value, out var bitsPerSecond))
        {
            return FormatBitrate(bitsPerSecond);
        }

        var targetType = Type.GetType(meta.DisplayType);
        if (targetType == null)
        {
            return meta.Value;
        }

        try
        {
            var converted = TypeDescriptor.GetConverter(targetType).ConvertFromInvariantString(meta.Value);
            return converted switch
            {
                DateTime dt => dt.ToString("g"),
                int n => n.ToString("N0"),
                long l => l.ToString("N0"),
                double d => d.ToString("N0"),
                _ => converted?.ToString() ?? meta.Value,
            };
        }
        catch (Exception)
        {
            return meta.Value;
        }
    }

    private static ContextMenuStrip CreateCopyMenu(Control control, string? copyValue = null)
    {
        var menu = new ContextMenuStrip();

        if (copyValue != null)
        {
            menu.Items.Add("Копировать значение", null, (_, _) => Clipboard.SetText(copyValue));
            menu.Items.Add("Копировать целиком", null, (_, _) => Clipboard.SetText(control.Text));
        }
        else
        {
            menu.Items.Add("Копировать", null, (_, _) => Clipboard.SetText(control.Text));
        }

        return menu;
    }

    private static string FormatBitrate(long bitsPerSecond)
    {
        if (bitsPerSecond < 1000)
        {
            return $"{bitsPerSecond} бит/с";
        }

        if (bitsPerSecond < 1_000_000)
        {
            return $"{bitsPerSecond / 1000.0:F0} Кбит/с";
        }

        return $"{bitsPerSecond / 1_000_000.0:F2} Мбит/с";
    }

    private static Bitmap DecodeBitmap(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, false);
            using var image = Image.FromStream(ms, false, false);
            return new(image);
        }
        catch
        {
            return DecodeBitmapViaImageSharp(bytes);
        }
    }

    private static Bitmap DecodeBitmapViaImageSharp(byte[] bytes)
    {
        using var image = SixLabors.ImageSharp.Image.Load<Bgra32>(bytes);
        var pixels = new byte[image.Width * image.Height * 4];
        image.CopyPixelDataTo(pixels);

        var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new(0, 0, image.Width, image.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var rowBytes = image.Width * 4;
            if (data.Stride == rowBytes)
            {
                Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            }
            else
            {
                for (var y = 0; y < image.Height; y++)
                {
                    Marshal.Copy(pixels, y * rowBytes, data.Scan0 + y * data.Stride, rowBytes);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return bitmap;
    }

    private void RenderComments()
    {
        if (_commentsService == null)
        {
            uiCommentsBrowser.Render(_orcestrator, []);
            return;
        }

        var aggregated = new List<CommentRecord>();
        foreach (var link in _media.Sources)
        {
            if (link is { SourceId: not null, ExternalId: not null })
            {
                aggregated.AddRange(_commentsService.GetCached(link));
            }
        }

        var ordered = aggregated.OrderByDescending(r => r.PublishedAt).ToList();
        uiCommentsBrowser.Render(_orcestrator, ordered);
    }

    private async Task FetchForLinkAsync(string sourceId, string externalId)
    {
        if (_commentsService == null)
        {
            return;
        }

        var source = _orcestrator.GetSources().FirstOrDefault(s => s.Id == sourceId);
        if (source is not { Type: ISupportsComments })
        {
            return;
        }

        var link = _media.Sources.FirstOrDefault(l => l.SourceId == sourceId && l.ExternalId == externalId);
        if (link == null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var action = _actionHolder.Register($"Комментарии: «{_media.Title}»", "Запущена", 1, cts, kind: ActionKind.Comments);

        Exception? failure = null;
        var cancelled = false;

        try
        {
            await Task.Run(async () =>
            {
                var count = await _commentsService.RefreshAsync(source, _media, link, null, cts.Token);
                action.Status = $"{source.TitleFull}: {count}";
            }, cts.Token);
        }
        catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            failure = ex;
            _logger?.LogError(ex, "Не удалось загрузить комментарии для «{Title}»", _media.Title);
        }
        finally
        {
            action.ProgressPlus();

            if (cancelled)
            {
                action.MarkCancelled("Отменено");
            }
            else if (failure != null)
            {
                action.Fail("Ошибка: " + failure.Message, failure);
            }
            else
            {
                action.Finish();
            }
        }
    }

    private void AdjustPreviewSize()
    {
        uiHeaderPanel_Resize(null, EventArgs.Empty);
    }

    private void TryLoadPreview(Media media)
    {
        foreach (var meta in media.Metadata.Where(m => m.Key == "PreviewUrl" && !string.IsNullOrEmpty(m.Value)))
        {
            var path = meta.Value;

            if (File.Exists(path))
            {
                _ = LoadLocalPreviewAsync(path);
                return;
            }

            if (!Uri.TryCreate(path, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            {
                continue;
            }

            _ = LoadOnlinePreviewAsync(path);
            return;
        }
    }

    private async Task LoadLocalPreviewAsync(string path)
    {
        try
        {
            var bitmap = await Task.Run(() => DecodeBitmap(File.ReadAllBytes(path)));
            ApplyPreview(bitmap);
            _logger?.LogDebug("Превью загружено: {Path}", path);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Не удалось загрузить превью: {Path}", path);
        }
    }

    private async Task LoadOnlinePreviewAsync(string url)
    {
        try
        {
            using var httpClient = new HttpClient();
            var data = await httpClient.GetByteArrayAsync(url);
            var bitmap = await Task.Run(() => DecodeBitmap(data));
            ApplyPreview(bitmap);
            _logger?.LogDebug("Онлайн превью загружено: {Url}", url);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Не удалось загрузить онлайн превью: {Url}", url);
        }
    }

    private void ApplyPreview(Bitmap bitmap)
    {
        if (IsDisposed)
        {
            bitmap.Dispose();
            return;
        }

        if (InvokeRequired)
        {
            BeginInvoke(() => ApplyPreview(bitmap));
            return;
        }

        uiPreviewBox.Image?.Dispose();
        uiPreviewBox.Image = bitmap;
        AdjustPreviewSize();
    }

    private void PopulateSources(Media media, Dictionary<string, Source> sourceDict)
    {
        uiContentPanel.SuspendLayout();
        try
        {
            PopulateSourcesCore(media, sourceDict);
        }
        finally
        {
            uiContentPanel.ResumeLayout(true);
        }
    }

    private void PopulateSourcesCore(Media media, Dictionary<string, Source> sourceDict)
    {
        if (media.Sources.Count == 0)
        {
            uiContentPanel.Controls.Add(new Label
            {
                Text = "Нет источников",
                ForeColor = Color.Gray,
                AutoSize = true,
                Padding = new(4),
            });

            return;
        }

        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
        };

        flow.SuspendLayout();

        flow.Resize += (_, _) =>
        {
            flow.SuspendLayout();
            var width = flow.ClientSize.Width - flow.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth;
            foreach (Control child in flow.Controls)
            {
                child.Width = Math.Max(100, width);
            }

            flow.ResumeLayout();
        };

        foreach (var sourceLink in media.Sources)
        {
            var source = sourceDict.GetValueOrDefault(sourceLink.SourceId);
            var sourceName = source?.TitleFull ?? sourceLink.SourceId;
            var status = MediaStatusHelper.GetById(sourceLink.Status);

            var groupBox = new GroupBox
            {
                Text = sourceName,
                Font = _groupFont,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowOnly,
                MinimumSize = new(0, 50),
                Padding = new(8, 4, 8, 8),
            };

            groupBox.SuspendLayout();

            var innerFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowOnly,
            };

            innerFlow.SuspendLayout();

            innerFlow.Controls.Add(CreateLabel($"{sourceLink.Title}",
                _boldFont,
                copyValue: sourceLink.Title));

            if (!string.IsNullOrEmpty(sourceLink.Description))
            {
                innerFlow.Controls.Add(CreateLabel($"Описание: {sourceLink.Description}",
                    _boldFont,
                    copyValue: sourceLink.Title));
            }

            innerFlow.Controls.Add(CreateLabel($"{status.IconText} {status.Text}",
                _boldFont,
                status.IconColor));

            innerFlow.Controls.Add(CreateLabel($"ID: {sourceLink.ExternalId}",
                _regularFont,
                Color.FromArgb(100, 100, 100),
                sourceLink.ExternalId));

            var sourceMetadata = media.Metadata
                .Where(m => m.SourceId == sourceLink.SourceId && m.Key != "PreviewUrl")
                .OrderBy(m => m.Key)
                .ToList();

            if (sourceMetadata.Count == 0)
            {
                innerFlow.Controls.Add(CreateLabel("(нет метаданных)",
                    _regularFont,
                    Color.Gray));
            }
            else
            {
                foreach (var meta in sourceMetadata)
                {
                    var displayName = meta.DisplayName ?? meta.Key;
                    var displayValue = FormatMetadataValue(meta);

                    innerFlow.Controls.Add(CreateLabel($"{displayName}: {displayValue}",
                        _regularFont, copyValue: displayValue));
                }
            }

            if (source?.Type != null && !string.IsNullOrEmpty(sourceLink.ExternalId))
            {
                var linkMetadata = media.Metadata.ForSource(source.Id);
                var uri = source.Type.GetExternalUri(sourceLink.ExternalId, source.Settings, linkMetadata);
                var resolver = source.Type as IExternalUriResolver;
                if (uri != null || resolver != null)
                {
                    var linkLabel = new LinkLabel
                    {
                        Text = source.TypeId == "Instagram" ? "Открыть в Instagram" : "Открыть",
                        Font = _regularFont,
                        AutoSize = true,
                        Padding = new(2),
                    };

                    linkLabel.LinkClicked += async (_, _) =>
                    {
                        linkLabel.Enabled = false;
                        try
                        {
                            var target = uri ?? await resolver!.ResolveExternalUriAsync(sourceLink.ExternalId, source.Settings);
                            Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
                        }
                        catch (Exception ex)
                        {
                            if (!IsDisposed)
                                MessageBox.Show(this, ex.Message, "Не удалось открыть публикацию",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                        finally
                        {
                            if (!linkLabel.IsDisposed)
                                linkLabel.Enabled = true;
                        }
                    };

                    innerFlow.Controls.Add(linkLabel);
                }
            }


            innerFlow.ResumeLayout(false);
            groupBox.Controls.Add(innerFlow);
            groupBox.ResumeLayout(false);
            flow.Controls.Add(groupBox);

            _logger?.LogDebug("Добавлен источник '{Source}': {MetaCount} метаданных",
                sourceName, sourceMetadata.Count);
        }

        flow.ResumeLayout(false);
        uiContentPanel.Controls.Add(flow);
    }
}
