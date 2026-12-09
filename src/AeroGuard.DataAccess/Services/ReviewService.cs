using AeroGuard.Business.Common;
using AeroGuard.Business.Review;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// S09 human review of AI detections (V1 scope chosen by Thikal 2026-11-19: detection verdicts + disputes).
/// Same scope as missions: invisible → 404, SUPER_ADMIN/unit-less → 403. Reviews are written only while the
/// mission is Active (D60). AI output is never edited; human evidence is appended beside it.
/// </summary>
public class ReviewService(AeroGuardDbContext db, TimeProvider clock, FlightProgress progress, Microsoft.Extensions.Options.IOptions<AeroGuard.Business.Analysis.AiInferenceOptions> ai) : IReviewService
{
    public async Task<ServiceResult<IReadOnlyList<DetectionReviewsDto>>> ListForJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<IReadOnlyList<DetectionReviewsDto>>.Fail(ServiceError.Forbidden);
        var visible = await (from j in db.AiJobs join f in OperationalScope.VisibleFlights(db, actor) on j.FlightId equals f.Id
                             where j.Id == jobId select j.Id).AnyAsync(ct);
        if (!visible)
            return ServiceResult<IReadOnlyList<DetectionReviewsDto>>.Fail(ServiceError.NotFound);
        var detectionIds = await (from d in db.Detections join a in db.AnalysisAttempts on d.AttemptId equals a.Id
                                  where a.JobId == jobId select d.Id).ToListAsync(ct);
        return ServiceResult<IReadOnlyList<DetectionReviewsDto>>.Ok(await SummariesAsync(actor.Id, detectionIds, ct));
    }

    public async Task<ServiceResult<DetectionReviewsDto>> SubmitAsync(Guid actorId, long detectionId, SubmitDetectionReviewRequest request, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<DetectionReviewsDto>.Fail(ServiceError.Forbidden);
        var target = await FindDetectionAsync(actor, detectionId, ct);
        if (target is null)
            return ServiceResult<DetectionReviewsDto>.Fail(ServiceError.NotFound);
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, target.Mission.Id, ct)))
            return ServiceResult<DetectionReviewsDto>.Fail(ServiceError.Forbidden); // Viewer (S06 §06.5)
        var verdict = ReviewRules.Parse(request.Verdict);
        var error = ReviewRules.Validate(verdict, request.Comment, request.ExpectedVersion);
        if (error is not null)
            return ServiceResult<DetectionReviewsDto>.Fail(ServiceError.Validation, error);
        var aiClassId = await db.Detections.Where(d => d.Id == detectionId).Select(d => d.ClassId).SingleAsync(ct);
        error = ReviewRules.ValidateCorrectedClass(verdict!.Value, request.CorrectedClassId, aiClassId);
        if (error is not null)
            return ServiceResult<DetectionReviewsDto>.Fail(ServiceError.Validation, error);
        var corrected = request.CorrectedClassId is { } cid ? (Id: (int?)cid, Name: ReviewRules.ApprovedClasses[cid]) : (Id: null, Name: null);
        if (target.Mission.State != MissionState.Active)
            return ServiceResult<DetectionReviewsDto>.Fail(ServiceError.InvalidState, "Reviews can be recorded only while the mission is Active.");

        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serializes reviewers of one detection, so the conflict check sees every committed verdict.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM dbo.Detections WITH (UPDLOCK, HOLDLOCK) WHERE Id = {detectionId}", ct);

        var current = await db.DetectionReviews.Where(r => r.DetectionId == detectionId && r.ReviewerUserId == actor.Id)
            .MaxAsync(r => (int?)r.VersionNo, ct) ?? 0;
        if (current != request.ExpectedVersion)
            return ServiceResult<DetectionReviewsDto>.Stale(current.ToString());

        db.DetectionReviews.Add(new DetectionReview
        {
            DetectionId = detectionId, ReviewerUserId = actor.Id, VersionNo = current + 1, Verdict = verdict!.Value,
            Comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim(), CreatedAtUtc = now,
            CorrectedClassId = corrected.Id, CorrectedClassName = corrected.Name,
        });
        Audit(target.Mission, target.FlightId, "DETECTION_REVIEWED", actor.Id,
            $"{detectionId} v{current + 1} {ReviewRules.Wire(verdict.Value)}" + (corrected.Id is null ? "" : $" -> {corrected.Id} {corrected.Name}"), now);

        // Latest verdict of every OTHER reviewer plus the caller's new one; one save keeps it all atomic.
        var others = (await LatestVerdictsAsync([detectionId], ct)).Where(l => l.ReviewerUserId != actor.Id).Select(l => (l.Verdict, l.CorrectedClassId));
        if (ReviewRules.Conflicts(others.Append((verdict.Value, corrected.Id))))
        {
            var dispute = await db.ReviewDisputes.SingleOrDefaultAsync(d => d.DetectionId == detectionId, ct);
            if (dispute is null)
            {
                dispute = new ReviewDispute
                {
                    Id = Guid.NewGuid(), DetectionId = detectionId, OrganizationUnitId = target.Mission.OrganizationUnitId,
                    MissionId = target.Mission.Id, FlightId = target.FlightId, State = ReviewDisputeState.Open, OpenedAtUtc = now, UpdatedAtUtc = now,
                };
                db.ReviewDisputes.Add(dispute);
                AddEvent(dispute.Id, ReviewDisputeAction.Opened, null, null, actor.Id, now);
                Audit(target.Mission, target.FlightId, "REVIEW_DISPUTE_OPENED", actor.Id, $"{dispute.Id} detection={detectionId}", now);
                await NotifySphisAsync(target, actor.Id, "Reviewers disagree on an AI finding", now, ct);
            }
            else if (dispute.State == ReviewDisputeState.Resolved)
            {
                // A new conflicting verdict after a resolution reopens the case for an SPHI (S09 §09.7: CLARIFY).
                dispute.State = ReviewDisputeState.Open;
                dispute.EffectiveVerdict = null;
                dispute.EffectiveCorrectedClassId = null;
                dispute.EffectiveCorrectedClassName = null;
                dispute.UpdatedAtUtc = now;
                AddEvent(dispute.Id, ReviewDisputeAction.Reopened, null, null, actor.Id, now);
                Audit(target.Mission, target.FlightId, "REVIEW_DISPUTE_REOPENED", actor.Id, $"{dispute.Id} detection={detectionId}", now);
                await NotifySphisAsync(target, actor.Id, "A resolved review dispute was reopened", now, ct);
            }
            // An agreement does not close an open dispute; only an SPHI resolution does (S09 §09.7).
        }
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return ServiceResult<DetectionReviewsDto>.Stale((current + 1).ToString());
        }
        await progress.RecalculateAsync(target.FlightId, actor.Id, ct);
        return ServiceResult<DetectionReviewsDto>.Ok((await SummariesAsync(actor.Id, [detectionId], ct)).Single());
    }

    public async Task<ServiceResult<IReadOnlyList<DisputeDto>>> ListDisputesAsync(Guid actorId, string? state, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<IReadOnlyList<DisputeDto>>.Fail(ServiceError.Forbidden);
        ReviewDisputeState? filter = null;
        if (!string.IsNullOrWhiteSpace(state))
        {
            if (!Enum.TryParse<ReviewDisputeState>(state, true, out var parsed) || !Enum.IsDefined(parsed) || !state.All(char.IsAsciiLetter))
                return ServiceResult<IReadOnlyList<DisputeDto>>.Fail(ServiceError.Validation, "state must be Open or Resolved.");
            filter = parsed;
        }
        var ids = await (from d in db.ReviewDisputes join f in OperationalScope.VisibleFlights(db, actor) on d.FlightId equals f.Id
                         where filter == null || d.State == filter
                         orderby d.UpdatedAtUtc descending
                         select d.Id).Take(200).ToListAsync(ct); // shortcut: first 200, newest first; add paging when queues grow
        return ServiceResult<IReadOnlyList<DisputeDto>>.Ok(await DisputesAsync(actor.Id, ids, ct));
    }

    public async Task<ServiceResult<DisputeDto>> GetDisputeAsync(Guid actorId, Guid disputeId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<DisputeDto>.Fail(ServiceError.Forbidden);
        if (!await VisibleDispute(actor, disputeId).AnyAsync(ct))
            return ServiceResult<DisputeDto>.Fail(ServiceError.NotFound);
        return ServiceResult<DisputeDto>.Ok((await DisputesAsync(actor.Id, [disputeId], ct)).Single());
    }

    public async Task<ServiceResult<DisputeDto>> ResolveAsync(Guid actorId, Guid disputeId, ResolveDisputeRequest request, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<DisputeDto>.Fail(ServiceError.Forbidden);
        var dispute = await VisibleDispute(actor, disputeId).SingleOrDefaultAsync(ct);
        if (dispute is null)
            return ServiceResult<DisputeDto>.Fail(ServiceError.NotFound);
        if (!actor.IsSphi)
            return ServiceResult<DisputeDto>.Fail(ServiceError.Forbidden, "Only an SPHI can resolve a review dispute.");

        var verdict = ReviewRules.Parse(request.EffectiveVerdict);
        if (verdict is null or DetectionVerdict.Unsure)
            return ServiceResult<DisputeDto>.Fail(ServiceError.Validation, "effectiveVerdict must be CORRECT, FALSE_POSITIVE or WRONG_CLASS.");
        var reason = request.Reason?.Trim();
        if (reason is null || reason.Length is < 3 or > ReviewRules.MaxComment)
            return ServiceResult<DisputeDto>.Fail(ServiceError.Validation, $"reason must be 3 to {ReviewRules.MaxComment} characters.");
        if (!TryParseVersion(request.ExpectedVersion, out var expected))
            return ServiceResult<DisputeDto>.Fail(ServiceError.Validation, "expectedVersion is required.");
        var aiClassId = await db.Detections.Where(d => d.Id == dispute.DetectionId).Select(d => d.ClassId).SingleAsync(ct);
        var classError = ReviewRules.ValidateCorrectedClass(verdict.Value, request.EffectiveCorrectedClassId, aiClassId, "effectiveCorrectedClassId");
        if (classError is not null)
            return ServiceResult<DisputeDto>.Fail(ServiceError.Validation, classError);
        var effectiveClass = request.EffectiveCorrectedClassId is { } ec ? ReviewRules.ApprovedClasses[ec] : null;
        var missionState = await db.Missions.Where(m => m.Id == dispute.MissionId).Select(m => m.State).SingleAsync(ct);
        if (missionState != MissionState.Active)
            return ServiceResult<DisputeDto>.Fail(ServiceError.InvalidState, "Disputes can be resolved only while the mission is Active.");
        if (dispute.State != ReviewDisputeState.Open)
            return ServiceResult<DisputeDto>.Fail(ServiceError.InvalidState, "This dispute is not open.");
        // COI default (S09 §09.8 CLARIFY): an SPHI who reviewed this detection cannot settle its own disagreement.
        if (await db.DetectionReviews.AnyAsync(r => r.DetectionId == dispute.DetectionId && r.ReviewerUserId == actor.Id, ct))
            return ServiceResult<DisputeDto>.Fail(ServiceError.Forbidden,
                "You reviewed this detection, so another SPHI must resolve this dispute (conflict of interest).");
        if (!expected.SequenceEqual(dispute.RowVersion))
            return ServiceResult<DisputeDto>.Stale(Convert.ToBase64String(dispute.RowVersion));

        var now = clock.GetUtcNow().UtcDateTime;
        db.Entry(dispute).Property(d => d.RowVersion).OriginalValue = expected;
        dispute.State = ReviewDisputeState.Resolved;
        dispute.EffectiveVerdict = verdict;
        dispute.EffectiveCorrectedClassId = request.EffectiveCorrectedClassId;
        dispute.EffectiveCorrectedClassName = effectiveClass;
        dispute.UpdatedAtUtc = now;
        AddEvent(dispute.Id, ReviewDisputeAction.Resolved, verdict, reason, actor.Id, now, request.EffectiveCorrectedClassId, effectiveClass);
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = dispute.OrganizationUnitId, MissionId = dispute.MissionId, FlightId = dispute.FlightId,
            Action = "REVIEW_DISPUTE_RESOLVED", ActorUserId = actor.Id, OccurredAtUtc = now,
            Detail = $"{dispute.Id} effective={ReviewRules.Wire(verdict.Value)}" + (effectiveClass is null ? "" : $" -> {effectiveClass}"),
        });
        // The reviewers of the detection and the mission owner learn the outcome (D49 in-app).
        var info = await (from f in db.Flights join m in db.Missions on f.MissionId equals m.Id
                          where f.Id == dispute.FlightId select new { f.Code, m.CreatedByUserId }).SingleAsync(ct);
        var reviewers = await db.DetectionReviews.Where(r => r.DetectionId == dispute.DetectionId).Select(r => r.ReviewerUserId).Distinct().ToListAsync(ct);
        Notifier.Add(db, reviewers.Append(info.CreatedByUserId).Where(u => u != actor.Id), "REVIEW",
            $"An SPHI resolved the review dispute on flight {info.Code}: {ReviewRules.Wire(verdict.Value)}{(effectiveClass is null ? "" : $" ({effectiveClass})")}.", $"/flights/{info.Code}/review", dispute.MissionId, now);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            var currentVersion = await db.ReviewDisputes.AsNoTracking().Where(d => d.Id == disputeId).Select(d => d.RowVersion).SingleAsync(ct);
            return ServiceResult<DisputeDto>.Stale(Convert.ToBase64String(currentVersion));
        }
        await progress.RecalculateAsync(dispute.FlightId, actor.Id, ct);
        return ServiceResult<DisputeDto>.Ok((await DisputesAsync(actor.Id, [disputeId], ct)).Single());
    }

    // ---- C-04 4.1: decisions on analysed images/frames without an AI box ----

    public async Task<ServiceResult<IReadOnlyList<SourceReviewsDto>>> ListSourcesForJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<IReadOnlyList<SourceReviewsDto>>.Fail(ServiceError.Forbidden);
        var flightId = await (from j in db.AiJobs join f in OperationalScope.VisibleFlights(db, actor) on j.FlightId equals f.Id
                              where j.Id == jobId select (Guid?)f.Id).SingleOrDefaultAsync(ct);
        if (flightId is null)
            return ServiceResult<IReadOnlyList<SourceReviewsDto>>.Fail(ServiceError.NotFound);
        var jobAttempts = (await db.AnalysisAttempts.Where(a => a.JobId == jobId).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
        // Only sources whose CURRENT run is in this job: a superseded run is not a review target any more.
        var targets = (await FlightEvidence.LoadAsync(db, [flightId.Value], ct, ai.Value.ReviewConfidenceThreshold))[flightId.Value].Sources
            .Where(x => x.NoBox && x.AttemptId is { } id && jobAttempts.Contains(id)).ToList();
        return ServiceResult<IReadOnlyList<SourceReviewsDto>>.Ok(await SourceSummariesAsync(actor.Id, targets, ct));
    }

    public async Task<ServiceResult<SourceReviewsDto>> SubmitSourceAsync(Guid actorId, Guid attemptId, SubmitSourceReviewRequest request, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<SourceReviewsDto>.Fail(ServiceError.Forbidden);
        var targets = await SourceTargetsAsync(actor, [attemptId], ct);
        if (targets is null)
            return ServiceResult<SourceReviewsDto>.Fail(ServiceError.NotFound);
        var (mission, flightId, sources) = targets.Value;
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, mission.Id, ct)))
            return ServiceResult<SourceReviewsDto>.Fail(ServiceError.Forbidden); // Viewer (S06 §06.5)
        var verdict = SourceReviewRules.Parse(request.Verdict);
        var error = SourceReviewRules.Validate(verdict, request.Comment, request.ExpectedVersion);
        if (error is not null)
            return ServiceResult<SourceReviewsDto>.Fail(ServiceError.Validation, error);
        if (mission.State != MissionState.Active)
            return ServiceResult<SourceReviewsDto>.Fail(ServiceError.InvalidState, "Reviews can be recorded only while the mission is Active.");
        if (sources.Count != 1)
            return ServiceResult<SourceReviewsDto>.Fail(ServiceError.InvalidState, NotATarget);

        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM dbo.AnalysisAttempts WITH (UPDLOCK, HOLDLOCK) WHERE Id = {attemptId}", ct);
        var current = await db.SourceReviews.Where(r => r.AttemptId == attemptId && r.ReviewerUserId == actor.Id)
            .MaxAsync(r => (int?)r.VersionNo, ct) ?? 0;
        if (current != request.ExpectedVersion)
            return ServiceResult<SourceReviewsDto>.Stale(current.ToString());
        db.SourceReviews.Add(new SourceReview
        {
            AttemptId = attemptId, ReviewerUserId = actor.Id, VersionNo = current + 1, Verdict = verdict!.Value,
            Comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim(), CreatedAtUtc = now,
        });
        Audit(mission, flightId, "SOURCE_REVIEWED", actor.Id, $"{attemptId} v{current + 1} {SourceReviewRules.Wire(verdict.Value)}", now);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return ServiceResult<SourceReviewsDto>.Stale((current + 1).ToString());
        }
        await progress.RecalculateAsync(flightId, actor.Id, ct);
        var fresh = (await SourceTargetsAsync(actor, [attemptId], ct))!.Value.Sources;
        return ServiceResult<SourceReviewsDto>.Ok((await SourceSummariesAsync(actor.Id, fresh, ct)).Single());
    }

    public async Task<ServiceResult<BatchSourceReviewDto>> SubmitSourceBatchAsync(Guid actorId, BatchSourceReviewRequest request, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<BatchSourceReviewDto>.Fail(ServiceError.Forbidden);
        var error = SourceReviewRules.ValidateBatch(request);
        if (error is not null)
            return ServiceResult<BatchSourceReviewDto>.Fail(ServiceError.Validation, error);
        var ids = request.AttemptIds!.ToList();
        var targets = await SourceTargetsAsync(actor, ids, ct);
        if (targets is null)
            return ServiceResult<BatchSourceReviewDto>.Fail(ServiceError.NotFound);
        var (mission, flightId, sources) = targets.Value;
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, mission.Id, ct)))
            return ServiceResult<BatchSourceReviewDto>.Fail(ServiceError.Forbidden);
        if (mission.State != MissionState.Active)
            return ServiceResult<BatchSourceReviewDto>.Fail(ServiceError.InvalidState, "Reviews can be recorded only while the mission is Active.");
        if (sources.Count != ids.Count)
            return ServiceResult<BatchSourceReviewDto>.Fail(ServiceError.InvalidState, $"{ids.Count - sources.Count} of the listed items are not reviewable. {NotATarget} Nothing was recorded.");

        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var id in ids)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM dbo.AnalysisAttempts WITH (UPDLOCK, HOLDLOCK) WHERE Id = {id}", ct);
        var already = await db.SourceReviews.Where(r => ids.Contains(r.AttemptId) && r.ReviewerUserId == actor.Id).Select(r => r.AttemptId).Distinct().CountAsync(ct);
        if (already > 0)
            return ServiceResult<BatchSourceReviewDto>.Fail(ServiceError.InvalidState,
                $"You already decided {already} of these images/frames; change those one by one. Nothing was recorded.");
        var batchId = Guid.NewGuid();
        foreach (var id in ids)
            db.SourceReviews.Add(new SourceReview
            {
                AttemptId = id, ReviewerUserId = actor.Id, VersionNo = 1, Verdict = SourceVerdict.Correct, BatchId = batchId, CreatedAtUtc = now,
            });
        Audit(mission, flightId, "SOURCE_REVIEW_BATCH", actor.Id, $"{batchId} n={ids.Count} CORRECT", now);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return ServiceResult<BatchSourceReviewDto>.Stale("1");
        }
        await progress.RecalculateAsync(flightId, actor.Id, ct);
        var fresh = (await SourceTargetsAsync(actor, ids, ct))!.Value.Sources;
        return ServiceResult<BatchSourceReviewDto>.Ok(new BatchSourceReviewDto(batchId, ids.Count, await SourceSummariesAsync(actor.Id, fresh, ct)));
    }

    private const string NotATarget =
        "Only the current AI run of an analysed image/frame without an AI box takes this decision (not a superseded, failed or running run, nor one with AI boxes).";

    /// <summary>
    /// The attempts' mission and flight (all must be visible and in ONE flight, else null = 404), and the subset that is
    /// the CURRENT completed run of its image/frame with no AI box (the same rule as readiness).
    /// </summary>
    private async Task<(Mission Mission, Guid FlightId, List<EvidenceSource> Sources)?> SourceTargetsAsync(OperationalActor actor, List<Guid> attemptIds, CancellationToken ct)
    {
        var rows = await (from a in db.AnalysisAttempts
                          join j in db.AiJobs on a.JobId equals j.Id
                          join f in OperationalScope.VisibleFlights(db, actor) on j.FlightId equals f.Id
                          join m in db.Missions on f.MissionId equals m.Id
                          where attemptIds.Contains(a.Id)
                          select new { a.Id, Mission = m, FlightId = f.Id }).AsNoTracking().ToListAsync(ct);
        if (rows.Count != attemptIds.Count || rows.Select(r => r.FlightId).Distinct().Count() != 1)
            return null;
        var flightId = rows[0].FlightId;
        // shortcut: loads the whole flight's current evidence per call; fine for V1 flight sizes, add a narrower query if it gets slow.
        var sources = (await FlightEvidence.LoadAsync(db, [flightId], ct, ai.Value.ReviewConfidenceThreshold))[flightId].Sources
            .Where(x => x.NoBox && x.AttemptId is { } id && attemptIds.Contains(id)).ToList();
        return (rows[0].Mission, flightId, sources);
    }

    private async Task<List<SourceReviewsDto>> SourceSummariesAsync(Guid actorId, List<EvidenceSource> sources, CancellationToken ct)
    {
        var ids = sources.Select(x => x.AttemptId!.Value).ToList();
        var reviews = await db.SourceReviews.AsNoTracking().Where(r => ids.Contains(r.AttemptId)).ToListAsync(ct);
        var uids = await UidsAsync(reviews.Select(r => r.ReviewerUserId), ct);
        return sources.Select(x =>
        {
            var mine = reviews.Where(r => r.AttemptId == x.AttemptId).OrderBy(r => r.CreatedAtUtc).ThenBy(r => r.Id).ToList();
            bool isCurrent(SourceReview r) => !mine.Any(n => n.ReviewerUserId == r.ReviewerUserId && n.VersionNo > r.VersionNo);
            var versions = mine.Select(r => new ReviewVersionDto(uids.GetValueOrDefault(r.ReviewerUserId, "unknown"), r.VersionNo,
                SourceReviewRules.Wire(r.Verdict), r.Comment, r.CreatedAtUtc, isCurrent(r), r.ReviewerUserId == actorId)).ToList();
            var effective = ReviewCoverage.SourceEffective(mine.Where(isCurrent).Select(r => r.Verdict).ToList());
            return new SourceReviewsDto(x.AttemptId!.Value, x.MediaId, x.FrameId, x.Name, x.TimestampMs,
                x.Provenance is { } p ? AnalysisService.Wire(p) : null,
                mine.Where(r => r.ReviewerUserId == actorId).Select(r => r.VersionNo).DefaultIfEmpty(0).Max(),
                versions, effective is { } v ? SourceReviewRules.Wire(v) : null);
        }).ToList();
    }

    // ---- helpers ----

    private sealed record DetectionTarget(Mission Mission, Guid FlightId);

    /// <summary>Every active SPHI of the mission's unit except the actor: they own the dispute queue (Work Center).</summary>
    private async Task NotifySphisAsync(DetectionTarget target, Guid actorId, string what, DateTime now, CancellationToken ct)
    {
        var flightCode = await db.Flights.Where(f => f.Id == target.FlightId).Select(f => f.Code).SingleAsync(ct);
        var sphis = await (from u in db.Users
                           join ur in db.UserRoles on u.Id equals ur.UserId
                           join r in db.Roles on ur.RoleId equals r.Id
                           where r.Name == RoleKeys.Sphi && u.AccountStatus == AccountStatus.Active
                                 && u.OrganizationUnitId == target.Mission.OrganizationUnitId && u.Id != actorId
                           select u.Id).ToListAsync(ct);
        Notifier.Add(db, sphis, "REVIEW", $"{what} on flight {flightCode} (mission {target.Mission.Code}). Resolve it in the Work Center.",
            "/sphi/work-center", target.Mission.Id, now);
    }
    private sealed record LatestVerdict(long DetectionId, Guid ReviewerUserId, DetectionVerdict Verdict, int? CorrectedClassId);

    private async Task<DetectionTarget?> FindDetectionAsync(OperationalActor actor, long detectionId, CancellationToken ct) =>
        await (from d in db.Detections
               join a in db.AnalysisAttempts on d.AttemptId equals a.Id
               join j in db.AiJobs on a.JobId equals j.Id
               join f in OperationalScope.VisibleFlights(db, actor) on j.FlightId equals f.Id
               join m in db.Missions on f.MissionId equals m.Id
               where d.Id == detectionId
               select new DetectionTarget(m, f.Id)).AsNoTracking().SingleOrDefaultAsync(ct);

    private IQueryable<ReviewDispute> VisibleDispute(OperationalActor actor, Guid disputeId) =>
        from d in db.ReviewDisputes join f in OperationalScope.VisibleFlights(db, actor) on d.FlightId equals f.Id
        where d.Id == disputeId select d;

    private async Task<List<LatestVerdict>> LatestVerdictsAsync(IReadOnlyCollection<long> detectionIds, CancellationToken ct) =>
        await db.DetectionReviews
            .Where(r => detectionIds.Contains(r.DetectionId)
                        && !db.DetectionReviews.Any(n => n.DetectionId == r.DetectionId && n.ReviewerUserId == r.ReviewerUserId && n.VersionNo > r.VersionNo))
            .Select(r => new LatestVerdict(r.DetectionId, r.ReviewerUserId, r.Verdict, r.CorrectedClassId)).ToListAsync(ct);

    private async Task<Dictionary<Guid, string>> UidsAsync(IEnumerable<Guid> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToList();
        return await db.Users.Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.PublicUid, ct);
    }

    private static List<ReviewVersionDto> Versions(IEnumerable<DetectionReview> reviews, Guid actorId, IReadOnlyDictionary<Guid, string> uids)
    {
        var list = reviews.ToList();
        return list.OrderBy(r => r.CreatedAtUtc).ThenBy(r => r.Id).Select(r => new ReviewVersionDto(
            uids.GetValueOrDefault(r.ReviewerUserId, "unknown"), r.VersionNo, ReviewRules.Wire(r.Verdict), r.Comment, r.CreatedAtUtc,
            !list.Any(n => n.ReviewerUserId == r.ReviewerUserId && n.VersionNo > r.VersionNo), r.ReviewerUserId == actorId,
            r.CorrectedClassId, r.CorrectedClassName)).ToList();
    }

    private static DisputeSummaryDto Summary(ReviewDispute d) => new(d.Id, d.State.ToString(),
        d.EffectiveVerdict is { } v ? ReviewRules.Wire(v) : null, d.OpenedAtUtc, d.UpdatedAtUtc, Convert.ToBase64String(d.RowVersion),
        d.EffectiveCorrectedClassName);

    private async Task<List<DetectionReviewsDto>> SummariesAsync(Guid actorId, List<long> detectionIds, CancellationToken ct)
    {
        var reviews = await db.DetectionReviews.AsNoTracking().Where(r => detectionIds.Contains(r.DetectionId)).ToListAsync(ct);
        var disputes = await db.ReviewDisputes.AsNoTracking().Where(d => detectionIds.Contains(d.DetectionId)).ToDictionaryAsync(d => d.DetectionId, ct);
        var uids = await UidsAsync(reviews.Select(r => r.ReviewerUserId), ct);
        return detectionIds.Select(id =>
        {
            var mine = reviews.Where(r => r.DetectionId == id).ToList();
            return new DetectionReviewsDto(id,
                mine.Where(r => r.ReviewerUserId == actorId).Select(r => r.VersionNo).DefaultIfEmpty(0).Max(),
                Versions(mine, actorId, uids), disputes.TryGetValue(id, out var d) ? Summary(d) : null);
        }).ToList();
    }

    private async Task<List<DisputeDto>> DisputesAsync(Guid actorId, List<Guid> disputeIds, CancellationToken ct)
    {
        var rows = await (from d in db.ReviewDisputes
                          join det in db.Detections on d.DetectionId equals det.Id
                          join a in db.AnalysisAttempts on det.AttemptId equals a.Id
                          join i in db.AiJobItems on a.JobItemId equals i.Id
                          join f in db.Flights on d.FlightId equals f.Id
                          join m in db.Missions on d.MissionId equals m.Id
                          where disputeIds.Contains(d.Id)
                          select new
                          {
                              Dispute = d, Det = det, a.JobId, a.ImageWidth, a.ImageHeight, i.MediaAssetId, i.VideoFrameId,
                              FlightCode = f.Code, MissionCode = m.Code,
                              Ts = db.VideoFrames.Where(v => v.Id == i.VideoFrameId).Select(v => (long?)v.TimestampMs).FirstOrDefault(),
                              VideoId = db.VideoFrames.Where(v => v.Id == i.VideoFrameId).Select(v => (Guid?)v.MediaAssetId).FirstOrDefault(),
                          }).AsNoTracking().ToListAsync(ct);
        var detIds = rows.Select(r => r.Det.Id).ToList();
        var reviews = await db.DetectionReviews.AsNoTracking().Where(r => detIds.Contains(r.DetectionId)).ToListAsync(ct);
        var events = await db.ReviewDisputeEvents.AsNoTracking().Where(e => disputeIds.Contains(e.DisputeId)).OrderBy(e => e.Id).ToListAsync(ct);
        var uids = await UidsAsync(reviews.Select(r => r.ReviewerUserId).Concat(events.Select(e => e.ActorUserId)), ct);

        var byId = rows.ToDictionary(r => r.Dispute.Id);
        return disputeIds.Where(byId.ContainsKey).Select(id =>
        {
            var r = byId[id];
            var detReviews = reviews.Where(x => x.DetectionId == r.Det.Id).ToList();
            return new DisputeDto(
                r.Dispute.Id, r.Dispute.State.ToString(), r.Dispute.EffectiveVerdict is { } v ? ReviewRules.Wire(v) : null,
                Convert.ToBase64String(r.Dispute.RowVersion), r.Dispute.OpenedAtUtc, r.Dispute.UpdatedAtUtc,
                r.Det.Id, r.JobId, r.MissionCode, r.FlightCode, r.Det.ClassName, r.Det.Confidence, AnalysisService.Wire(r.Det.Provenance),
                r.MediaAssetId, r.VideoFrameId, r.VideoId, r.Ts, r.Det.XMin, r.Det.YMin, r.Det.XMax, r.Det.YMax, r.ImageWidth ?? 0, r.ImageHeight ?? 0,
                Versions(detReviews, actorId, uids).Where(x => x.IsCurrent).ToList(),
                events.Where(e => e.DisputeId == id).Select(e => new DisputeEventDto(e.Action.ToString(),
                    e.EffectiveVerdict is { } ev ? ReviewRules.Wire(ev) : null, e.Reason, uids.GetValueOrDefault(e.ActorUserId, "unknown"), e.OccurredAtUtc,
                    e.EffectiveCorrectedClassName)).ToList(),
                detReviews.Any(x => x.ReviewerUserId == actorId), r.Det.ClassId, r.Dispute.EffectiveCorrectedClassName);
        }).ToList();
    }

    private void AddEvent(Guid disputeId, ReviewDisputeAction action, DetectionVerdict? verdict, string? reason, Guid actorId, DateTime now,
        int? correctedClassId = null, string? correctedClassName = null) =>
        db.ReviewDisputeEvents.Add(new ReviewDisputeEvent
        {
            DisputeId = disputeId, Action = action, EffectiveVerdict = verdict, Reason = reason, ActorUserId = actorId, OccurredAtUtc = now,
            EffectiveCorrectedClassId = correctedClassId, EffectiveCorrectedClassName = correctedClassName,
        });

    private void Audit(Mission mission, Guid flightId, string action, Guid actorId, string detail, DateTime now) =>
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, FlightId = flightId,
            Action = action, ActorUserId = actorId, OccurredAtUtc = now, Detail = detail,
        });

    private static bool TryParseVersion(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try { bytes = Convert.FromBase64String(value); return bytes.Length == 8; }
        catch (FormatException) { return false; }
    }
}
