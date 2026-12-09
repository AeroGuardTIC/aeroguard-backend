using AeroGuard.Models.Enums;

namespace AeroGuard.Models.Entities;

/// <summary>
/// An accepted, immutable post-flight original (image or video) under exactly one flight.
/// StorageKey is an opaque internal key and is never returned to clients.
/// </summary>
public class MediaAsset
{
    public Guid Id { get; set; }
    public Guid FlightId { get; set; }
    public MediaKind Kind { get; set; }
    public required string ContentType { get; set; }
    public required string OriginalFileName { get; set; }
    public long SizeBytes { get; set; }
    public required byte[] Sha256 { get; set; }
    public required string StorageKey { get; set; }
    public Guid UploadedByUserId { get; set; }
    public DateTime UploadedAtUtc { get; set; }

    /// <summary>"USER_UPLOAD": provenance is the uploading account; authenticity of drone capture is NOT verified.</summary>
    public required string EvidenceSource { get; set; }

    /// <summary>Real capture time only when trustworthy metadata exists; null otherwise (never fabricated).</summary>
    public DateTime? CapturedAtUtc { get; set; }

    // Video frame extraction (Kind == Video)
    public MediaProcessingState ProcessingState { get; set; }
    public int? FrameIntervalMs { get; set; }
    public string? ProcessingError { get; set; }
    public DateTime? ProcessingUpdatedAtUtc { get; set; }
    public int ProcessingAttempts { get; set; }

    // Migration #14 / R9 (DEC-B1): permanent removal of a same-flight byte-identical duplicate. The row stays as an
    // immutable tombstone (never deleted); the file is deleted from active storage after commit (FileDeletedAtUtc).
    public DateTime? RemovedAtUtc { get; set; }
    public Guid? RemovedByUserId { get; set; }
    public string? RemovalReason { get; set; }
    public DateTime? FileDeletedAtUtc { get; set; }

    public byte[] RowVersion { get; set; } = [];
}

/// <summary>A still frame extracted after upload. TimestampMs is relative to the start of the source video.</summary>
public class VideoFrame
{
    public Guid Id { get; set; }
    public Guid MediaAssetId { get; set; }
    public int FrameIndex { get; set; }
    public long TimestampMs { get; set; }
    public required byte[] Sha256 { get; set; }
    public long SizeBytes { get; set; }
    public required string StorageKey { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
