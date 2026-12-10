using AeroGuard.Business.Common;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using AeroGuard.Models.Identity;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// Read-only mission views for every current reader (Owner, supervising SPHI, Editor, Viewer); SA and outsiders get nothing.
/// Analytics (D66) and the redacted activity list (CR-AUDIT-01, approval relayed by Thikal 2026-11-21).
/// </summary>
public class MissionInsightService(AeroGuardDbContext db, Microsoft.Extensions.Options.IOptions<AeroGuard.Business.Analysis.AiInferenceOptions> ai) : IMissionInsightService, INotificationService
{
    /// <summary>Per-attempt AI events are too fine-grained; the job events already say what happened.</summary>
    private static readonly string[] ActivityExcluded = ["AI_ATTEMPT_COMPLETED", "AI_ATTEMPT_FAILED", "AI_ATTEMPT_BLOCKED"];
    private static readonly string[] StateActions = ["MISSION_STATE_CHANGED", "FLIGHT_STATE_CHANGED", "FLIGHT_STATE_DERIVED"];

    public async Task<ServiceResult<MissionAnalyticsDto>> AnalyticsAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (mission, fail) = await VisibleAsync<MissionAnalyticsDto>(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        var flights = await db.Flights.Where(f => f.MissionId == mission!.Id).OrderBy(f => f.FlightNo).Select(f => new { f.Id, f.Code }).ToListAsync(ct);
        var evidence = await FlightEvidence.LoadAsync(db, flights.Select(f => f.Id).ToList(), ct, ai.Value.ReviewConfidenceThreshold);
        var rows = flights.SelectMany(f => evidence[f.Id].Sources.SelectMany(s => s.Detections.Select(d => (Flight: f.Code, Det: d)))).ToList();
        var sources = evidence.Values.SelectMany(e => e.Sources).ToList();
        int disputed = rows.Count(r => r.Det.Dispute == ReviewDisputeState.Open), reviewed = rows.Count(r => r.Det.Effective is not null);
        return ServiceResult<MissionAnalyticsDto>.Ok(new MissionAnalyticsDto(
            mission!.Code, rows.Count, reviewed, rows.Count - reviewed - disputed, disputed,
            rows.Count(r => r.Det.Provenance == InferenceProvenance.Mock), rows.Count(r => r.Det.Provenance == InferenceProvenance.Real),
            sources.Count(s => s.State == AnalysisAttemptState.Completed),
            sources.Count(s => s.State is AnalysisAttemptState.Failed or AnalysisAttemptState.Blocked),
            rows.GroupBy(r => r.Det.ClassName).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
            flights.ToDictionary(f => f.Code, f => rows.Count(r => r.Flight == f.Code))));
    }

    public async Task<ServiceResult<AnalyticsPdfFile>> AnalyticsPdfAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (mission, fail) = await VisibleAsync<AnalyticsPdfFile>(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        // Same rule as Inspection generation (S06 §06.6 / RPT-G06, A07): Owner and supervising SPHI; Editor default-deny, Viewers only read.
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (!OperationalScope.CanManage(await OperationalScope.AccessAsync(db, actor!, mission!.Id, ct)))
            return ServiceResult<AnalyticsPdfFile>.Fail(ServiceError.Forbidden);
        var analytics = await AnalyticsAsync(actorId, missionCode, ct);
        if (!analytics.Succeeded)
            return ServiceResult<AnalyticsPdfFile>.Fail(analytics.Error, analytics.Detail);
        var a = analytics.Value!;
        var threshold = ai.Value.ReviewConfidenceThreshold;
        var json = Reports.AnalyticsPdf.SnapshotJson(a, threshold);
        var sha = Reports.AnalyticsPdf.Sha256Hex(json);
        var now = DateTime.UtcNow;
        var uid = await db.Users.Where(u => u.Id == actorId).Select(u => u.PublicUid).SingleAsync(ct);
        var pdf = Reports.AnalyticsPdf.Render(a, threshold, sha, now, uid);
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, ActorUserId = actorId, OccurredAtUtc = now,
            Action = "ANALYTICS_PDF_GENERATED", Detail = $"{Reports.AnalyticsPdf.TemplateId}; snapshot sha256 {sha}",
        });
        await db.SaveChangesAsync(ct);
        return ServiceResult<AnalyticsPdfFile>.Ok(new AnalyticsPdfFile(pdf, $"{a.MissionCode}-analytics.pdf", sha));
    }

    public async Task<ServiceResult<IReadOnlyList<MissionActivityDto>>> ActivityAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (mission, fail) = await VisibleAsync<IReadOnlyList<MissionActivityDto>>(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        // shortcut: newest 300 events; add paging when a mission's history grows past that.
        var rows = await (from e in db.OperationalAuditEvents
                          join u in db.Users on e.ActorUserId equals u.Id
                          where e.MissionId == mission!.Id && !ActivityExcluded.Contains(e.Action)
                          orderby e.Id descending
                          select new
                          {
                              e.OccurredAtUtc, e.Action, u.PublicUid, e.Detail,
                              Flight = db.Flights.Where(f => f.Id == e.FlightId).Select(f => f.Code).FirstOrDefault(),
                          }).Take(300).AsNoTracking().ToListAsync(ct);
        // Allowlist projection: Detail is shown only as the "From->To" part of a state change (never reasons, hashes or ids).
        return ServiceResult<IReadOnlyList<MissionActivityDto>>.Ok(rows.Select(r => new MissionActivityDto(r.OccurredAtUtc, r.Action, r.PublicUid, r.Flight,
            StateActions.Contains(r.Action) && r.Detail is not null ? r.Detail.Split(';')[0].Trim() : null)).ToList());
    }

    public async Task<ServiceResult<IReadOnlyList<NotificationDto>>> ListAsync(Guid userId, CancellationToken ct = default)
    {
        // Re-checked at read time: a revoked grantee or a transferred PHI no longer sees the mission's notifications.
        var actor = await OperationalScope.LoadActorAsync(db, userId, ct);
        var visible = actor is null ? db.Missions.Where(_ => false) : OperationalScope.VisibleMissions(db, actor);
        var rows = await (from n in db.Notifications
                          where n.RecipientUserId == userId && (n.MissionId == null || visible.Any(m => m.Id == n.MissionId))
                          orderby n.CreatedAtUtc descending
                          select new NotificationDto(n.Id, n.Category, n.Text, n.Link,
                              db.Missions.Where(m => m.Id == n.MissionId).Select(m => m.Code).FirstOrDefault(), n.CreatedAtUtc, n.ReadAtUtc != null))
            .Take(100).AsNoTracking().ToListAsync(ct);
        return ServiceResult<IReadOnlyList<NotificationDto>>.Ok(rows);
    }

    public async Task<ServiceResult> MarkReadAsync(Guid userId, Guid notificationId, CancellationToken ct = default)
    {
        var changed = await db.Notifications.Where(n => n.Id == notificationId && n.RecipientUserId == userId && n.ReadAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAtUtc, DateTime.UtcNow), ct);
        // Someone else's id (or an unknown one) gives the same 404; an already-read row is a no-op.
        return changed == 1 || await db.Notifications.AnyAsync(n => n.Id == notificationId && n.RecipientUserId == userId, ct)
            ? ServiceResult.Ok()
            : ServiceResult.Fail(ServiceError.NotFound);
    }

    private async Task<(Mission?, ServiceResult<T>?)> VisibleAsync<T>(Guid actorId, string code, CancellationToken ct)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return (null, ServiceResult<T>.Fail(ServiceError.Forbidden));
        var mission = OperationalCodes.IsMissionCode(code)
            ? await OperationalScope.VisibleMissions(db, actor).AsNoTracking().SingleOrDefaultAsync(m => m.Code == code, ct)
            : null;
        return mission is null ? (null, ServiceResult<T>.Fail(ServiceError.NotFound)) : (mission, null);
    }
}
