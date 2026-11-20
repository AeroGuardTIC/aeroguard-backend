using AeroGuard.Business.Common;
using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Review;

/// <summary>Submit (or correct) the caller's own verdict. ExpectedVersion = the caller's current VersionNo, 0 if none.</summary>
public record SubmitDetectionReviewRequest(string? Verdict, string? Comment, int? ExpectedVersion);

public record ResolveDisputeRequest(string? EffectiveVerdict, string? Reason, string? ExpectedVersion);

public record ReviewVersionDto(string ReviewerPublicUid, int VersionNo, string Verdict, string? Comment, DateTime CreatedAtUtc, bool IsCurrent, bool IsMine);

public record DisputeEventDto(string Action, string? EffectiveVerdict, string? Reason, string ActorPublicUid, DateTime OccurredAtUtc);

public record DisputeSummaryDto(Guid Id, string State, string? EffectiveVerdict, DateTime OpenedAtUtc, DateTime UpdatedAtUtc, string Version);

/// <summary>All review evidence for one detection, as seen by the caller.</summary>
public record DetectionReviewsDto(long DetectionId, int MyCurrentVersion, IReadOnlyList<ReviewVersionDto> Versions, DisputeSummaryDto? Dispute);

/// <summary>Dispute with enough context for the SPHI queue and detail (no other unit's data).</summary>
public record DisputeDto(
    Guid Id, string State, string? EffectiveVerdict, string Version, DateTime OpenedAtUtc, DateTime UpdatedAtUtc,
    long DetectionId, Guid JobId, string MissionCode, string FlightCode, string ClassName, double Confidence, string Provenance,
    Guid? SourceMediaId, Guid? SourceFrameId, Guid? VideoMediaId, long? TimestampMs,
    double XMin, double YMin, double XMax, double YMax, int ImageWidth, int ImageHeight,
    IReadOnlyList<ReviewVersionDto> CurrentVerdicts, IReadOnlyList<DisputeEventDto> History, bool CallerReviewed);

public interface IReviewService
{
    Task<ServiceResult<IReadOnlyList<DetectionReviewsDto>>> ListForJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default);
    Task<ServiceResult<DetectionReviewsDto>> SubmitAsync(Guid actorId, long detectionId, SubmitDetectionReviewRequest request, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<DisputeDto>>> ListDisputesAsync(Guid actorId, string? state, CancellationToken ct = default);
    Task<ServiceResult<DisputeDto>> GetDisputeAsync(Guid actorId, Guid disputeId, CancellationToken ct = default);
    Task<ServiceResult<DisputeDto>> ResolveAsync(Guid actorId, Guid disputeId, ResolveDisputeRequest request, CancellationToken ct = default);
}

/// <summary>Pure review rules (no database).</summary>
public static class ReviewRules
{
    public const int MaxComment = 500;

    public static string Wire(DetectionVerdict v) => v switch
    {
        DetectionVerdict.Correct => "CORRECT",
        DetectionVerdict.FalsePositive => "FALSE_POSITIVE",
        DetectionVerdict.WrongClass => "WRONG_CLASS",
        DetectionVerdict.Unsure => "UNSURE",
        _ => throw new ArgumentOutOfRangeException(nameof(v)),
    };

    public static DetectionVerdict? Parse(string? value) => value switch
    {
        "CORRECT" => DetectionVerdict.Correct,
        "FALSE_POSITIVE" => DetectionVerdict.FalsePositive,
        "WRONG_CLASS" => DetectionVerdict.WrongClass,
        "UNSURE" => DetectionVerdict.Unsure,
        _ => null,
    };

    /// <summary>Request validation; null when valid. WRONG_CLASS needs a comment naming the suggested class (no class map yet).</summary>
    public static string? Validate(DetectionVerdict? verdict, string? comment, int? expectedVersion)
    {
        if (verdict is null)
            return "verdict must be CORRECT, FALSE_POSITIVE, WRONG_CLASS or UNSURE.";
        if (expectedVersion is null or < 0)
            return "expectedVersion is required (0 for your first review).";
        if (comment is { Length: > MaxComment })
            return $"comment can be at most {MaxComment} characters.";
        if (verdict == DetectionVerdict.WrongClass && string.IsNullOrWhiteSpace(comment))
            return "WRONG_CLASS needs a comment naming the class you think it is.";
        return null;
    }

    /// <summary>
    /// D36 conflict over the latest verdict of each reviewer on ONE detection. Thikal's rule (2026-11-19):
    /// only CORRECT against FALSE_POSITIVE or WRONG_CLASS conflicts; UNSURE never opens a dispute.
    /// FALSE_POSITIVE vs WRONG_CLASS is not treated as a conflict (S09 §09.7: CLARIFY).
    /// </summary>
    public static bool Conflicts(IEnumerable<DetectionVerdict> latestPerReviewer)
    {
        var set = latestPerReviewer.ToHashSet();
        return set.Contains(DetectionVerdict.Correct)
               && (set.Contains(DetectionVerdict.FalsePositive) || set.Contains(DetectionVerdict.WrongClass));
    }
}
