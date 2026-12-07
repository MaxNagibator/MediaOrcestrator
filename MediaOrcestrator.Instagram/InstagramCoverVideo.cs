using System.Diagnostics;
using MediaOrcestrator.Modules;

namespace MediaOrcestrator.Instagram;

public sealed class InstagramCoverVideo(IToolPathProvider tools)
{
    public async Task CreateAsync(string videoPath, string coverPath, string outputPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ffmpeg = tools.GetToolPath(WellKnownTools.FFmpeg)
            ?? throw new InvalidOperationException("FFmpeg не найден. Установите его в разделе инструментов.");

        // Fit the cover to the source frame, then replace only frame zero.
        const string filter =
            "[1:v][0:v]scale2ref=w=iw:h=ih:force_original_aspect_ratio=decrease[cover][video];" +
            "[video]drawbox=color=black:t=fill:enable='eq(n,0)'[base];" +
            "[base][cover]overlay=x=(W-w)/2:y=(H-h)/2:enable='eq(n,0)'[out]";
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        string[] arguments =
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-n",
            "-i", videoPath, "-i", coverPath,
            "-filter_complex", filter, "-map", "[out]", "-map", "0:a:0?",
            "-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-ar", "48000", "-ac", "2", "-fps_mode", "passthrough",
            "-bf", "0", "-movflags", "+faststart", outputPath,
        ];
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Не удалось запустить FFmpeg.");
        var errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);

            await process.WaitForExitAsync();
            await errorTask;
            throw;
        }

        var error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg не смог подготовить Reel с обложкой: {error.Trim()}");
    }
}
