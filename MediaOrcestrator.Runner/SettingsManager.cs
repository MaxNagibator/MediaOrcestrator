using System.Collections.Concurrent;
using System.Text;

namespace MediaOrcestrator.Runner;

public sealed class SettingsManager
{
    public const string UploadIntervalMinutesKey = "upload_interval_minutes";
    public const string FfmpegCpuLimitPercentKey = "ffmpeg_cpu_limit_percent";

    private readonly string _settingsPath;

    private readonly ConcurrentDictionary<string, string> _settings;

    public SettingsManager(string settingsPath)
    {
        _settingsPath = settingsPath;
        _settings = new(StringComparer.OrdinalIgnoreCase);

        LoadSettings();
    }

    public string SettingsDirectory => Path.GetDirectoryName(Path.GetFullPath(_settingsPath)) ?? AppContext.BaseDirectory;

    public string? GetStringValue(string key)
    {
        return _settings.GetValueOrDefault(key);
    }

    public void SetValue(string key, string value)
    {
        _settings[key] = value;
        SaveSettings();
    }

    public int GetUploadIntervalMinutes()
    {
        var value = GetStringValue(UploadIntervalMinutesKey);
        return int.TryParse(value, out var minutes) && minutes >= 0
            ? Math.Min(minutes, 1440)
            : 0;
    }

    public int GetFfmpegCpuLimitPercent()
    {
        return int.TryParse(GetStringValue(FfmpegCpuLimitPercentKey), out var percent) && percent is >= 0 and <= 100
            ? percent
            : 50;
    }

    private void LoadSettings()
    {
        if (!File.Exists(_settingsPath))
        {
            return;
        }

        var settingsLines = File.ReadAllLines(_settingsPath);
        foreach (var line in settingsLines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                _settings[parts[0]] = parts[1];
            }
        }
    }

    private void SaveSettings()
    {
        var saveFileOutPut = new StringBuilder();
        foreach (var kv in _settings)
        {
            saveFileOutPut.AppendLine($"{kv.Key} {kv.Value}");
        }

        File.WriteAllText(_settingsPath, saveFileOutPut.ToString());
    }
}
