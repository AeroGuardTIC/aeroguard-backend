using AeroGuard.Models.Enums;

namespace AeroGuard.Models.Entities;

/// <summary>
/// One immutable version in ONE reviewer's chain for ONE detection (D36/D37, S09 §09.6). A correction appends
/// VersionNo + 1 for that reviewer only; other reviewers' chains are never touched. Append-only by trigger.
/// </summary>
public class DetectionReview
{
    public long Id { get; set; }
    public long DetectionId { get; set; }
    public Guid ReviewerUserId { get; set; }
    public int VersionNo { get; set; }
    public DetectionVerdict Verdict { get; set; }
    public string? Comment { get; set; }
    /// <summary>R4b (D13, M-CC): the class the reviewer says it is; WrongClass only (legacy WrongClass rows may be null).</summary>
    public int? CorrectedClassId { get; set; }
    public string? CorrectedClassName { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// C-04 4.1: one immutable version in ONE reviewer's chain for ONE no-box analysis attempt (an image or frame whose
/// current run returned no AI box). A re-run is a new attempt and needs a new decision. BatchId groups the rows written
/// by one batch action; every frame still has its own row. Append-only by trigger.
/// </summary>
public class SourceReview
{
    public long Id { get; set; }
    public Guid AttemptId { get; set; }
    public Guid ReviewerUserId { get; set; }
    public int VersionNo { get; set; }
    public SourceVerdict Verdict { get; set; }
    public string? Comment { get; set; }
    public Guid? BatchId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// Current state of the dispute on one detection (D36). History lives in <see cref="ReviewDisputeEvent"/>;
/// the PHI verdicts themselves are never rewritten by a resolution.
/// </summary>
public class ReviewDispute
{
    public Guid Id { get; set; }
    public long DetectionId { get; set; }
    public Guid OrganizationUnitId { get; set; }
    public Guid MissionId { get; set; }
    public Guid FlightId { get; set; }
    public ReviewDisputeState State { get; set; }
    public DetectionVerdict? EffectiveVerdict { get; set; }
    public int? EffectiveCorrectedClassId { get; set; }
    public string? EffectiveCorrectedClassName { get; set; }
    public DateTime OpenedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>Append-only dispute history: opened, resolved by an SPHI (with reason), reopened by a new conflict.</summary>
public class ReviewDisputeEvent
{
    public long Id { get; set; }
    public Guid DisputeId { get; set; }
    public ReviewDisputeAction Action { get; set; }
    public DetectionVerdict? EffectiveVerdict { get; set; }
    public int? EffectiveCorrectedClassId { get; set; }
    public string? EffectiveCorrectedClassName { get; set; }
    public string? Reason { get; set; }
    public Guid ActorUserId { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}

/// <summary>
/// R4c (D12, I-7.6, M-MR): one immutable version of ONE reviewer's missed-risk record on an analysed image/frame whose
/// current run HAS AI boxes: a potential risk the AI did not box. RecordKey identifies the record's chain; only its
/// author appends versions (edit or withdraw). Bound to the analysis attempt (D12.1 a), disclosure only (D12.2 a),
/// no challenge record (D12.3 a). The no-box rule (C-04 4.1, <see cref="SourceReview"/>) is unchanged. Append-only by trigger.
/// </summary>
public class MissedRiskRecord
{
    public long Id { get; set; }
    public Guid RecordKey { get; set; }
    public int VersionNo { get; set; }
    public Guid AttemptId { get; set; }
    public Guid ReviewerUserId { get; set; }
    /// <summary>Optional: one approved class-map name, or OTHER.</summary>
    public string? RiskClass { get; set; }
    public required string Comment { get; set; }
    /// <summary>Optional human box: pixel XYXY in the stored file's grid, EXIF not applied (same as Detection). All four or none.</summary>
    public double? BoxXMin { get; set; }
    public double? BoxYMin { get; set; }
    public double? BoxXMax { get; set; }
    public double? BoxYMax { get; set; }
    public bool IsWithdrawn { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
