using AeroGuard.Business.Common;
using AeroGuard.Business.Dashboard;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>Read-only D65 aggregates over OperationalScope. No thresholds, risk scores or review status are invented.</summary>
public class DashboardService(AeroGuardDbContext db) : IDashboardService
{
    // Shown to clients so missing panels are never mistaken for zero.
    private static readonly string[] NotAvailable =
    [
        "humanReview: BE-5a human review is not implemented (Abi decisions pending)",
        "detectionsByClass: no verified model class map (D66); MOCK class labels are synthetic",
        "disputes, inspectionReports, analyticsPdf: not implemented (S09/S10 held)",
        "sharedMissions: Editor/Viewer sharing is not implemented; PHI counts cover own missions only",
    ];

    public async Task<ServiceResult<DashboardDto>> GetAsync(Guid actorId, DashboardQuery q, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<DashboardDto>.Fail(ServiceError.Forbidden);
        if (q.From > q.To)
            return ServiceResult<DashboardDto>.Fail(ServiceError.Validation, "'from' must not be after 'to'.");

        var missions = OperationalScope.VisibleMissions(db, actor);
        if (q.From is { } from)
            missions = missions.Where(m => m.MissionDate >= from);
        if (q.To is { } to)
            missions = missions.Where(m => m.MissionDate <= to);

        var flights = from f in db.Flights join m in missions on f.MissionId equals m.Id select f;
        var media = from a in db.MediaAssets join f in flights on a.FlightId equals f.Id select a;
        var jobs = from j in db.AiJobs join f in flights on j.FlightId equals f.Id select j;
        // Latest attempt per item only: a manual rerun replaces, never adds to, an item's current outcome.
        var latestAttempts = from a in db.AnalysisAttempts
                             join j in jobs on a.JobId equals j.Id
                             where !db.AnalysisAttempts.Any(n => n.JobItemId == a.JobItemId && n.AttemptNumber > a.AttemptNumber)
                             select a;

        var missionStates = await missions.GroupBy(m => m.State).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var flightStates = await flights.GroupBy(f => f.State).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var mediaKinds = await media.GroupBy(a => a.Kind).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var videoStates = await media.Where(a => a.Kind == MediaKind.Video)
            .GroupBy(a => a.ProcessingState).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var frames = await (from fr in db.VideoFrames join a in media on fr.MediaAssetId equals a.Id select fr).CountAsync(ct);
        var attemptStates = await latestAttempts.GroupBy(a => a.State).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var detections = await (from d in db.Detections join a in latestAttempts on d.AttemptId equals a.Id select d)
            .GroupBy(d => d.Provenance).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var unitCode = await db.OrganizationUnits.Where(o => o.Id == actor.UnitId).Select(o => o.Code).SingleAsync(ct);

        return ServiceResult<DashboardDto>.Ok(new DashboardDto(
            actor.IsSphi ? "SPHI_UNIT" : "PHI_OWN", unitCode, q.From, q.To,
            Counts<MissionState>(missionStates.ToDictionary(x => x.Key, x => x.Count)),
            Counts<FlightState>(flightStates.ToDictionary(x => x.Key, x => x.Count)),
            mediaKinds.Where(x => x.Key == MediaKind.Image).Sum(x => x.Count),
            mediaKinds.Where(x => x.Key == MediaKind.Video).Sum(x => x.Count),
            frames,
            Counts<MediaProcessingState>(videoStates.ToDictionary(x => x.Key, x => x.Count)),
            Counts<AnalysisAttemptState>(attemptStates.ToDictionary(x => x.Key, x => x.Count)),
            detections.Where(x => x.Key == InferenceProvenance.Real).Sum(x => x.Count),
            detections.Where(x => x.Key == InferenceProvenance.Mock).Sum(x => x.Count),
            NotAvailable));
    }

    /// <summary>Every enum value present (zero-filled) so the response shape is stable.</summary>
    private static Dictionary<string, int> Counts<T>(Dictionary<T, int> found) where T : struct, Enum =>
        Enum.GetValues<T>().ToDictionary(v => v.ToString(), v => found.GetValueOrDefault(v));
}
