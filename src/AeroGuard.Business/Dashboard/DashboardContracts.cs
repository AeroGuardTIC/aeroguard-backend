using AeroGuard.Business.Common;

namespace AeroGuard.Business.Dashboard;

/// <summary>Optional inclusive filter on the mission date.</summary>
public record DashboardQuery(DateOnly? From, DateOnly? To);

/// <summary>
/// D65 role dashboard: counts of existing records within the caller's scope only (SPHI: own unit; PHI: own missions).
/// Lifecycle, media, AI-processing and detection axes are kept separate. MOCK detections are synthetic and are
/// never part of RealDetections. Panels listed in NotAvailable are deliberately absent, not zero.
/// </summary>
public record DashboardDto(
    string Scope, string UnitCode, DateOnly? From, DateOnly? To,
    IReadOnlyDictionary<string, int> MissionsByState,
    IReadOnlyDictionary<string, int> FlightsByState,
    int Images, int Videos, int ExtractedFrames,
    IReadOnlyDictionary<string, int> VideoProcessingByState,
    IReadOnlyDictionary<string, int> AnalysisItemsByLatestAttemptState,
    int RealDetections, int MockDetections,
    IReadOnlyList<string> NotAvailable);

public interface IDashboardService
{
    Task<ServiceResult<DashboardDto>> GetAsync(Guid actorId, DashboardQuery query, CancellationToken ct = default);
}
