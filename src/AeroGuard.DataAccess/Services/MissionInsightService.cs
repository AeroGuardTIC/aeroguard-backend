using AeroGuard.Business.Common;
using AeroGuard.Business.Media;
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
public class MissionInsightService(AeroGuardDbContext db, IMediaStorage storage, TimeProvider clock, Microsoft.Extensions.Options.IOptions<AeroGuard.Business.Analysis.AiInferenceOptions> ai) : IMissionInsightService, INotificationService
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

    public async Task<ServiceResult<AnalyticsReportResult>> GenerateAnalyticsReportAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (mission, fail) = await VisibleAsync<AnalyticsReportResult>(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        // Same rule as Inspection generation (S06 §06.6 / RPT-G06, A07): Owner and supervising SPHI; Editor default-deny, Viewers only read.
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (!OperationalScope.CanManage(await OperationalScope.AccessAsync(db, actor!, mission!.Id, ct)))
            return ServiceResult<AnalyticsReportResult>.Fail(ServiceError.Forbidden);
        var analytics = await AnalyticsAsync(actorId, missionCode, ct);
        if (!analytics.Succeeded)
            return ServiceResult<AnalyticsReportResult>.Fail(analytics.Error, analytics.Detail);
        var a = analytics.Value!;
        var threshold = ai.Value.ReviewConfidenceThreshold;
        var json = Reports.AnalyticsPdf.SnapshotJson(a, threshold);
        var snapshotSha = Reports.AnalyticsPdf.Sha256Hex(json);

        // Same source as the latest version: return it instead of a duplicate version.
        var latest = (await RowsAsync(mission.Id, ct)).FirstOrDefault();
        if (latest is not null && latest.SnapshotSha256 == snapshotSha)
            return ServiceResult<AnalyticsReportResult>.Ok(new AnalyticsReportResult(latest, false));

        var version = (latest?.VersionNo ?? 0) + 1;
        var code = $"{mission.Code}-A{version:D2}";
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow().UtcDateTime;
        var uid = await db.Users.Where(u => u.Id == actorId).Select(u => u.PublicUid).SingleAsync(ct);
        var pdf = Reports.AnalyticsPdf.Render(a, threshold, snapshotSha, now, uid, code);
        var key = $"analytics/{mission.Id:N}/{id:N}.pdf";
        var work = storage.CreateWorkDirectory();
        try
        {
            var local = Path.Combine(work, "analytics.pdf");
            await File.WriteAllBytesAsync(local, pdf, ct);
            var (size, sha) = await storage.ImportFileAsync(local, key, ct);
            db.AnalyticsReports.Add(new AnalyticsReport
            {
                Id = id, MissionId = mission.Id, OrganizationUnitId = mission.OrganizationUnitId, VersionNo = version, Code = code,
                TemplateId = Reports.AnalyticsPdf.TemplateId, CreatedByUserId = actorId, CreatedAtUtc = now, StorageKey = key, SizeBytes = size,
                Sha256 = sha, SnapshotSha256 = snapshotSha, ContainsMock = a.MockFindings > 0, SourceJson = json,
            });
            db.OperationalAuditEvents.Add(new OperationalAuditEvent
            {
                OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, ActorUserId = actorId, OccurredAtUtc = now,
                Action = "ANALYTICS_REPORT_GENERATED", Detail = $"{code} {Reports.AnalyticsPdf.TemplateId} snapshot sha256={snapshotSha}",
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never leave an unreferenced PDF behind; the version number stays free.
            db.ChangeTracker.Clear();
            try { storage.Delete(key); } catch (IOException) { }
            if (ex is DbUpdateException { InnerException: Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 } })
                return ServiceResult<AnalyticsReportResult>.Fail(ServiceError.Conflict, "Another analytics version was created at the same time. Try again.");
            throw;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
        var created = (await RowsAsync(mission.Id, ct)).Single(r => r.VersionNo == version);
        return ServiceResult<AnalyticsReportResult>.Ok(new AnalyticsReportResult(created, true));
    }

    // AG-TL-C06-M17-20261211-01: stored analytics PDFs (list and download) are for the Owner and the unit's SPHI only;
    // shared Viewers/Editors see analytics on screen but never the protected PDF.
    private async Task<(Mission? Mission, ServiceResult<T>? Fail)> ManagedAsync<T>(Guid actorId, string missionCode, CancellationToken ct)
    {
        var (mission, fail) = await VisibleAsync<T>(actorId, missionCode, ct);
        if (fail is not null)
            return (null, fail);
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        return OperationalScope.CanManage(await OperationalScope.AccessAsync(db, actor!, mission!.Id, ct))
            ? (mission, null)
            : (null, ServiceResult<T>.Fail(ServiceError.Forbidden));
    }

    public async Task<ServiceResult<IReadOnlyList<AnalyticsReportDto>>> AnalyticsReportsAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (mission, fail) = await ManagedAsync<IReadOnlyList<AnalyticsReportDto>>(actorId, missionCode, ct);
        return fail ?? ServiceResult<IReadOnlyList<AnalyticsReportDto>>.Ok(await RowsAsync(mission!.Id, ct));
    }

    public async Task<ServiceResult<MediaContent>> AnalyticsReportPdfAsync(Guid actorId, string missionCode, int versionNo, CancellationToken ct = default)
    {
        var (mission, fail) = await ManagedAsync<MediaContent>(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        var row = await db.AnalyticsReports.AsNoTracking().Where(r => r.MissionId == mission!.Id && r.VersionNo == versionNo)
            .Select(r => new { r.StorageKey, r.Code }).SingleOrDefaultAsync(ct);
        return row is null
            ? ServiceResult<MediaContent>.Fail(ServiceError.NotFound)
            : ServiceResult<MediaContent>.Ok(new MediaContent(storage.OpenRead(row.StorageKey), "application/pdf", $"AeroGuard-{row.Code}.pdf"));
    }

    private async Task<List<AnalyticsReportDto>> RowsAsync(Guid missionId, CancellationToken ct) =>
        (await (from r in db.AnalyticsReports.AsNoTracking()
                where r.MissionId == missionId
                join u in db.Users on r.CreatedByUserId equals u.Id
                orderby r.VersionNo descending
                select new { r.Code, r.VersionNo, r.CreatedAtUtc, u.PublicUid, r.TemplateId, r.SnapshotSha256, r.Sha256, r.SizeBytes, r.ContainsMock })
            .ToListAsync(ct))
        .Select(x => new AnalyticsReportDto(x.Code, x.VersionNo, x.CreatedAtUtc, x.PublicUid!, x.TemplateId, x.SnapshotSha256,
            Convert.ToHexStringLower(x.Sha256), x.SizeBytes, x.ContainsMock)).ToList();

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
