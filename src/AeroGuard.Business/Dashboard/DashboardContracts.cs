using AeroGuard.Business.Common;

namespace AeroGuard.Business.Dashboard;

/// <summary>
/// Optional filters, all within the caller's scope: inclusive mission date range; one mission (code); or every mission
/// sharing one name (case-insensitive, trimmed) — Thikal's "same-name group", 2026-11-20.
/// </summary>
public record DashboardQuery(DateOnly? From, DateOnly? To, string? MissionCode = null, string? MissionName = null);

/// <summary>
/// Human-review outcome per AI finding (S09 V1). Counted over the CURRENT result of each image/frame (the newest run
/// that analysed it), so re-analysis does not double-count. Disputed = open dispute; Resolved disputes count under the
/// SPHI's effective verdict. Mixed reviewer verdicts without a dispute count as Unsure. Not a confirmed breeding count.
/// </summary>
public record ReviewOutcomesDto(int Findings, int NotReviewed, int Correct, int FalsePositive, int WrongClass, int Unsure, int Disputed);

/// <summary>One recent operational event in scope (no free-text detail is exposed).</summary>
public record ActivityDto(string Action, string MissionCode, string MissionName, string? FlightCode, string ActorPublicUid, DateTime OccurredAtUtc);

/// <summary>A mission the caller can pick on the dashboard.</summary>
public record DashboardMissionDto(string Code, string Name, string State);

/// <summary>
/// D65 role dashboard: counts of existing records within the caller's scope only (SPHI: own unit; PHI: own missions).
/// Lifecycle, media, AI-processing and detection axes are kept separate. MOCK detections are synthetic and are
/// never part of RealDetections. Panels listed in NotAvailable are deliberately absent, not zero.
/// R8 (DEC-B6, G6) AI counters, all over the CURRENT run (per image/frame the newest run; per item its latest attempt):
/// CurrentAiFindings = every box of the current run; RealDetections + MockDetections = the current boxes at or above
/// ReviewThreshold (D34, test/demo only; null = no threshold), split by provenance; AiPotentialFindingsByClass = the REAL
/// ones by the model's class label (never MOCK); ReviewOutcomes.Correct = human-accepted (WrongClass separate);
/// MissedByAi = current no-box images/frames whose effective human verdict is INCORRECT (a risk the AI missed), plus
/// R4c active missed-risk records on images/frames that have AI boxes.
/// Raw detections (every stored box of every attempt) are audit-only and deliberately not on the dashboard.
/// </summary>
public record DashboardDto(
    string Scope, string UnitCode, DateOnly? From, DateOnly? To,
    IReadOnlyDictionary<string, int> MissionsByState,
    IReadOnlyDictionary<string, int> FlightsByState,
    int Images, int Videos, int ExtractedFrames,
    IReadOnlyDictionary<string, int> VideoProcessingByState,
    IReadOnlyDictionary<string, int> AnalysisItemsByLatestAttemptState,
    int RealDetections, int MockDetections,
    IReadOnlyList<string> NotAvailable,
    IReadOnlyList<DashboardMissionDto> SelectedMissions,
    IReadOnlyList<DashboardMissionDto> AvailableMissions,
    ReviewOutcomesDto ReviewOutcomes,
    IReadOnlyList<ActivityDto> RecentActivity,
    int CurrentAiFindings, double? ReviewThreshold, int MissedByAi,
    IReadOnlyDictionary<string, int> AiPotentialFindingsByClass);

public interface IDashboardService
{
    Task<ServiceResult<DashboardDto>> GetAsync(Guid actorId, DashboardQuery query, CancellationToken ct = default);
}
