using AeroGuard.Business.Common;
using AeroGuard.Business.Review;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// R4c (D12, I-7.6): missed-by-AI risk records on images/frames whose CURRENT run has AI boxes. Optional and
/// disclosure-only (D12.2 a): nobody must affirm "no missed risk", and FINAL is never blocked by them. Same scope as
/// reviewing: invisible → 404, Viewer → 403, written only while the mission is Active. Records are append-only.
/// </summary>
public class MissedRiskService(AeroGuardDbContext db, TimeProvider clock, Microsoft.Extensions.Options.IOptions<AeroGuard.Business.Analysis.AiInferenceOptions> ai) : IMissedRiskService
{
    private const string NotATarget =
        "A missed-risk record is kept only on the current completed AI run of an image/frame that has AI boxes. For an image/frame without AI boxes, use its no-box decision.";

    public async Task<ServiceResult<IReadOnlyList<MissedRiskSourceDto>>> ListForJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<IReadOnlyList<MissedRiskSourceDto>>.Fail(ServiceError.Forbidden);
        var flightId = await (from j in db.AiJobs join f in OperationalScope.VisibleFlights(db, actor) on j.FlightId equals f.Id
                              where j.Id == jobId select (Guid?)f.Id).SingleOrDefaultAsync(ct);
        if (flightId is null)
            return ServiceResult<IReadOnlyList<MissedRiskSourceDto>>.Fail(ServiceError.NotFound);
        var jobAttempts = (await db.AnalysisAttempts.Where(a => a.JobId == jobId).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
        var targets = (await BoxedSourcesAsync(flightId.Value, ct)).Where(x => jobAttempts.Contains(x.AttemptId!.Value)).ToList();
        return ServiceResult<IReadOnlyList<MissedRiskSourceDto>>.Ok(await SummariesAsync(actor.Id, targets, ct));
    }

    public async Task<ServiceResult<MissedRiskSourceDto>> CreateAsync(Guid actorId, Guid attemptId, CreateMissedRiskRequest request, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.Forbidden);
        var target = await TargetAsync(actor, attemptId, ct);
        if (target is null)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.NotFound);
        var (mission, flightId, source) = target.Value;
        var denied = await GuardAsync(actor, mission, source, ct);
        if (denied is not null)
            return denied;
        var error = MissedRiskRules.Validate(request.RiskClass, request.Comment, request.Box, source!.Width, source.Height);
        if (error is not null)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.Validation, error);

        var now = clock.GetUtcNow().UtcDateTime;
        var key = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM dbo.AnalysisAttempts WITH (UPDLOCK, HOLDLOCK) WHERE Id = {attemptId}", ct);
        db.MissedRiskRecords.Add(Row(key, 1, attemptId, actor.Id, request.RiskClass, request.Comment!, request.Box, false, now));
        Audit(mission, flightId, "MISSED_RISK_RECORDED", actor.Id, $"{attemptId} {key} v1", now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult<MissedRiskSourceDto>.Ok((await SummariesAsync(actor.Id, [source], ct)).Single());
    }

    public async Task<ServiceResult<MissedRiskSourceDto>> AddVersionAsync(Guid actorId, Guid recordKey, MissedRiskVersionRequest request, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.Forbidden);
        var head = await db.MissedRiskRecords.AsNoTracking().Where(r => r.RecordKey == recordKey).OrderByDescending(r => r.VersionNo).FirstOrDefaultAsync(ct);
        if (head is null)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.NotFound);
        var target = await TargetAsync(actor, head.AttemptId, ct);
        if (target is null)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.NotFound);
        var (mission, flightId, source) = target.Value;
        if (head.ReviewerUserId != actor.Id)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.Forbidden, "Only the reviewer who recorded a missed risk can change or withdraw it.");
        var denied = await GuardAsync(actor, mission, source, ct);
        if (denied is not null)
            return denied;
        if (request.ExpectedVersion is null or < 1)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.Validation, "expectedVersion is required (the record's current version).");
        if (head.IsWithdrawn)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.InvalidState, "This record is withdrawn. Record a new missed risk instead.");
        // A withdrawal keeps the last text; an edit is validated like a new record.
        var (cls, comment, box) = request.Withdraw
            ? (head.RiskClass, head.Comment, Box(head))
            : (request.RiskClass, request.Comment, request.Box);
        if (!request.Withdraw)
        {
            var error = MissedRiskRules.Validate(cls, comment, box, source!.Width, source.Height);
            if (error is not null)
                return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.Validation, error);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM dbo.AnalysisAttempts WITH (UPDLOCK, HOLDLOCK) WHERE Id = {head.AttemptId}", ct);
        var current = await db.MissedRiskRecords.Where(r => r.RecordKey == recordKey).MaxAsync(r => r.VersionNo, ct);
        if (current != request.ExpectedVersion)
            return ServiceResult<MissedRiskSourceDto>.Stale(current.ToString());
        db.MissedRiskRecords.Add(Row(recordKey, current + 1, head.AttemptId, actor.Id, cls, comment!, box, request.Withdraw, now));
        Audit(mission, flightId, request.Withdraw ? "MISSED_RISK_WITHDRAWN" : "MISSED_RISK_EDITED", actor.Id, $"{head.AttemptId} {recordKey} v{current + 1}", now);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return ServiceResult<MissedRiskSourceDto>.Stale((current + 1).ToString());
        }
        return ServiceResult<MissedRiskSourceDto>.Ok((await SummariesAsync(actor.Id, [source!], ct)).Single());
    }

    /// <summary>Viewer → 403; mission not Active or not a current boxed run → 409. Null when the write may go ahead.</summary>
    private async Task<ServiceResult<MissedRiskSourceDto>?> GuardAsync(OperationalActor actor, Mission mission, EvidenceSource? source, CancellationToken ct)
    {
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, mission.Id, ct)))
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.Forbidden);
        if (mission.State != MissionState.Active)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.InvalidState, "Missed risks can be recorded only while the mission is Active.");
        if (source is null)
            return ServiceResult<MissedRiskSourceDto>.Fail(ServiceError.InvalidState, NotATarget);
        return null;
    }

    /// <summary>The attempt's mission and flight (visible, else null = 404) and the source when it is the current boxed run.</summary>
    private async Task<(Mission Mission, Guid FlightId, EvidenceSource? Source)?> TargetAsync(OperationalActor actor, Guid attemptId, CancellationToken ct)
    {
        var row = await (from a in db.AnalysisAttempts
                         join j in db.AiJobs on a.JobId equals j.Id
                         join f in OperationalScope.VisibleFlights(db, actor) on j.FlightId equals f.Id
                         join m in db.Missions on f.MissionId equals m.Id
                         where a.Id == attemptId
                         select new { Mission = m, FlightId = f.Id }).AsNoTracking().SingleOrDefaultAsync(ct);
        if (row is null)
            return null;
        var source = (await BoxedSourcesAsync(row.FlightId, ct)).SingleOrDefault(x => x.AttemptId == attemptId);
        return (row.Mission, row.FlightId, source);
    }

    /// <summary>Current completed runs WITH at least one AI box at or above the review threshold (the complement of C-04 4.1 no-box).</summary>
    private async Task<List<EvidenceSource>> BoxedSourcesAsync(Guid flightId, CancellationToken ct) =>
        (await FlightEvidence.LoadAsync(db, [flightId], ct, ai.Value.ReviewConfidenceThreshold))[flightId].Sources
            .Where(x => x.State == AnalysisAttemptState.Completed && x.Detections.Count > 0 && x.AttemptId is not null).ToList();

    private async Task<List<MissedRiskSourceDto>> SummariesAsync(Guid actorId, List<EvidenceSource> sources, CancellationToken ct)
    {
        var ids = sources.Select(x => x.AttemptId!.Value).ToList();
        var rows = await db.MissedRiskRecords.AsNoTracking().Where(r => ids.Contains(r.AttemptId)).ToListAsync(ct);
        // Records on superseded runs of the same images/frames (a frame id, or an image's media id).
        var units = sources.Select(x => x.FrameId ?? x.MediaId).ToList();
        var earlier = await (from r in db.MissedRiskRecords
                             join a in db.AnalysisAttempts on r.AttemptId equals a.Id
                             join i in db.AiJobItems on a.JobItemId equals i.Id
                             where !ids.Contains(r.AttemptId) && units.Contains(i.VideoFrameId ?? i.MediaAssetId!.Value)
                             select new { Unit = i.VideoFrameId ?? i.MediaAssetId!.Value, Row = r }).AsNoTracking().ToListAsync(ct);
        var reviewerIds = rows.Concat(earlier.Select(e => e.Row)).Select(r => r.ReviewerUserId).Distinct().ToList();
        var uids = await db.Users.Where(u => reviewerIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.PublicUid, ct);
        List<MissedRiskRecordDto> Chains(IEnumerable<MissedRiskRecord> list) => list.GroupBy(r => r.RecordKey)
            .Select(g =>
            {
                var versions = g.OrderBy(r => r.VersionNo).Select(Dto).ToList();
                var first = g.First();
                return new MissedRiskRecordDto(g.Key, uids.GetValueOrDefault(first.ReviewerUserId, "unknown"), first.ReviewerUserId == actorId, versions[^1], versions);
            })
            .OrderBy(r => r.Versions[0].CreatedAtUtc).ToList();
        return sources.Select(x => new MissedRiskSourceDto(x.AttemptId!.Value, x.MediaId, x.FrameId, x.Name, x.TimestampMs, x.Width, x.Height,
            Chains(rows.Where(r => r.AttemptId == x.AttemptId)),
            Chains(earlier.Where(e => e.Unit == (x.FrameId ?? x.MediaId)).Select(e => e.Row)).Where(c => !c.Current.IsWithdrawn).ToList())).ToList();
    }

    private static MissedRiskVersionDto Dto(MissedRiskRecord r) => new(r.VersionNo, r.RiskClass, r.Comment, Box(r), r.IsWithdrawn, r.CreatedAtUtc);

    private static MissedRiskBox? Box(MissedRiskRecord r) =>
        r is { BoxXMin: { } a, BoxYMin: { } b, BoxXMax: { } c, BoxYMax: { } d } ? new MissedRiskBox(a, b, c, d) : null;

    private static MissedRiskRecord Row(Guid key, int version, Guid attemptId, Guid reviewer, string? cls, string comment, MissedRiskBox? box, bool withdrawn, DateTime now) => new()
    {
        RecordKey = key, VersionNo = version, AttemptId = attemptId, ReviewerUserId = reviewer, RiskClass = cls, Comment = comment.Trim(),
        BoxXMin = box?.XMin, BoxYMin = box?.YMin, BoxXMax = box?.XMax, BoxYMax = box?.YMax, IsWithdrawn = withdrawn, CreatedAtUtc = now,
    };

    private void Audit(Mission mission, Guid flightId, string action, Guid actorId, string detail, DateTime now) =>
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, FlightId = flightId,
            Action = action, ActorUserId = actorId, OccurredAtUtc = now, Detail = detail,
        });
}
