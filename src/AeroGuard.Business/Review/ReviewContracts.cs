using AeroGuard.Business.Common;
using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Review;

/// <summary>Submit (or correct) the caller's own verdict. ExpectedVersion = the caller's current VersionNo, 0 if none.</summary>
public record SubmitDetectionReviewRequest(string? Verdict, string? Comment, int? ExpectedVersion);

/// <summary>C-04 4.1: the caller's decision on one no-box image/frame (current attempt). ExpectedVersion as for detections.</summary>
public record SubmitSourceReviewRequest(string? Verdict, string? Comment, int? ExpectedVersion);

/// <summary>C-04 4.1 batch: CORRECT only, an explicit list of attempts the reviewer has not reviewed yet; all or nothing.</summary>
public record BatchSourceReviewRequest(string? Verdict, IReadOnlyList<Guid>? AttemptIds);

public record ResolveDisputeRequest(string? EffectiveVerdict, string? Reason, string? ExpectedVersion);

public record ReviewVersionDto(string ReviewerPublicUid, int VersionNo, string Verdict, string? Comment, DateTime CreatedAtUtc, bool IsCurrent, bool IsMine);

public record DisputeEventDto(string Action, string? EffectiveVerdict, string? Reason, string ActorPublicUid, DateTime OccurredAtUtc);

public record DisputeSummaryDto(Guid Id, string State, string? EffectiveVerdict, DateTime OpenedAtUtc, DateTime UpdatedAtUtc, string Version);

/// <summary>All review evidence for one detection, as seen by the caller.</summary>
public record DetectionReviewsDto(long DetectionId, int MyCurrentVersion, IReadOnlyList<ReviewVersionDto> Versions, DisputeSummaryDto? Dispute);

/// <summary>C-04 4.1: one no-box image/frame of a job (its current attempt) with every reviewer's decisions.</summary>
public record SourceReviewsDto(
    Guid AttemptId, Guid MediaId, Guid? FrameId, string MediaName, long? TimestampMs, string? Provenance,
    int MyCurrentVersion, IReadOnlyList<ReviewVersionDto> Versions, string? Effective);

public record BatchSourceReviewDto(Guid BatchId, int Count, IReadOnlyList<SourceReviewsDto> Sources);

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
    Task<ServiceResult<IReadOnlyList<SourceReviewsDto>>> ListSourcesForJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default);
    Task<ServiceResult<SourceReviewsDto>> SubmitSourceAsync(Guid actorId, Guid attemptId, SubmitSourceReviewRequest request, CancellationToken ct = default);
    Task<ServiceResult<BatchSourceReviewDto>> SubmitSourceBatchAsync(Guid actorId, BatchSourceReviewRequest request, CancellationToken ct = default);
}

/// <summary>C-04 4.1 pure rules for no-box image/frame decisions (no database).</summary>
public static class SourceReviewRules
{
    public const int MaxBatch = 50;

    public static string Wire(SourceVerdict v) => v switch
    {
        SourceVerdict.Correct => "CORRECT",
        SourceVerdict.Incorrect => "INCORRECT",
        SourceVerdict.Unsure => "UNSURE",
        _ => throw new ArgumentOutOfRangeException(nameof(v)),
    };

    public static SourceVerdict? Parse(string? value) => value switch
    {
        "CORRECT" => SourceVerdict.Correct,
        "INCORRECT" => SourceVerdict.Incorrect,
        "UNSURE" => SourceVerdict.Unsure,
        _ => null,
    };

    /// <summary>Null when valid. INCORRECT (a missed potential risk) needs a comment saying what and where.</summary>
    public static string? Validate(SourceVerdict? verdict, string? comment, int? expectedVersion)
    {
        if (verdict is null)
            return "verdict must be CORRECT, INCORRECT or UNSURE.";
        if (expectedVersion is null or < 0)
            return "expectedVersion is required (0 for your first decision).";
        if (comment is { Length: > ReviewRules.MaxComment })
            return $"comment can be at most {ReviewRules.MaxComment} characters.";
        if (verdict == SourceVerdict.Incorrect && string.IsNullOrWhiteSpace(comment))
            return "INCORRECT needs a comment saying what potential risk the AI missed and where.";
        return null;
    }

    /// <summary>Batch: only CORRECT, 1 to MaxBatch distinct attempts. Null when valid.</summary>
    public static string? ValidateBatch(BatchSourceReviewRequest request)
    {
        if (Parse(request.Verdict) != SourceVerdict.Correct)
            return "A batch can only record CORRECT (no potential risk visible); decide INCORRECT or UNSURE frame by frame.";
        var ids = request.AttemptIds ?? [];
        if (ids.Count is 0 or > MaxBatch)
            return $"attemptIds must list 1 to {MaxBatch} images/frames.";
        if (ids.Distinct().Count() != ids.Count || ids.Contains(Guid.Empty))
            return "attemptIds must be distinct.";
        return null;
    }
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
