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
