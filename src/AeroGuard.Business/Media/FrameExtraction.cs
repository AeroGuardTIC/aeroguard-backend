using System.Globalization;
using System.Text.RegularExpressions;

namespace AeroGuard.Business.Media;

/// <summary>One extracted still image. TimestampMs is the presentation time relative to the video start.</summary>
public record ExtractedFrame(int FrameIndex, long TimestampMs, string FilePath);

/// <summary>
/// Replaceable post-flight frame extraction engine (FFmpeg proposed, OpenCV alternative).
/// Implementations must never synthesize frames: if the engine is unavailable, IsAvailable is false.
/// </summary>
public interface IVideoFrameExtractor
{
    string EngineName { get; }
    bool IsAvailable { get; }

    Task<IReadOnlyList<ExtractedFrame>> ExtractAsync(string videoPath, int intervalMs, string outputDirectory, CancellationToken ct);
}

/// <summary>Durable media storage outside the web root. Keys are opaque and never exposed to clients.</summary>
public interface IMediaStorage
{
    /// <summary>Streams to a temporary object while hashing; stops as soon as maxBytes is exceeded.</summary>
    Task<StagedUpload> StageAsync(Stream source, long maxBytes, CancellationToken ct);
    Stream OpenStaged(StagedUpload staged);
    Task PromoteAsync(StagedUpload staged, string finalKey, CancellationToken ct);
    void DiscardStaged(StagedUpload staged);

    Task<(long Size, byte[] Sha256)> ImportFileAsync(string localPath, string finalKey, CancellationToken ct);
    Stream OpenRead(string key);
    string GetLocalPath(string key);
    string CreateWorkDirectory();
    void Delete(string key);
}

public record StagedUpload(string TempKey, long SizeBytes, byte[] Sha256, byte[] Header, bool Exceeded);

/// <summary>Parses FFmpeg "showinfo" output so each written frame keeps its exact video-relative timestamp.</summary>
public static partial class FfmpegShowInfo
{
    public static IReadOnlyList<long> ParseTimestampsMs(IEnumerable<string> stderrLines)
    {
        var result = new List<long>();
        foreach (var line in stderrLines)
        {
            if (!line.Contains("Parsed_showinfo", StringComparison.Ordinal))
                continue;
            var match = PtsTime().Match(line);
            if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                result.Add((long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero));
        }
        return result;
    }

    [GeneratedRegex(@"pts_time:\s*(-?[0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex PtsTime();
}
