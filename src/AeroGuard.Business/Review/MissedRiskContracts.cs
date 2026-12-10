using AeroGuard.Business.Common;

namespace AeroGuard.Business.Review;

/// <summary>Optional human box: pixel XYXY in the stored file's grid (EXIF not applied), the same convention as AI detections.</summary>
public record MissedRiskBox(double XMin, double YMin, double XMax, double YMax);

/// <summary>R4c (D12): record a potential risk the AI did not box on an image/frame whose current run has AI boxes.</summary>
public record CreateMissedRiskRequest(string? RiskClass, string? Comment, MissedRiskBox? Box);

/// <summary>A new version of the caller's own record: an edit, or a withdrawal (Withdraw = true keeps the text as it was).</summary>
public record MissedRiskVersionRequest(int? ExpectedVersion, string? RiskClass, string? Comment, MissedRiskBox? Box, bool Withdraw = false);

public record MissedRiskVersionDto(int VersionNo, string? RiskClass, string Comment, MissedRiskBox? Box, bool IsWithdrawn, DateTime CreatedAtUtc);

/// <summary>One record chain: its author, the current version and the full history (oldest first).</summary>
public record MissedRiskRecordDto(Guid RecordKey, string ReviewerPublicUid, bool IsMine, MissedRiskVersionDto Current, IReadOnlyList<MissedRiskVersionDto> Versions);

/// <summary>
/// One boxed image/frame of a job (its current attempt) with every missed-risk record on it. EarlierRuns = active records
/// left on superseded runs of the same image/frame: a re-run does not carry them over (I-7.6), a reviewer re-confirms them.
/// </summary>
public record MissedRiskSourceDto(
    Guid AttemptId, Guid MediaId, Guid? FrameId, string MediaName, long? TimestampMs, int? ImageWidth, int? ImageHeight,
    IReadOnlyList<MissedRiskRecordDto> Records, IReadOnlyList<MissedRiskRecordDto>? EarlierRuns = null);

public interface IMissedRiskService
{
    Task<ServiceResult<IReadOnlyList<MissedRiskSourceDto>>> ListForJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default);
    Task<ServiceResult<MissedRiskSourceDto>> CreateAsync(Guid actorId, Guid attemptId, CreateMissedRiskRequest request, CancellationToken ct = default);
    Task<ServiceResult<MissedRiskSourceDto>> AddVersionAsync(Guid actorId, Guid recordKey, MissedRiskVersionRequest request, CancellationToken ct = default);
}

/// <summary>R4c pure rules (no database).</summary>
public static class MissedRiskRules
{
    public const int MinComment = 3, MaxComment = 1000;
    public const string Other = "OTHER";

    /// <summary>Allowed RiskClass values: the approved class-map names (R4b) or OTHER.</summary>
    public static readonly IReadOnlyList<string> Classes = [.. ReviewRules.ApprovedClasses.Values, Other];

    /// <summary>Null when valid. The comment says what and where; the box, when given, lies inside the image.</summary>
    public static string? Validate(string? riskClass, string? comment, MissedRiskBox? box, int? width, int? height)
    {
        var text = comment?.Trim() ?? "";
        if (text.Length is < MinComment or > MaxComment)
            return $"comment is required ({MinComment}-{MaxComment} characters): say what potential risk the AI missed and where.";
        if (riskClass is not null && !Classes.Contains(riskClass))
            return "riskClass must be one of: " + string.Join(", ", Classes) + " (or omitted).";
        if (box is not null)
        {
            if (width is not { } w || height is not { } h)
                return "A box cannot be checked because the image size is unknown; save the record without a box.";
            if (!(box.XMin >= 0 && box.YMin >= 0 && box.XMax > box.XMin && box.YMax > box.YMin && box.XMax <= w && box.YMax <= h))
                return $"box must lie inside the image (0..{w} x 0..{h}) with xMin < xMax and yMin < yMax.";
        }
        return null;
    }
}
