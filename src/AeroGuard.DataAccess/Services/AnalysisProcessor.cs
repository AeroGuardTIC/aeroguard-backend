using System.Security.Cryptography;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AeroGuard.DataAccess.Services;

public enum AnalysisOutcome { NothingToDo, Completed, Failed, Blocked, Requeued, LeaseLost }

/// <summary>
/// Claims one queued attempt at a time (UPDLOCK/READPAST lease), verifies the frozen source hash, runs the configured
/// adapter, validates every box against server-read image dimensions and commits only if it still owns the lease
/// (fencing on DeliveryCount). Redelivery after a crash or transient error reuses the SAME attempt (D59).
/// </summary>
public class AnalysisProcessor(
    AeroGuardDbContext db,
    IMediaStorage storage,
    IAiInferenceAdapter adapter,
    IOptions<AiInferenceOptions> options,
    TimeProvider clock,
    FlightProgress progress,
    ILogger<AnalysisProcessor> log)
{
    private readonly AiInferenceOptions _opt = options.Value;

    /// <param name="onlyJobId">Restrict the claim to one job (tests / targeted processing); null = next in queue.</param>
    public async Task<(AnalysisOutcome Outcome, Guid? AttemptId)> ProcessNextAsync(CancellationToken ct = default, Guid? onlyJobId = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var leaseUntil = now.AddSeconds(_opt.LeaseSeconds);
        // OUTPUT ... INTO: SQL Server rejects a bare OUTPUT clause on a table with triggers.
        var claimed = await db.Database.SqlQuery<ClaimRow>($@"
DECLARE @claimed TABLE (Id uniqueidentifier, DeliveryCount int);
UPDATE TOP (1) dbo.AnalysisAttempts WITH (UPDLOCK, READPAST)
SET State = 'Processing', DeliveryCount = DeliveryCount + 1, LeaseExpiresUtc = {leaseUntil}, StartedAtUtc = COALESCE(StartedAtUtc, {now})
OUTPUT inserted.Id, inserted.DeliveryCount INTO @claimed
WHERE ({onlyJobId} IS NULL OR JobId = {onlyJobId})
  AND ((State = 'Queued' AND (LeaseExpiresUtc IS NULL OR LeaseExpiresUtc <= {now}))
       OR (State = 'Processing' AND LeaseExpiresUtc < {now}));
SELECT Id, DeliveryCount FROM @claimed;").ToListAsync(ct);
        if (claimed.Count == 0)
            return (AnalysisOutcome.NothingToDo, null);

        var claim = claimed[0];
        var work = await (from a in db.AnalysisAttempts
                          join i in db.AiJobItems on a.JobItemId equals i.Id
                          join j in db.AiJobs on a.JobId equals j.Id
                          where a.Id == claim.Id
                          select new Work(a, i, j)).AsNoTracking().SingleAsync(ct);

        // A delivery beyond the budget only happens after repeated crashes/expired leases.
        if (claim.DeliveryCount > _opt.MaxDeliveries)
            return await FailAsync(work, claim, AnalysisAttemptState.Failed, "DELIVERY_RETRIES_EXHAUSTED",
                $"No result after {_opt.MaxDeliveries} deliveries.", ct);
        if (!adapter.IsAvailable)
            return await FailAsync(work, claim, AnalysisAttemptState.Blocked, "AI_ENGINE_UNAVAILABLE",
                "No AI inference engine is configured; nothing was analyzed or synthesized.", ct);

        var source = await LoadSourceAsync(work.Item, ct);
        if (source is null)
            return await FailAsync(work, claim, AnalysisAttemptState.Failed, "SOURCE_UNREADABLE", "The stored source could not be read.", ct);
        var (bytes, contentType) = source.Value;
        if (!SHA256.HashData(bytes).SequenceEqual(work.Item.SourceSha256))
        {
            // Evidence-integrity incident (S08 §08.12): never analyzed, never auto-retried.
            log.LogError("Source hash mismatch for AI job item {ItemId}", work.Item.Id);
            return await FailAsync(work, claim, AnalysisAttemptState.Failed, "SOURCE_INTEGRITY_MISMATCH",
                "The stored bytes no longer match the hash frozen at selection. Escalate to the Technical Maintainer.", ct);
        }
        var dimensions = AnalysisRules.ReadDimensions(bytes);
        if (dimensions is null)
            return await FailAsync(work, claim, AnalysisAttemptState.Failed, "IMAGE_DECODE_FAILED", "Image dimensions could not be read.", ct);
        var (width, height) = dimensions.Value;
        // Images stored before the 12 MiB / 16 MP alignment (or oversized video frames) are not sent: a clear permanent
        // failure instead of a service 413. The stored original is never changed.
        if (AnalysisRules.AiImageLimitError(bytes.LongLength, width, height) is { } tooLarge)
            return await FailAsync(work, claim, AnalysisAttemptState.Failed, "IMAGE_EXCEEDS_AI_LIMIT", tooLarge, ct);

        InferenceResult result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(_opt.TimeoutSeconds));
            result = await adapter.InferAsync(new InferenceRequest(work.Attempt.Id, bytes, contentType, width, height), timeout.Token);
        }
        catch (Exception ex) when (ex is TransientInferenceException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning("Transient inference failure for attempt {AttemptId} (delivery {Delivery}): {Type}", work.Attempt.Id, claim.DeliveryCount, ex.GetType().Name);
            if (claim.DeliveryCount >= _opt.MaxDeliveries)
                return await FailAsync(work, claim, AnalysisAttemptState.Failed, "DELIVERY_RETRIES_EXHAUSTED",
                    $"Engine unavailable after {claim.DeliveryCount} deliveries.", ct);
            var retryAt = clock.GetUtcNow().UtcDateTime.AddSeconds(_opt.RetryDelaySeconds);
            var requeued = await Fenced(claim).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, AnalysisAttemptState.Queued).SetProperty(a => a.LeaseExpiresUtc, retryAt), ct);
            return (requeued == 1 ? AnalysisOutcome.Requeued : AnalysisOutcome.LeaseLost, claim.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Inference failed for attempt {AttemptId}", work.Attempt.Id);
            // Only the adapter's permanent errors are written to be stored; any other message may hold paths or secrets.
            var detail = ex is PermanentInferenceException ? ex.Message : $"Engine error ({ex.GetType().Name}).";
            return await FailAsync(work, claim, AnalysisAttemptState.Failed, "INFERENCE_FAILED", detail, ct);
        }

        var invalid = AnalysisRules.Validate(result, width, height, _opt.MaxDetectionsPerImage);
        if (invalid is not null)
            return await FailAsync(work, claim, AnalysisAttemptState.Failed, "RESPONSE_VALIDATION_FAILED", invalid, ct);

        var now2 = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AnalysisService.LockJobAsync(db, work.Job.Id, ct);
        var owned = await Fenced(claim).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.State, AnalysisAttemptState.Completed)
            .SetProperty(a => a.FinishedAtUtc, now2)
            .SetProperty(a => a.LeaseExpiresUtc, (DateTime?)null)
            .SetProperty(a => a.Provenance, adapter.Provenance) // from the adapter actually used, never from its output
            .SetProperty(a => a.EngineName, adapter.EngineName)
            .SetProperty(a => a.ModelName, result.ModelName)
            .SetProperty(a => a.ModelVersion, result.ModelVersion)
            .SetProperty(a => a.CheckpointSha256, result.CheckpointSha256) // as reported by the engine, verified format
            .SetProperty(a => a.ClassMapSha256, result.ClassMapSha256)
            .SetProperty(a => a.ImageWidth, width)
            .SetProperty(a => a.ImageHeight, height)
            .SetProperty(a => a.DetectionCount, result.Detections.Count), ct);
        if (owned != 1)
            return (AnalysisOutcome.LeaseLost, claim.Id); // another worker owns this attempt now; persist nothing

        db.Detections.AddRange(result.Detections.Select(d => new Detection
        {
            AttemptId = claim.Id, LocalIndex = d.LocalIndex, ClassId = d.ClassId, ClassName = d.ClassName, Confidence = d.Confidence,
            XMin = d.XMin, YMin = d.YMin, XMax = d.XMax, YMax = d.YMax, Provenance = adapter.Provenance, CreatedAtUtc = now2,
        }));
        Audit(work, "AI_ATTEMPT_COMPLETED",
            $"{claim.Id} attempt={work.Attempt.AttemptNumber} provenance={AnalysisService.Wire(adapter.Provenance)} detections={result.Detections.Count}", now2);
        await db.SaveChangesAsync(ct);
        await AnalysisService.RecomputeJobStateAsync(db, work.Job.Id, now2, ct);
        await tx.CommitAsync(ct);
        await RecalculateIfJobDoneAsync(work, ct);
        return (AnalysisOutcome.Completed, claim.Id);
    }

    private IQueryable<AnalysisAttempt> Fenced(ClaimRow claim) =>
        db.AnalysisAttempts.Where(a => a.Id == claim.Id && a.State == AnalysisAttemptState.Processing && a.DeliveryCount == claim.DeliveryCount);

    private async Task<(AnalysisOutcome, Guid?)> FailAsync(Work work, ClaimRow claim, AnalysisAttemptState state, string code, string detail, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await AnalysisService.LockJobAsync(db, work.Job.Id, ct);
        var owned = await Fenced(claim).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.State, state)
            .SetProperty(a => a.FinishedAtUtc, now)
            .SetProperty(a => a.LeaseExpiresUtc, (DateTime?)null)
            .SetProperty(a => a.EngineName, adapter.EngineName)
            .SetProperty(a => a.FailureCode, code)
            .SetProperty(a => a.FailureDetail, detail.Length > 400 ? detail[..400] : detail), ct);
        if (owned != 1)
            return (AnalysisOutcome.LeaseLost, claim.Id);
        Audit(work, code == "SOURCE_INTEGRITY_MISMATCH" ? "AI_SOURCE_INTEGRITY_INCIDENT" : $"AI_ATTEMPT_{state.ToString().ToUpperInvariant()}",
            $"{claim.Id} attempt={work.Attempt.AttemptNumber} code={code}", now);
        await db.SaveChangesAsync(ct);
        await AnalysisService.RecomputeJobStateAsync(db, work.Job.Id, now, ct);
        await tx.CommitAsync(ct);
        await RecalculateIfJobDoneAsync(work, ct);
        return (state == AnalysisAttemptState.Blocked ? AnalysisOutcome.Blocked : AnalysisOutcome.Failed, claim.Id);
    }

    /// <summary>The flight state can only move when a whole run ends, so a 600-frame run recalculates once, not 600 times.</summary>
    private async Task RecalculateIfJobDoneAsync(Work work, CancellationToken ct)
    {
        var state = await db.AiJobs.Where(j => j.Id == work.Job.Id).Select(j => j.State).SingleAsync(ct);
        if (state is AnalysisJobState.Queued or AnalysisJobState.Processing)
            return;
        var flightCode = await db.Flights.Where(f => f.Id == work.Job.FlightId).Select(f => f.Code).SingleAsync(ct);
        // N1 (DEC-B2): per-state counts over the latest attempt of each item, so a retried item counts once.
        var counts = await AnalysisService.LatestAttempts(db, work.Job.Id).GroupBy(a => a.State)
            .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var tally = string.Join(" · ", new[] { AnalysisAttemptState.Completed, AnalysisAttemptState.Failed, AnalysisAttemptState.Blocked }
            .Where(s => s == AnalysisAttemptState.Completed || counts.GetValueOrDefault(s) > 0)
            .Select(s => $"{counts.GetValueOrDefault(s)} {s.ToString().ToLowerInvariant()}"));
        // Something completed → human review is next (the review page's R3 landing = first required item). Nothing completed → retry on AI Analysis.
        var (text, link) = state == AnalysisJobState.Failed
            ? ($"AI analysis failed for flight {flightCode}: {tally}. Open AI Analysis to retry.", $"/flights/{flightCode}/analysis")
            : ($"AI analysis finished for flight {flightCode}: {tally}. Potential findings are ready for human review.", $"/flights/{flightCode}/review");
        Notifier.Add(db, [work.Job.RequestedByUserId], "AI", text, link, work.Job.MissionId, clock.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        await progress.RecalculateAsync(work.Job.FlightId, work.Attempt.RequestedByUserId, ct);
    }

    // Processing is a system action on behalf of the requester (same convention as frame extraction).
    private void Audit(Work work, string action, string detail, DateTime now) => db.OperationalAuditEvents.Add(new OperationalAuditEvent
    {
        OrganizationUnitId = work.Job.OrganizationUnitId, MissionId = work.Job.MissionId, FlightId = work.Job.FlightId,
        Action = action, ActorUserId = work.Attempt.RequestedByUserId, OccurredAtUtc = now, Detail = detail,
    });

    private async Task<(byte[] Bytes, string ContentType)?> LoadSourceAsync(AiJobItem item, CancellationToken ct)
    {
        var source = item.MediaAssetId is { } mediaId
            ? await db.MediaAssets.Where(a => a.Id == mediaId).Select(a => new { a.StorageKey, a.ContentType }).SingleOrDefaultAsync(ct)
            : await db.VideoFrames.Where(f => f.Id == item.VideoFrameId).Select(f => new { f.StorageKey, ContentType = "image/png" }).SingleOrDefaultAsync(ct);
        if (source is null)
            return null;
        try
        {
            // shortcut: whole image in memory (images ≤ 25 MB, one worker per D31); stream if concurrency grows.
            await using var stream = storage.OpenRead(source.StorageKey);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            return (buffer.ToArray(), source.ContentType);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Unreadable, access-denied or invalid-key sources fail the item at once instead of waiting for lease expiry.
            log.LogError(ex, "Stored source for AI job item {ItemId} could not be read", item.Id);
            return null;
        }
    }

    private sealed record Work(AnalysisAttempt Attempt, AiJobItem Item, AiJob Job);

    private sealed class ClaimRow
    {
        public Guid Id { get; set; }
        public int DeliveryCount { get; set; }
    }
}
