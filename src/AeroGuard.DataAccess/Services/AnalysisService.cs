using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Common;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// Manual AI jobs (S08 §08.3–08.6). Authorization and the frozen selection are settled before anything is queued;
/// upload never starts AI. Same scope as missions: invisible → 404, SUPER_ADMIN/unit-less → 403.
/// </summary>
public partial class AnalysisService(AeroGuardDbContext db, IOptions<AiInferenceOptions> options, TimeProvider clock, FlightProgress progress) : IAnalysisService
{
    // Same gate as upload: Reviewed/Completed flights and non-Active missions are read-only (D60/D61, OPS-G19).
    private static readonly FlightState[] AnalyzableFlightStates = [FlightState.Planned, FlightState.Uploaded, FlightState.Analyzed];
    private static readonly AnalysisAttemptState[] Active = [AnalysisAttemptState.Queued, AnalysisAttemptState.Processing];
    private readonly AiInferenceOptions _opt = options.Value;

    public async Task<ServiceResult<Created<AnalysisJobDto>>> CreateJobAsync(Guid actorId, string flightCode, CreateAnalysisJobRequest request, string? idempotencyKey, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<Created<AnalysisJobDto>>(ServiceError.Forbidden);
        var target = await FindTargetAsync(actor, flightCode, ct);
        if (target is null)
            return Fail<Created<AnalysisJobDto>>(ServiceError.NotFound);
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, target.Mission.Id, ct)))
            return Fail<Created<AnalysisJobDto>>(ServiceError.Forbidden); // Viewer
        var stateError = LifecycleError(target.Mission, target.Flight);
        if (stateError is not null)
            return Fail<Created<AnalysisJobDto>>(ServiceError.InvalidState, stateError);
        if (idempotencyKey is not null && !KeyPattern().IsMatch(idempotencyKey))
            return Fail<Created<AnalysisJobDto>>(ServiceError.Validation, "Idempotency-Key must be 8-64 characters of A-Z, a-z, 0-9, '-' or '_'.");

        if (request.SelectionMode is null || !request.SelectionMode.All(char.IsAsciiLetter)
            || !Enum.TryParse<AnalysisSelectionMode>(request.SelectionMode, true, out var mode))
            return Fail<Created<AnalysisJobDto>>(ServiceError.Validation, "selectionMode must be SINGLE, SELECTED or ALL.");
        var mediaIds = request.MediaIds ?? [];
        var frameIds = request.FrameIds ?? [];
        var requested = mediaIds.Count + frameIds.Count;
        var selectorError = mode switch
        {
            AnalysisSelectionMode.All when requested > 0 => "ALL takes no mediaIds or frameIds.",
            AnalysisSelectionMode.Single when requested != 1 => "SINGLE needs exactly one mediaId or frameId.",
            AnalysisSelectionMode.Selected when requested == 0 => "SELECTED needs at least one mediaId or frameId.",
            _ when requested > _opt.MaxSelection => $"At most {_opt.MaxSelection} items can be selected.",
            _ when mediaIds.Distinct().Count() != mediaIds.Count || frameIds.Distinct().Count() != frameIds.Count => "Selected IDs must not repeat.",
            _ => null,
        };
        if (selectorError is not null)
            return Fail<Created<AnalysisJobDto>>(ServiceError.Validation, selectorError);

        var requestHash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{mode}|{string.Join(',', mediaIds.Order())}|{string.Join(',', frameIds.Order())}"));
        var operation = "ai.job:" + flightCode;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockFlightAsync(target.Flight.Id, ct);

        // Receipt before busy check: a valid replay must not turn into a busy-image conflict (S08 §08.6).
        if (idempotencyKey is not null)
        {
            var receipt = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(
                r => r.ActorUserId == actor.Id && r.Operation == operation && r.Key == idempotencyKey, ct);
            if (receipt is not null)
            {
                await tx.CommitAsync(ct);
                if (!receipt.RequestHash.SequenceEqual(requestHash))
                    return Fail<Created<AnalysisJobDto>>(ServiceError.IdempotencyConflict, "This Idempotency-Key was already used with a different selection.");
                var original = await GetJobAsync(actorId, receipt.ResourceId, ct);
                return original.Succeeded
                    ? ServiceResult<Created<AnalysisJobDto>>.Ok(new Created<AnalysisJobDto>(original.Value!, true))
                    : Fail<Created<AnalysisJobDto>>(original.Error, original.Detail);
            }
        }

        // Eligible sources: still images of THIS flight, and frames of THIS flight's completed video extractions.
        var images = db.MediaAssets.Where(a => a.FlightId == target.Flight.Id && a.Kind == MediaKind.Image);
        var frames = from fr in db.VideoFrames
                     join a in db.MediaAssets on fr.MediaAssetId equals a.Id
                     where a.FlightId == target.Flight.Id && a.ProcessingState == MediaProcessingState.Completed
                     select fr;
        if (mode != AnalysisSelectionMode.All)
        {
            images = images.Where(a => mediaIds.Contains(a.Id));
            frames = frames.Where(f => frameIds.Contains(f.Id));
        }
        var sources = (await images.OrderBy(a => a.UploadedAtUtc).ThenBy(a => a.Id)
                .Select(a => new Source(a.Id, null, a.Sha256)).ToListAsync(ct))
            .Concat(await frames.OrderBy(f => f.MediaAssetId).ThenBy(f => f.FrameIndex)
                .Select(f => new Source(null, f.Id, f.Sha256)).ToListAsync(ct))
            .ToList();

        if (mode != AnalysisSelectionMode.All && sources.Count != requested)
            return Fail<Created<AnalysisJobDto>>(ServiceError.Validation,
                "One or more selected IDs are not analyzable images or extracted frames of this flight.");
        if (sources.Count == 0)
            return Fail<Created<AnalysisJobDto>>(ServiceError.InvalidState, "This flight has no analyzable images or extracted frames.");
        if (sources.Count > _opt.MaxSelection)
            return Fail<Created<AnalysisJobDto>>(ServiceError.Validation, $"This flight has more than {_opt.MaxSelection} items; select a subset.");

        if (await AnyBusyAsync(target.Flight.Id, sources, ct))
            return Fail<Created<AnalysisJobDto>>(ServiceError.Conflict,
                "One or more selected items are already queued or being analyzed. Wait for that job to finish.");

        var now = clock.GetUtcNow().UtcDateTime;
        var job = new AiJob
        {
            Id = Guid.NewGuid(), OrganizationUnitId = target.Mission.OrganizationUnitId, MissionId = target.Mission.Id,
            FlightId = target.Flight.Id, RequestedByUserId = actor.Id, SelectionMode = mode, ItemCount = sources.Count,
            State = AnalysisJobState.Queued, CreatedAtUtc = now, UpdatedAtUtc = now,
        };
        db.AiJobs.Add(job);
        for (var i = 0; i < sources.Count; i++)
        {
            var item = new AiJobItem
            {
                Id = Guid.NewGuid(), JobId = job.Id, Ordinal = i + 1, MediaAssetId = sources[i].MediaId,
                VideoFrameId = sources[i].FrameId, SourceSha256 = sources[i].Sha256,
            };
            db.AiJobItems.Add(item);
            db.AnalysisAttempts.Add(NewAttempt(job.Id, item.Id, 1, actor.Id, now));
        }
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = job.OrganizationUnitId, MissionId = job.MissionId, FlightId = job.FlightId,
            Action = "AI_JOB_CREATED", ActorUserId = actor.Id, OccurredAtUtc = now,
            Detail = $"{job.Id} mode={mode.ToString().ToUpperInvariant()} items={sources.Count}",
        });
        if (idempotencyKey is not null)
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                ActorUserId = actor.Id, Operation = operation, Key = idempotencyKey, RequestHash = requestHash,
                ResourceId = job.Id, CreatedAtUtc = now,
            });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await progress.RecalculateAsync(target.Flight.Id, actor.Id, ct); // a new run is not finished: back to Uploaded

        var dto = await GetJobAsync(actorId, job.Id, ct);
        return ServiceResult<Created<AnalysisJobDto>>.Ok(new Created<AnalysisJobDto>(dto.Value!, false));
    }

    public async Task<ServiceResult<AnalysisJobDto>> RetryFailedAsync(Guid actorId, Guid jobId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<AnalysisJobDto>(ServiceError.Forbidden);
        var target = await (from j in db.AiJobs
                            join f in OperationalScope.VisibleFlights(db, actor) on j.FlightId equals f.Id
                            join m in db.Missions on f.MissionId equals m.Id
                            where j.Id == jobId
                            select new Target(f, m)).AsNoTracking().SingleOrDefaultAsync(ct);
        if (target is null)
            return Fail<AnalysisJobDto>(ServiceError.NotFound);
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, target.Mission.Id, ct)))
            return Fail<AnalysisJobDto>(ServiceError.Forbidden); // Viewer
        var stateError = LifecycleError(target.Mission, target.Flight);
        if (stateError is not null)
            return Fail<AnalysisJobDto>(ServiceError.InvalidState, stateError);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockFlightAsync(target.Flight.Id, ct);
        await LockJobAsync(db, jobId, ct);
        var failed =await (from a in LatestAttempts(jobId)
                            join i in db.AiJobItems on a.JobItemId equals i.Id
                            where a.State == AnalysisAttemptState.Failed || a.State == AnalysisAttemptState.Blocked
                            select new { a.JobItemId, a.AttemptNumber, i.MediaAssetId, i.VideoFrameId, i.SourceSha256 }).ToListAsync(ct);
        if (failed.Count == 0)
            return Fail<AnalysisJobDto>(ServiceError.InvalidState, "This job has no failed or blocked items to retry.");
        if (await AnyBusyAsync(target.Flight.Id, failed.Select(f => new Source(f.MediaAssetId, f.VideoFrameId, f.SourceSha256)).ToList(), ct))
            return Fail<AnalysisJobDto>(ServiceError.Conflict, "One or more of these items are already queued or being analyzed in another job.");

        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var f in failed)
            db.AnalysisAttempts.Add(NewAttempt(jobId, f.JobItemId, f.AttemptNumber + 1, actor.Id, now));
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = target.Mission.OrganizationUnitId, MissionId = target.Mission.Id, FlightId = target.Flight.Id,
            Action = "AI_JOB_RETRY_REQUESTED", ActorUserId = actor.Id, OccurredAtUtc = now, Detail = $"{jobId} items={failed.Count}",
        });
        await db.SaveChangesAsync(ct);
        await RecomputeJobStateAsync(db, jobId, now, ct);
        await tx.CommitAsync(ct);
        await progress.RecalculateAsync(target.Flight.Id, actor.Id, ct);
        return await GetJobAsync(actorId, jobId, ct);
    }

    public async Task<ServiceResult<IReadOnlyList<AnalysisJobDto>>> ListForFlightAsync(Guid actorId, string flightCode, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<IReadOnlyList<AnalysisJobDto>>(ServiceError.Forbidden);
        var flightId = await OperationalScope.VisibleFlights(db, actor).Where(f => f.Code == flightCode).Select(f => (Guid?)f.Id).SingleOrDefaultAsync(ct);
        if (flightId is null)
            return Fail<IReadOnlyList<AnalysisJobDto>>(ServiceError.NotFound);
        // shortcut: unpaged (a flight has few jobs); add paging if jobs per flight grow large.
        var jobs = await ProjectJobsAsync(db.AiJobs.Where(j => j.FlightId == flightId), false, ct);
        return ServiceResult<IReadOnlyList<AnalysisJobDto>>.Ok(jobs);
    }

    public async Task<ServiceResult<IReadOnlyList<AnalysisJobDto>>> ListForMediaAsync(Guid actorId, Guid mediaId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<IReadOnlyList<AnalysisJobDto>>(ServiceError.Forbidden);
        var visible = await (from a in db.MediaAssets
                             join f in OperationalScope.VisibleFlights(db, actor) on a.FlightId equals f.Id
                             where a.Id == mediaId
                             select a.Id).AnyAsync(ct);
        if (!visible)
            return Fail<IReadOnlyList<AnalysisJobDto>>(ServiceError.NotFound);
        // Jobs that analysed this image, or any frame of this video (a flight-wide ALL job counts too).
        var frameIds = db.VideoFrames.Where(fr => fr.MediaAssetId == mediaId).Select(fr => fr.Id);
        var jobs = db.AiJobs.Where(j => db.AiJobItems.Any(i => i.JobId == j.Id
            && (i.MediaAssetId == mediaId || (i.VideoFrameId != null && frameIds.Contains(i.VideoFrameId.Value)))));
        return ServiceResult<IReadOnlyList<AnalysisJobDto>>.Ok(await ProjectJobsAsync(jobs, false, ct));
    }

    public async Task<ServiceResult<AnalysisJobDto>> GetJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<AnalysisJobDto>(ServiceError.Forbidden);
        var job = (await ProjectJobsAsync(VisibleJobs(actor).Where(j => j.Id == jobId), true, ct)).SingleOrDefault();
        return job is null ? Fail<AnalysisJobDto>(ServiceError.NotFound) : ServiceResult<AnalysisJobDto>.Ok(job);
    }

    public async Task<ServiceResult<IReadOnlyList<DetectionDto>>> GetDetectionsAsync(Guid actorId, Guid jobId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<IReadOnlyList<DetectionDto>>(ServiceError.Forbidden);
        if (!await VisibleJobs(actor).AnyAsync(j => j.Id == jobId, ct))
            return Fail<IReadOnlyList<DetectionDto>>(ServiceError.NotFound);
        var rows = await (from d in db.Detections
                          join a in db.AnalysisAttempts on d.AttemptId equals a.Id
                          join i in db.AiJobItems on a.JobItemId equals i.Id
                          where a.JobId == jobId
                          orderby i.Ordinal, a.AttemptNumber, d.LocalIndex
                          select new { d, a, i }).AsNoTracking().ToListAsync(ct);
        return ServiceResult<IReadOnlyList<DetectionDto>>.Ok(rows.Select(r => new DetectionDto(
            r.d.Id, jobId, r.i.Id, r.a.Id, r.a.AttemptNumber, r.i.MediaAssetId, r.i.VideoFrameId, r.d.LocalIndex, r.d.ClassId,
            r.d.ClassName, r.d.Confidence, r.d.XMin, r.d.YMin, r.d.XMax, r.d.YMax, r.a.ImageWidth!.Value, r.a.ImageHeight!.Value,
            AnalysisRules.CoordinateFrame, Wire(r.d.Provenance), r.a.EngineName, r.a.ModelName, r.a.ModelVersion, r.d.CreatedAtUtc,
            _opt.ReviewConfidenceThreshold is { } t && r.d.Confidence < t)).ToList());
    }

    /// <summary>
    /// Job-row lock. Every transaction that changes a job's attempts takes it FIRST, so finishers and retries
    /// serialize per job and cannot deadlock on each other's attempt rows.
    /// </summary>
    internal static Task LockJobAsync(AeroGuardDbContext db, Guid jobId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM dbo.AiJobs WITH (UPDLOCK, HOLDLOCK) WHERE Id = {jobId}", ct);

    /// <summary>Recomputes the job aggregate; the caller already holds the job-row lock.</summary>
    internal static async Task RecomputeJobStateAsync(AeroGuardDbContext db, Guid jobId, DateTime now, CancellationToken ct)
    {
        var latest = await LatestAttempts(db, jobId).Select(a => a.State).ToListAsync(ct);
        var state = AnalysisRules.Aggregate(latest);
        await db.AiJobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, state).SetProperty(j => j.UpdatedAtUtc, now), ct);
    }

    internal static IQueryable<AnalysisAttempt> LatestAttempts(AeroGuardDbContext db, Guid jobId) =>
        db.AnalysisAttempts.Where(a => a.JobId == jobId
            && !db.AnalysisAttempts.Any(n => n.JobItemId == a.JobItemId && n.AttemptNumber > a.AttemptNumber));

    private IQueryable<AnalysisAttempt> LatestAttempts(Guid jobId) => LatestAttempts(db, jobId);

    internal static string Wire(InferenceProvenance p) => p.ToString().ToUpperInvariant();

    private IQueryable<AiJob> VisibleJobs(OperationalActor actor) =>
        from j in db.AiJobs join f in OperationalScope.VisibleFlights(db, actor) on j.FlightId equals f.Id select j;

    private async Task<Target?> FindTargetAsync(OperationalActor actor, string flightCode, CancellationToken ct) =>
        await (from f in OperationalScope.VisibleFlights(db, actor)
               join m in db.Missions on f.MissionId equals m.Id
               where f.Code == flightCode
               select new Target(f, m)).AsNoTracking().SingleOrDefaultAsync(ct);

    private static string? LifecycleError(Mission mission, Flight flight) =>
        mission.State != MissionState.Active || !AnalyzableFlightStates.Contains(flight.State)
            ? "AI can be requested only for an Active mission and a flight that is not yet Reviewed or Completed."
            : null;

    /// <summary>Serializes job creation and retry per flight, so the busy-image check cannot race.</summary>
    private Task LockFlightAsync(Guid flightId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM dbo.Flights WITH (UPDLOCK, HOLDLOCK) WHERE Id = {flightId}", ct);

    private async Task<bool> AnyBusyAsync(Guid flightId, IReadOnlyList<Source> sources, CancellationToken ct)
    {
        var busy = await (from a in db.AnalysisAttempts
                          join i in db.AiJobItems on a.JobItemId equals i.Id
                          join j in db.AiJobs on i.JobId equals j.Id
                          where j.FlightId == flightId && Active.Contains(a.State)
                          select new { i.MediaAssetId, i.VideoFrameId }).ToListAsync(ct);
        return busy.Any(b => sources.Any(s => (s.MediaId is not null && s.MediaId == b.MediaAssetId) || (s.FrameId is not null && s.FrameId == b.VideoFrameId)));
    }

    private static AnalysisAttempt NewAttempt(Guid jobId, Guid itemId, int number, Guid actorId, DateTime now) => new()
    {
        Id = Guid.NewGuid(), JobId = jobId, JobItemId = itemId, AttemptNumber = number, State = AnalysisAttemptState.Queued,
        RequestedByUserId = actorId, CreatedAtUtc = now,
    };

    private async Task<IReadOnlyList<AnalysisJobDto>> ProjectJobsAsync(IQueryable<AiJob> query, bool withItems, CancellationToken ct)
    {
        var jobs = await (from j in query
                          join f in db.Flights on j.FlightId equals f.Id
                          join m in db.Missions on f.MissionId equals m.Id
                          join u in db.Users on j.RequestedByUserId equals u.Id
                          orderby j.CreatedAtUtc descending
                          select new { Job = j, FlightCode = f.Code, MissionCode = m.Code, u.PublicUid }).AsNoTracking().ToListAsync(ct);
        var ids = jobs.Select(j => j.Job.Id).ToList();
        var attempts = await db.AnalysisAttempts.AsNoTracking().Where(a => ids.Contains(a.JobId)).ToListAsync(ct);
        var items = withItems ? await db.AiJobItems.AsNoTracking().Where(i => ids.Contains(i.JobId)).ToListAsync(ct) : [];

        return jobs.Select(j =>
        {
            var mine = attempts.Where(a => a.JobId == j.Job.Id).ToList();
            var latest = mine.GroupBy(a => a.JobItemId).Select(g => g.MaxBy(a => a.AttemptNumber)!.State).ToList();
            var latestStates = latest.GroupBy(s => s.ToString()).ToDictionary(g => g.Key, g => g.Count());
            // Derived from the attempts (claims don't touch the job row); the stored State is only a cache.
            var state = AnalysisRules.Aggregate(latest);
            var itemDtos = withItems
                ? items.Where(i => i.JobId == j.Job.Id).OrderBy(i => i.Ordinal).Select(i => new AnalysisItemDto(
                    i.Id, i.Ordinal, i.MediaAssetId, i.VideoFrameId, Convert.ToHexString(i.SourceSha256).ToLowerInvariant(),
                    mine.Where(a => a.JobItemId == i.Id).OrderBy(a => a.AttemptNumber).Select(ToDto).ToList())).ToList()
                : null;
            var provenances = mine.Where(a => a.Provenance is not null).Select(a => Wire(a.Provenance!.Value))
                .Distinct().Order(StringComparer.Ordinal).ToList();
            return new AnalysisJobDto(j.Job.Id, j.FlightCode, j.MissionCode, j.Job.SelectionMode.ToString().ToUpperInvariant(),
                state.ToString(), j.Job.ItemCount, latestStates, j.PublicUid, j.Job.CreatedAtUtc, j.Job.UpdatedAtUtc, itemDtos, provenances);
        }).ToList();
    }

    private static AnalysisAttemptDto ToDto(AnalysisAttempt a) => new(
        a.Id, a.AttemptNumber, a.State.ToString(), a.DeliveryCount, a.Provenance is { } p ? Wire(p) : null, a.EngineName,
        a.ModelName, a.ModelVersion, a.ImageWidth, a.ImageHeight, a.DetectionCount, a.FailureCode, a.FailureDetail,
        a.CreatedAtUtc, a.StartedAtUtc, a.FinishedAtUtc, a.CheckpointSha256, a.ClassMapSha256);

    private sealed record Source(Guid? MediaId, Guid? FrameId, byte[] Sha256);
    private sealed record Target(Flight Flight, Mission Mission);

    private static ServiceResult<T> Fail<T>(ServiceError error, string? detail = null) => ServiceResult<T>.Fail(error, detail);

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex KeyPattern();
}
