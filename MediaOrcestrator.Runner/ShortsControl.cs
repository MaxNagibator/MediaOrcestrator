using System.Diagnostics;
using System.Text.Json;
using MediaOrcestrator.Domain;
using MediaOrcestrator.Modules;

namespace MediaOrcestrator.Runner;

internal sealed class ShortsControl : UserControl
{
    private readonly Orcestrator _orcestrator;
    private readonly TextBox _folder = new() { Text = @"M:\записи\shorts", Width = 320 };
    private readonly ComboBox _channel = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly DateTimePicker _date = new()
    {
        Format = DateTimePickerFormat.Custom,
        CustomFormat = "dd.MM.yyyy HH:mm",
        Width = 155,
    };
    private readonly Button _upload = new() { Text = "В очередь на загрузку", AutoSize = true };
    private readonly Button _refresh = new() { Text = "Обновить", AutoSize = true };
    private readonly Button _browse = new() { Text = "Папка…", AutoSize = true };
    private readonly LinkLabel _link = new() { Text = "Открыть на YouTube", AutoSize = true, Enabled = false };
    private readonly Button _clear = new() { Text = "Очистить данные", AutoSize = true };
    private readonly LinkLabel _reveal = new() { Text = "Перейти в папку", AutoSize = true, Anchor = AnchorStyles.None };
    private readonly ContextMenuStrip _menu = new();
    private readonly Label _status = new() { AutoSize = true };
    private readonly PictureBox _preview = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
    private readonly DataGridView _list = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        MultiSelect = true,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
    };
    private readonly ActionHolder _actions;
    private readonly SemaphoreSlim _uploadSlot = new(1);
    private readonly Dictionary<string, ShortRow> _pending = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public ShortsControl(Orcestrator orcestrator, ActionHolder actions)
    {
        _orcestrator = orcestrator;
        _actions = actions;
        Dock = DockStyle.Fill;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new(6) };
        toolbar.Controls.AddRange([_folder, _browse, _refresh, _channel,
            new Label { Text = "Дата публикации (местная)", AutoSize = true, Margin = new(8, 7, 0, 0) },
            _date, _upload, _clear, _link]);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new(6) };
        footer.Controls.Add(_status);
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        content.ColumnStyles.Add(new(SizeType.Percent, 72));
        content.ColumnStyles.Add(new(SizeType.Percent, 28));
        content.Controls.Add(_list, 0, 0);
        var details = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        details.RowStyles.Add(new(SizeType.Percent, 100));
        details.RowStyles.Add(new(SizeType.AutoSize));
        details.Controls.Add(_preview, 0, 0);
        details.Controls.Add(_reveal, 0, 1);
        content.Controls.Add(details, 1, 0);
        Controls.Add(content);
        Controls.Add(footer);
        Controls.Add(toolbar);

        _list.Columns.Add("file", "Файл");
        _list.Columns.Add("title", "Название");
        _list.Columns.Add("status", "Загрузка");
        _list.Columns.Add("date", "План публикации");
        _date.Value = DateTime.Now.AddDays(1);
        var archive = _menu.Items.Add("Переместить в архив", null, (_, _) => ApplyToSelection(archive: true));
        _menu.Opening += (_, _) => archive.Enabled = CanModify(SelectedItems());
        _list.CellMouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || e.RowIndex < 0 || e.ColumnIndex < 0)
                return;

            var row = _list.Rows[e.RowIndex];
            if (!row.Selected)
            {
                _list.ClearSelection();
                _list.CurrentCell = row.Cells[e.ColumnIndex];
                row.Selected = true;
            }
        };
        _list.ContextMenuStrip = _menu;
        _clear.Click += (_, _) => ApplyToSelection(archive: false);
        _reveal.LinkClicked += (_, _) =>
        {
            if (Selected is not { } item)
                return;

            try
            {
                Process.Start("explorer.exe", $"/select,\"{item.Path}\"");
            }
            catch (Exception ex)
            {
                _status.Text = ex.Message;
            }
        };
        _list.SelectionChanged += (_, _) => ShowSelection();
        _channel.SelectedIndexChanged += (_, _) => UpdateButtons();
        _refresh.Click += (_, _) => RefreshList();
        _browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { SelectedPath = _folder.Text };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _folder.Text = dialog.SelectedPath;
                RefreshList();
            }
        };
        _upload.Click += async (_, _) => await UploadAsync();
        _link.LinkClicked += (_, _) => OpenVideo();
        UpdateButtons();
    }

    private ShortRow? Selected => _list.SelectedRows.Count == 1
        ? _list.SelectedRows[0].Tag as ShortRow
        : null;

    private ShortRow[] SelectedItems() =>
        _list.SelectedRows.Cast<DataGridViewRow>().Select(row => row.Tag).OfType<ShortRow>().ToArray();

    private static bool CanModify(ShortRow[] items) =>
        items.Length > 0 && items.All(item => item.QueueStatus == null);

    private void ApplyToSelection(bool archive)
    {
        var items = SelectedItems();
        if (!CanModify(items))
            return;

        if (!archive && MessageBox.Show(this,
                $"Удалить .upload.txt у выбранных роликов ({items.Length})? Видео останутся на YouTube.",
                "Очистить данные", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        var errors = new List<string>();
        foreach (var item in items)
        {
            try
            {
                if (archive)
                    MoveToArchive(item);
                else
                    File.Delete(item.UploadPath);
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(item.Path)} — {ex.Message}");
            }
        }

        RefreshList();
        if (errors.Count > 0)
            MessageBox.Show(this, string.Join(Environment.NewLine, errors), "Ошибки обработки",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static void MoveToArchive(ShortRow item)
    {
        var folder = Path.Combine(Path.GetDirectoryName(item.Path)!, "archive");
        Directory.CreateDirectory(folder);
        string[] paths = [item.Path, item.Path + ".data.txt", item.Path + ".preview.jpg", item.UploadPath];
        var moved = new Stack<(string Source, string Target)>();
        try
        {
            foreach (var source in paths)
            {
                var target = Path.Combine(folder, Path.GetFileName(source));
                if (File.Exists(target))
                    throw new IOException($"В архиве уже есть {Path.GetFileName(target)}.");

                if (source != item.Path && !File.Exists(source))
                    continue;

                File.Move(source, target);
                moved.Push((source, target));
            }
        }
        catch
        {
            while (moved.TryPop(out var file))
                File.Move(file.Target, file.Source);
            throw;
        }
    }

    public void Activate()
    {
        if (!_loaded)
            RefreshList();
    }

    private void RefreshList()
    {
        _loaded = true;
        var selectedPath = Selected?.Path;
        var selectedChannel = (_channel.SelectedItem as Source)?.Id;
        _list.Rows.Clear();
        try
        {
            var channels = _orcestrator.GetSources()
                .Where(source => !source.IsDisable && source.TypeId == "Youtube" && source.Type != null)
                .ToArray();
            _channel.DataSource = channels;
            var channel = channels.FirstOrDefault(source => source.Id == selectedChannel);
            if (channel != null)
                _channel.SelectedItem = channel;

            foreach (var path in Directory.EnumerateFiles(Path.GetFullPath(_folder.Text.Trim()), "*.mp4").Order())
            {
                var item = _pending.GetValueOrDefault(path) ?? ReadShort(path);
                var row = _list.Rows[_list.Rows.Add()];
                row.Tag = item;
                UpdateRow(row, item);
                if (path == selectedPath)
                    _list.CurrentCell = row.Cells[0];
            }

            _status.Text = channels.Length == 0 ? "Добавьте YouTube-канал в настройках источников." :
                $"Роликов: {_list.Rows.Count}";
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }

        ShowSelection();
    }

    private static ShortRow ReadShort(string path)
    {
        var item = new ShortRow(path);
        try
        {
            if (File.Exists(item.UploadPath))
            {
                item.Upload = JsonSerializer.Deserialize<ShortUpload>(File.ReadAllText(item.UploadPath))
                    ?? throw new InvalidDataException("Пустые метаданные загрузки.");
            }

            item.Title = File.ReadAllText(path + ".data.txt").Trim();
            if (item.Title.Length is 0 or > 100)
                item.Error = "Название должно содержать от 1 до 100 символов.";
        }
        catch (Exception ex)
        {
            item.Error = ex.Message;
        }

        return item;
    }

    private static void UpdateRow(DataGridViewRow row, ShortRow item)
    {
        row.Cells[0].Value = Path.GetFileName(item.Path);
        row.Cells[1].Value = item.Title;
        row.Cells[2].Value = item.QueueStatus ?? item.Error ?? (item.Upload?.YoutubeUrl != null
            ? "Загружен"
            : item.Upload != null ? "Загрузка требует проверки" : "Готов к загрузке");
        row.Cells[3].Value = (item.QueuedDate ?? item.Upload?.PlannedPublishAt)?.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    }

    private void ShowSelection()
    {
        _preview.Image?.Dispose();
        _preview.Image = null;
        if (Selected is { } item)
        {
            if ((item.QueuedDate ?? item.Upload?.PlannedPublishAt) is { } date)
                _date.Value = date.LocalDateTime;

            var previewPath = item.Path + ".preview.jpg";
            if (File.Exists(previewPath))
            {
                try
                {
                    using var original = Image.FromFile(previewPath);
                    _preview.Image = new Bitmap(original);
                }
                catch (Exception ex)
                {
                    _status.Text = $"Ошибка превью: {ex.Message}";
                }
            }
        }

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var items = SelectedItems();
        _clear.Enabled = CanModify(items) && items.Any(item => File.Exists(item.UploadPath));
        _reveal.Enabled = Selected != null;
        _upload.Enabled = Selected is { Error: null, Upload: null, QueueStatus: null } && _channel.SelectedItem is Source;
        _date.Enabled = Selected is { Upload: null, QueueStatus: null };
        _link.Enabled = Selected?.Upload?.YoutubeUrl != null;
    }

    private async Task UploadAsync()
    {
        if (Selected is not { Error: null, Upload: null, QueueStatus: null } item ||
            _channel.SelectedItem is not Source channel)
            return;

        var planned = _date.Value;
        var upload = new ShortUpload(null, new DateTimeOffset(
            planned.Year, planned.Month, planned.Day, planned.Hour, planned.Minute, 0,
            TimeZoneInfo.Local.GetUtcOffset(planned)), channel.Id);
        if (upload.PlannedPublishAt <= DateTimeOffset.Now)
        {
            _status.Text = "Выберите будущую дату и время публикации.";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var action = _actions.Register($"Shorts: {item.Title}", "В очереди", 100, cancellation,
            subtitle: channel.Title, kind: ActionKind.Upload);
        item.QueuedDate = upload.PlannedPublishAt;
        item.QueueStatus = "В очереди";
        _pending.Add(item.Path, item);
        RefreshRow(item);
        var hasSlot = false;
        try
        {
            await _uploadSlot.WaitAsync(token);
            hasSlot = true;
            token.ThrowIfCancellationRequested();
            if (upload.PlannedPublishAt <= DateTimeOffset.Now)
                throw new InvalidOperationException("Время публикации прошло в очереди. Выберите новую дату.");

            action.Status = "Загрузка на YouTube";
            item.QueueStatus = action.Status;
            RefreshRow(item);
            using (var reservation = new FileStream(item.UploadPath, FileMode.CreateNew, FileAccess.Write))
            {
                item.Upload = upload;
                JsonSerializer.Serialize(reservation, upload);
            }

            var settings = new Dictionary<string, string>(channel.Settings) { ["privacy_status"] = "private" };
            settings["wait_for_thumbnail_processing"] = "true";
            settings["publish_at"] = upload.PlannedPublishAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

            var progress = new Progress<UploadProgress>(value => action.SetProgress((int)Math.Clamp(value.Percent, 0, 100)));
            var result = await channel.Type.UploadAsync(new MediaDto
            {
                Id = Path.GetFileName(item.Path),
                Title = item.Title,
                TempDataPath = item.Path,
                TempPreviewPath = item.Path + ".preview.jpg",
            }, settings, progress, token);

            if (string.IsNullOrWhiteSpace(result.Id))
                throw new InvalidOperationException(result.Message ?? "YouTube не вернул идентификатор ролика.");

            var url = $"https://www.youtube.com/shorts/{Uri.EscapeDataString(result.Id)}";
            item.Upload = upload with { YoutubeUrl = url };
            var temporaryPath = item.UploadPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(item.Upload));
            File.Move(temporaryPath, item.UploadPath, overwrite: true);
            action.SetProgress(100);
            action.Finish(result.Message ?? "Ролик загружен. Дата публикации сохранена.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            action.MarkCancelled();
        }
        catch (Exception ex)
        {
            var message = item.Upload switch
            {
                { YoutubeUrl: { } url } => $"Ролик загружен ({url}), но запись файла не завершена. {ex.Message}",
                not null => $"Проверьте ролик в YouTube Studio перед повтором. {ex.Message}",
                _ => ex.Message,
            };
            action.Fail(message, ex);
        }
        finally
        {
            if (hasSlot)
                _uploadSlot.Release();

            _pending.Remove(item.Path);
            item.QueueStatus = null;
            item.QueuedDate = null;
            RefreshRow(item);
        }
    }

    private void RefreshRow(ShortRow item)
    {
        if (IsDisposed)
            return;

        foreach (DataGridViewRow row in _list.Rows)
        {
            if (ReferenceEquals(row.Tag, item))
            {
                UpdateRow(row, item);
                break;
            }
        }

        UpdateButtons();
    }


    private void OpenVideo()
    {
        if (Uri.TryCreate(Selected?.Upload?.YoutubeUrl, UriKind.Absolute, out var url) &&
            url.Scheme == "https" && url.Host == "www.youtube.com")
        {
            try
            {
                Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _status.Text = ex.Message;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _menu.Dispose();
            _preview.Image?.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class ShortRow(string path)
    {
        public string Path { get; } = path;
        public string UploadPath => Path + ".upload.txt";
        public string Title { get; set; } = "";
        public string? Error { get; set; }
        public ShortUpload? Upload { get; set; }
        public string? QueueStatus { get; set; }
        public DateTimeOffset? QueuedDate { get; set; }
    }

    private sealed record ShortUpload(string? YoutubeUrl, DateTimeOffset PlannedPublishAt, string ChannelId);
}
