using System.Buffers.Binary;
using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Analysis;

public static class AnalysisRules
{
    /// <summary>Pixel XYXY in the stored file's pixel grid, origin top-left, EXIF orientation not applied.</summary>
    public const string CoordinateFrame = "STORED_PIXEL_XYXY";

    /// <summary>AI service image limits (Exp10 contract MAX_BYTES / MAX_PIXELS; AG-TL-AI-INTEGRATION-20261211-01 option a).</summary>
    public const long AiMaxImageBytes = 12 * 1024 * 1024;
    public const long AiMaxImagePixels = 16_000_000;

    /// <summary>Null when the AI service accepts the image, otherwise a clear reason for the user.</summary>
    public static string? AiImageLimitError(long sizeBytes, int width, int height) =>
        sizeBytes > AiMaxImageBytes
            ? $"The image is {sizeBytes:N0} bytes; AI analysis accepts images up to 12 MiB ({AiMaxImageBytes:N0} bytes)."
            : (long)width * height > AiMaxImagePixels
                ? $"The image is {width}x{height} ({(long)width * height / 1e6:0.##} MP); AI analysis accepts images up to 16 megapixels."
                : null;

    /// <summary>Job aggregate from the latest attempt of every item.</summary>
    public static AnalysisJobState Aggregate(IReadOnlyCollection<AnalysisAttemptState> latest)
    {
        if (latest.Count == 0 || latest.All(s => s == AnalysisAttemptState.Queued))
            return AnalysisJobState.Queued;
        if (latest.Any(s => s is AnalysisAttemptState.Queued or AnalysisAttemptState.Processing))
            return AnalysisJobState.Processing;
        var completed = latest.Count(s => s == AnalysisAttemptState.Completed);
        return completed == latest.Count ? AnalysisJobState.Complete
            : completed == 0 ? AnalysisJobState.Failed
            : AnalysisJobState.Partial;
    }

    /// <summary>
    /// Rejects (never clamps) anything that is not a well-formed detection inside the image (S08 §08.8).
    /// Returns null when valid, otherwise a sanitized reason.
    /// </summary>
    public static string? Validate(InferenceResult? result, int width, int height, int maxDetections)
    {
        if (result?.Detections is null)
            return "The engine returned no detection list.";
        if (result.Detections.Count > maxDetections)
            return $"The engine returned {result.Detections.Count} detections; the limit is {maxDetections}.";
        if (!SafeLabel(result.ModelName, true) || !SafeLabel(result.ModelVersion, true))
            return "Model name/version is malformed.";

        var indexes = new HashSet<int>();
        foreach (var d in result.Detections)
        {
            if (d is null)
                return "A detection entry is null.";
            if (d.LocalIndex < 0 || !indexes.Add(d.LocalIndex))
                return $"Detection index {d.LocalIndex} is negative or duplicated.";
            if (d.ClassId < 0 || !SafeLabel(d.ClassName, false))
                return $"Detection {d.LocalIndex} has an invalid class.";
            if (!double.IsFinite(d.Confidence) || d.Confidence < 0 || d.Confidence > 1)
                return $"Detection {d.LocalIndex} confidence must be a finite value in [0, 1].";
            if (!double.IsFinite(d.XMin) || !double.IsFinite(d.YMin) || !double.IsFinite(d.XMax) || !double.IsFinite(d.YMax))
                return $"Detection {d.LocalIndex} has a non-finite coordinate.";
            if (d.XMin < 0 || d.YMin < 0 || d.XMax > width || d.YMax > height || d.XMax <= d.XMin || d.YMax <= d.YMin)
                return $"Detection {d.LocalIndex} box is empty or outside the {width}x{height} image.";
        }
        return null;
    }

    private static bool SafeLabel(string? value, bool optional) =>
        value is null ? optional : value.Length is > 0 and <= 100 && !value.Any(char.IsControl);

    /// <summary>Reads pixel width/height from PNG IHDR or a JPEG SOFn marker; null when not determinable.</summary>
    public static (int Width, int Height)? ReadDimensions(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            && data[12..16].SequenceEqual("IHDR"u8))
            return Positive(BinaryPrimitives.ReadUInt32BigEndian(data[16..]), BinaryPrimitives.ReadUInt32BigEndian(data[20..]));

        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return null;
        var i = 2;
        while (i + 4 <= data.Length)
        {
            if (data[i] != 0xFF)
                return null;
            var marker = data[i + 1];
            if (marker == 0xFF) { i++; continue; }                                       // fill byte
            if (marker is 0x01 or >= 0xD0 and <= 0xD8) { i += 2; continue; }               // standalone markers
            if (marker is 0xD9 or 0xDA)
                return null;                                                               // no SOF before scan/end
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
            if (length < 2)
                return null;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return i + 9 <= data.Length
                    ? Positive(BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]))
                    : null;
            i += 2 + length;
        }
        return null;
    }

    private static (int, int)? Positive(uint width, uint height) =>
        width is > 0 and <= int.MaxValue && height is > 0 and <= int.MaxValue ? ((int)width, (int)height) : null;
}
