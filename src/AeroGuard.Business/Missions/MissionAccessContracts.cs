using AeroGuard.Business.Common;
using AeroGuard.Business.Media;

namespace AeroGuard.Business.Missions;

/// <summary>One mission member: the immutable owner, or a current Editor/Viewer grant (S06 §06.3).</summary>
public record ShareRowDto(string Uid, string Name, string Grant, string Status);

public record ShareCandidateDto(string Uid, string Name);

/// <summary>S06 PROPOSED share endpoints, built on Thikal's instruction (2026-11-21). Owner or supervising SPHI manage; Editor/Viewer cannot.</summary>
public interface IShareService
{
    Task<ServiceResult<IReadOnlyList<ShareRowDto>>> ListAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<ShareCandidateDto>>> CandidatesAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    Task<ServiceResult<ShareRowDto>> GrantAsync(Guid actorId, string missionCode, string? uid, string? grant, CancellationToken ct = default);
    Task<ServiceResult> RevokeAsync(Guid actorId, string missionCode, string uid, CancellationToken ct = default);
}

/// <summary>D66 one-mission analytics from the CURRENT run per image/frame (same rule as reports). MOCK class names are synthetic.</summary>
public record MissionAnalyticsDto(
    string MissionCode, int Findings, int Reviewed, int Pending, int Disputed, int MockFindings, int RealFindings,
    int SourcesAnalysed, int SourcesFailed, IReadOnlyDictionary<string, int> ByClass, IReadOnlyDictionary<string, int> ByFlight);

/// <summary>C06: one stored analytics PDF version (hashes are lower-case hex).</summary>
public record AnalyticsReportDto(string Code, int VersionNo, DateTime CreatedAtUtc, string CreatedByUid, string TemplateId,
    string SnapshotSha256, string PdfSha256, long SizeBytes, bool ContainsMock);

/// <summary>Created = false when the latest version already has the same source snapshot (no duplicate version).</summary>
public record AnalyticsReportResult(AnalyticsReportDto Report, bool Created);

/// <summary>CR-AUDIT-01 redacted, read-only mission activity row (allowlisted fields only; never Detail, hashes, paths or account events).</summary>
public record MissionActivityDto(DateTime OccurredAtUtc, string Action, string ActorUid, string? FlightCode, string? Summary);

public interface IMissionInsightService
{
    Task<ServiceResult<MissionAnalyticsDto>> AnalyticsAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    /// <summary>C06: stores a new analytics PDF version (Owner/supervising SPHI only, as Inspection generation).</summary>
    Task<ServiceResult<AnalyticsReportResult>> GenerateAnalyticsReportAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    /// <summary>C06: stored versions, newest first, for every analytics reader.</summary>
    Task<ServiceResult<IReadOnlyList<AnalyticsReportDto>>> AnalyticsReportsAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    Task<ServiceResult<MediaContent>> AnalyticsReportPdfAsync(Guid actorId, string missionCode, int versionNo, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<MissionActivityDto>>> ActivityAsync(Guid actorId, string missionCode, CancellationToken ct = default);
}

/// <summary>D49 in-app notification for the signed-in user only.</summary>
public record NotificationDto(Guid Id, string Category, string Text, string Link, string? MissionCode, DateTime CreatedAtUtc, bool Read);

public interface INotificationService
{
    Task<ServiceResult<IReadOnlyList<NotificationDto>>> ListAsync(Guid userId, CancellationToken ct = default);
    Task<ServiceResult> MarkReadAsync(Guid userId, Guid notificationId, CancellationToken ct = default);
}
