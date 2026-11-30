using AeroGuard.Models.Enums;

namespace AeroGuard.Models.Entities;

/// <summary>One authorized, user-initiated AI request over a frozen selection of one flight's images/frames.</summary>
public class AiJob
{
    public Guid Id { get; set; }
    public Guid OrganizationUnitId { get; set; }
    public Guid MissionId { get; set; }
    public Guid FlightId { get; set; }
    public Guid RequestedByUserId { get; set; }
    public AnalysisSelectionMode SelectionMode { get; set; }
    public int ItemCount { get; set; }
    public AnalysisJobState State { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>Immutable snapshot entry: exactly one source (an image original or an extracted frame) and its hash.</summary>
public class AiJobItem
{
    public Guid Id { get; set; }
    public Guid JobId { get; set; }
    public int Ordinal { get; set; }
    public Guid? MediaAssetId { get; set; }
    public Guid? VideoFrameId { get; set; }
    public required byte[] SourceSha256 { get; set; }
}

/// <summary>
/// One analysis attempt of one item. A manual retry creates a NEW attempt (D29); an automatic redelivery reuses
/// the same attempt and increments DeliveryCount (D59). Terminal attempts are immutable (DB trigger).
/// </summary>
public class AnalysisAttempt
{
    public Guid Id { get; set; }
    public Guid JobId { get; set; }
    public Guid JobItemId { get; set; }
    public int AttemptNumber { get; set; }
    public AnalysisAttemptState State { get; set; }
    public int DeliveryCount { get; set; }

    /// <summary>Processing lease end while Processing; earliest redelivery time while Queued after a transient failure.</summary>
    public DateTime? LeaseExpiresUtc { get; set; }

    public Guid RequestedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }

    // Set at processing time from the adapter actually used, never from the request.
    public InferenceProvenance? Provenance { get; set; }
    public string? EngineName { get; set; }
    public string? ModelName { get; set; }
    public string? ModelVersion { get; set; }
    /// <summary>SHA-256 (lower-case hex) of the checkpoint and of the class map the engine REPORTED for this run; null when it reports none (MOCK).</summary>
    public string? CheckpointSha256 { get; set; }
    public string? ClassMapSha256 { get; set; }

    /// <summary>Pixel size read by the server from the stored bytes (not reported by the adapter).</summary>
    public int? ImageWidth { get; set; }
    public int? ImageHeight { get; set; }
    public int? DetectionCount { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureDetail { get; set; }
}

/// <summary>
/// One bounding box from one completed attempt. Coordinates are pixel XYXY in the stored file's own pixel grid
/// (origin top-left, EXIF orientation NOT applied). Append-only.
/// </summary>
public class Detection
{
    public long Id { get; set; }
    public Guid AttemptId { get; set; }
    public int LocalIndex { get; set; }
    public int ClassId { get; set; }
    public required string ClassName { get; set; }
    public double Confidence { get; set; }
    public double XMin { get; set; }
    public double YMin { get; set; }
    public double XMax { get; set; }
    public double YMax { get; set; }
    public InferenceProvenance Provenance { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
