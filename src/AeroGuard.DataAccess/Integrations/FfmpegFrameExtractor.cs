using System.Diagnostics;
using System.Globalization;
using AeroGuard.Business.Media;

namespace AeroGuard.DataAccess.Integrations;

public class FrameExtractionOptions
{
    public const string Section = "FrameExtraction";

    /// <summary>Absolute path to an approved ffmpeg executable. Empty = engine unavailable (videos become Blocked).</summary>
    public string FfmpegPath { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 900;
    public bool WorkerEnabled { get; set; } = true;
}

/// <summary>
/// FFmpeg CLI engine (proposed). Selects one frame per interval and uses the showinfo filter to record each
/// frame's exact presentation timestamp. Only runs a binary explicitly configured by the operator.
/// </summary>
public class FfmpegFrameExtractor(FrameExtractionOptions options) : IVideoFrameExtractor
{
    public string EngineName => "ffmpeg-cli";

    public bool IsAvailable =>
        !string.IsNullOrWhiteSpace(options.FfmpegPath) && Path.IsPathFullyQualified(options.FfmpegPath) && File.Exists(options.FfmpegPath);

    public async Task<IReadOnlyList<ExtractedFrame>> ExtractAsync(string videoPath, int intervalMs, string outputDirectory, CancellationToken ct)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("FFmpeg is not configured.");

        var seconds = (intervalMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        var start = new ProcessStartInfo(options.FfmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // ArgumentList avoids shell parsing; the file paths are server-generated.
        foreach (var arg in new[]
                 {
                     "-hide_banner", "-nostdin", "-loglevel", "info", "-i", videoPath,
                     "-vf", $"select='isnan(prev_selected_t)+gte(t-prev_selected_t,{seconds})',showinfo",
                     // -fps_mode replaces -vsync (deprecated in FFmpeg 5.1, removed by 9.0: "Unrecognized option 'vsync'").
                     "-fps_mode", "vfr", "-f", "image2", Path.Combine(outputDirectory, "frame_%06d.png"),
                 })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg could not be started.");
        var stderr = new List<string>();
        var errorTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(ct) is { } line)
                stderr.Add(line);
        }, ct);
        var outputTask = process.StandardOutput.ReadToEndAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Frame extraction timed out.");
        }
        await Task.WhenAll(errorTask, outputTask);

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg exited with code {process.ExitCode}.");

        var timestamps = FfmpegShowInfo.ParseTimestampsMs(stderr);
        var files = Directory.GetFiles(outputDirectory, "frame_*.png").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        if (files.Length != timestamps.Count)
            throw new InvalidOperationException($"FFmpeg produced {files.Length} frames but reported {timestamps.Count} timestamps.");

        return files.Select((file, i) => new ExtractedFrame(i, timestamps[i], file)).ToList();
    }
}
