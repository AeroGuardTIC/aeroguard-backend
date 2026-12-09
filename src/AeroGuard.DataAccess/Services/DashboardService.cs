using AeroGuard.Business.Common;
using AeroGuard.Business.Dashboard;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>Read-only D65 aggregates over OperationalScope. No thresholds or risk scores are invented.</summary>
public class DashboardService(AeroGuardDbContext db, Microsoft.Extensions.Options.IOptions<AeroGuard.Business.Analysis.AiInferenceOptions> ai) : IDashboardService
{
    // Shown to clients so missing panels are never mistaken for zero.
    private static readonly string[] NotAvailable =
    [
        "analyticsPdf: not implemented (S10 D67/D68); Inspection reports are on the Reports page",
    ];

    /// <summary>Per-attempt AI events are too fine-grained for a feed; the job event already says "analysis started".</summary>
    private static readonly string[] FeedExcluded = ["AI_ATTEMPT_COMPLETED", "AI_ATTEMPT_FAILED", "AI_ATTEMPT_BLOCKED"];
    private const int MaxMissionNameLength = 200;

    public async Task<ServiceResult<DashboardDto>> GetAsync(Guid actorId, DashboardQuery q, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<DashboardDto>.Fail(ServiceError.Forbidden);
        if (q.From > q.To)
            return ServiceResult<DashboardDto>.Fail(ServiceError.Validation, "'from' must not be after 'to'.");
        if (!string.IsNullOrWhiteSpace(q.MissionCode) && !string.IsNullOrWhiteSpace(q.MissionName))
            return ServiceResult<DashboardDto>.Fail(ServiceError.Validation, "Use either missionCode or missionName, not both.");
        if (q.MissionName is { Length: > MaxMissionNameLength } || q.MissionCode is { Length: > 32 })
            return ServiceResult<DashboardDto>.Fail(ServiceError.Validation, "missionCode or missionName is too long.");

        var scope = OperationalScope.VisibleMissions(db, actor);
        var available = await scope.OrderByDescending(m => m.CreatedAtUtc)
            .Select(m => new DashboardMissionDto(m.Code, m.Name, m.State.ToString())).ToListAsync(ct);

        var missions = scope;
        if (q.From is { } from)
            missions = missions.Where(m => m.MissionDate >= from);
        if (q.To is { } to)
            missions = missions.Where(m => m.MissionDate <= to);
        if (!string.IsNullOrWhiteSpace(q.MissionCode))
        {
            var code = q.MissionCode.Trim();
            missions = missions.Where(m => m.Code == code);
        }
        if (!string.IsNullOrWhiteSpace(q.MissionName))
        {
            // SQL Server default collation compares case-insensitively; trailing spaces are ignored by '='.
            var name = q.MissionName.Trim();
            missions = missions.Where(m => m.Name == name);
        }

        var flights = from f in db.Flights join m in missions on f.MissionId equals m.Id select f;
        var media = from a in db.MediaAssets join f in flights on a.FlightId equals f.Id select a;
        var jobs = from j in db.AiJobs join f in flights on j.FlightId equals f.Id select j;
        // Latest attempt per item only: a manual rerun replaces, never adds to, an item's current outcome.
        var latestAttempts = from a in db.AnalysisAttempts
                             join j in jobs on a.JobId equals j.Id
                             where !db.AnalysisAttempts.Any(n => n.JobItemId == a.JobItemId && n.AttemptNumber > a.AttemptNumber)
                             select a;

        var selected = await missions.OrderByDescending(m => m.CreatedAtUtc)
            .Select(m => new DashboardMissionDto(m.Code, m.Name, m.State.ToString())).ToListAsync(ct);
        var missionStates = await missions.GroupBy(m => m.State).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var flightStates = await flights.GroupBy(f => f.State).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var mediaKinds = await media.GroupBy(a => a.Kind).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var videoStates = await media.Where(a => a.Kind == MediaKind.Video)
            .GroupBy(a => a.ProcessingState).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var frames = await (from fr in db.VideoFrames join a in media on fr.MediaAssetId equals a.Id select fr).CountAsync(ct);
        var attemptStates = await latestAttempts.GroupBy(a => a.State).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);

        // Current findings: per image/frame, only the newest run that analysed it (same rule as the video page), so a
        // re-analysis replaces earlier boxes instead of adding to them.
        // shortcut: resolved in memory per request; fine for one unit's data volume, move to SQL if it grows large.
        var threshold = ai.Value.ReviewConfidenceThreshold; // D34: boxes below a test/demo review threshold are not findings
        var found = await (from d in db.Detections
                           join a in latestAttempts on d.AttemptId equals a.Id
                           join i in db.AiJobItems on a.JobItemId equals i.Id
                           select new { d.Id, d.Provenance, d.ClassName, d.Confidence, i.MediaAssetId, i.VideoFrameId, a.JobId }).ToListAsync(ct);
        var sourceJobs = await (from i in db.AiJobItems
                                join j in jobs on i.JobId equals j.Id
                                select new { i.MediaAssetId, i.VideoFrameId, j.CreatedAtUtc, JobId = j.Id }).ToListAsync(ct);
        var newestJob = sourceJobs.GroupBy(s => (s.MediaAssetId, s.VideoFrameId))
            .ToDictionary(g => g.Key, g => g.MaxBy(s => s.CreatedAtUtc)!.JobId);
        var currentRun = found.Where(f => newestJob.TryGetValue((f.MediaAssetId, f.VideoFrameId), out var job) && job == f.JobId).ToList();
        var current = currentRun.Where(f => threshold == null || f.Confidence >= threshold).ToList();
        // R8 (DEC-B6): REAL only, by the model's own label; the class map itself awaits Kayal's confirmation (DEC-B7).
        var byClass = current.Where(c => c.Provenance == InferenceProvenance.Real).GroupBy(c => c.ClassName)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count());
        // Same no-box rule as readiness and review (C-04 4.1): a current run without findings, decided INCORRECT by humans.
        var evidence = await FlightEvidence.LoadAsync(db, await flights.Select(f => f.Id).ToListAsync(ct), ct, threshold);
        var missedByAi = evidence.Values.SelectMany(e => e.Sources).Sum(s => (s.NoBox && s.SourceEffective == SourceVerdict.Incorrect ? 1 : 0) + s.Missed.Count);

        var outcomes = await OutcomesAsync(current.Select(c => c.Id).ToList(), ct);
        var unitCode = await db.OrganizationUnits.Where(o => o.Id == actor.UnitId).Select(o => o.Code).SingleAsync(ct);
        var activity = await (from e in db.OperationalAuditEvents
                              join m in missions on e.MissionId equals m.Id
                              join u in db.Users on e.ActorUserId equals u.Id
                              where !FeedExcluded.Contains(e.Action)
                              orderby e.Id descending
                              select new ActivityDto(e.Action, m.Code, m.Name,
                                  db.Flights.Where(f => f.Id == e.FlightId).Select(f => f.Code).FirstOrDefault(), u.PublicUid, e.OccurredAtUtc))
            .Take(15).ToListAsync(ct);

        return ServiceResult<DashboardDto>.Ok(new DashboardDto(
            actor.IsSphi ? "SPHI_UNIT" : "PHI_OWN", unitCode, q.From, q.To,
            Counts<MissionState>(missionStates.ToDictionary(x => x.Key, x => x.Count)),
            Counts<FlightState>(flightStates.ToDictionary(x => x.Key, x => x.Count)),
            mediaKinds.Where(x => x.Key == MediaKind.Image).Sum(x => x.Count),
            mediaKinds.Where(x => x.Key == MediaKind.Video).Sum(x => x.Count),
            frames,
            Counts<MediaProcessingState>(videoStates.ToDictionary(x => x.Key, x => x.Count)),
            Counts<AnalysisAttemptState>(attemptStates.ToDictionary(x => x.Key, x => x.Count)),
            current.Count(x => x.Provenance == InferenceProvenance.Real),
            current.Count(x => x.Provenance == InferenceProvenance.Mock),
            NotAvailable, selected, available, outcomes, activity,
            currentRun.Count, threshold, missedByAi, byClass));
    }

    private async Task<ReviewOutcomesDto> OutcomesAsync(List<long> detectionIds, CancellationToken ct)
    {
        var latest = await db.DetectionReviews
            .Where(r => detectionIds.Contains(r.DetectionId)
                        && !db.DetectionReviews.Any(n => n.DetectionId == r.DetectionId && n.ReviewerUserId == r.ReviewerUserId && n.VersionNo > r.VersionNo))
            .Select(r => new { r.DetectionId, r.Verdict }).ToListAsync(ct);
        var disputes = await db.ReviewDisputes.Where(d => detectionIds.Contains(d.DetectionId))
            .Select(d => new { d.DetectionId, d.State, d.EffectiveVerdict }).ToDictionaryAsync(d => d.DetectionId, ct);
        var verdicts = latest.GroupBy(r => r.DetectionId).ToDictionary(g => g.Key, g => g.Select(x => x.Verdict).Distinct().ToList());

        int notReviewed = 0, correct = 0, falsePositive = 0, wrongClass = 0, unsure = 0, disputed = 0;
        foreach (var id in detectionIds)
        {
            DetectionVerdict? outcome = null;
            if (disputes.TryGetValue(id, out var d))
            {
                if (d.State == ReviewDisputeState.Open) { disputed++; continue; }
                outcome = d.EffectiveVerdict;
            }
            else if (verdicts.TryGetValue(id, out var vs))
                outcome = vs.Count == 1 ? vs[0] : DetectionVerdict.Unsure; // reviewers differ without a dispute (e.g. UNSURE vs CORRECT)
            switch (outcome)
            {
                case null: notReviewed++; break;
                case DetectionVerdict.Correct: correct++; break;
                case DetectionVerdict.FalsePositive: falsePositive++; break;
                case DetectionVerdict.WrongClass: wrongClass++; break;
                default: unsure++; break;
            }
        }
        return new ReviewOutcomesDto(detectionIds.Count, notReviewed, correct, falsePositive, wrongClass, unsure, disputed);
    }

    /// <summary>Every enum value present (zero-filled) so the response shape is stable.</summary>
    private static Dictionary<string, int> Counts<T>(Dictionary<T, int> found) where T : struct, Enum =>
        Enum.GetValues<T>().ToDictionary(v => v.ToString(), v => found.GetValueOrDefault(v));
}
