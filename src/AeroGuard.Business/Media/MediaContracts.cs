using AeroGuard.Business.Common;
using AeroGuard.Business.Missions;

namespace AeroGuard.Business.Media;

public record MediaDto(
    Guid Id, string FlightCode, string MissionCode, string Kind, string ContentType, string OriginalFileName,
    long SizeBytes, string Sha256, string UploadedByPublicUid, DateTime UploadedAtUtc, string EvidenceSource,
    DateTime? CapturedAtUtc, string ProcessingState, int? FrameIntervalMs, string? ProcessingError, int FrameCount,
    Guid? DuplicateOfMediaId);

public record FrameDto(Guid Id, Guid MediaId, int FrameIndex, long TimestampMs, string Sha256, long SizeBytes);

public record MediaContent(Stream Content, string ContentType, string FileName);

public record UploadCommand(Stream Content, string? FileName, string? IdempotencyKey);

public interface IMediaService
{
    Task<ServiceResult<Created<MediaDto>>> UploadAsync(Guid actorId, string flightCode, UploadCommand command, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<MediaDto>>> ListForFlightAsync(Guid actorId, string flightCode, CancellationToken ct = default);
    Task<ServiceResult<MediaDto>> GetAsync(Guid actorId, Guid mediaId, CancellationToken ct = default);
    Task<ServiceResult<MediaContent>> OpenContentAsync(Guid actorId, Guid mediaId, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<FrameDto>>> ListFramesAsync(Guid actorId, Guid mediaId, CancellationToken ct = default);
    Task<ServiceResult<MediaContent>> OpenFrameAsync(Guid actorId, Guid frameId, CancellationToken ct = default);

    /// <summary>Re-queue a Failed/Blocked video for frame extraction (idempotent while Pending).</summary>
    Task<ServiceResult<MediaDto>> RequestExtractionAsync(Guid actorId, Guid mediaId, CancellationToken ct = default);
    /// <summary>R9 / DEC-B1: permanently removes a same-flight byte-identical duplicate (never the original). Repeating it is safe.</summary>
    Task<ServiceResult<DuplicateRemovalDto>> RemoveDuplicateAsync(Guid actorId, Guid mediaId, RemoveDuplicateCommand command, CancellationToken ct = default);
}

public class MediaOptions
{
    public const string Section = "Media";

    /// <summary>D27 single-image limit. 25 MB taken as 25,000,000 bytes (decimal vs binary is OPS-G04 CLARIFY).</summary>
    public long MaxImageBytes { get; set; } = 25_000_000;
    public long MaxVideoBytes { get; set; } = 2_000_000_000;
    /// <summary>One frame every 2 s of video (Thikal, 2026-11-19; was 5 s).</summary>
    public int FrameIntervalSeconds { get; set; } = 2;
}

/// <param name="Confirmation">Must be the word REMOVE, typed by the user.</param>
public record RemoveDuplicateCommand(string? Reason, string? Confirmation);

/// <param name="FileDeleted">False when the database removal committed but the file could not be deleted yet; repeating the request retries.</param>
public record DuplicateRemovalDto(Guid MediaId, Guid OriginalMediaId, DateTime RemovedAtUtc, bool FileDeleted);
