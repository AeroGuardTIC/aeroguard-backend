using AeroGuard.Business.Review;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

internal sealed record EvidenceReview(string ReviewerUid, int VersionNo, DetectionVerdict Verdict, string? Comment, DateTime AtUtc, string? CorrectedClassName = null);

internal sealed record EvidenceDetection(
    long Id, string ClassName, double Confidence, double XMin, double YMin, double XMax, double YMax, InferenceProvenance Provenance,
    IReadOnlyList<EvidenceReview> Reviews, ReviewDisputeState? Dispute, DetectionVerdict? ResolvedVerdict, string? ResolvedCorrectedClassName = null)
{
    public DetectionVerdict? Effective => ReviewCoverage.Effective(Reviews.Select(r => r.Verdict).ToList(), Dispute, ResolvedVerdict);
}

/// <summary>C-04 4.1: a reviewer's CURRENT decision on a no-box image/frame.</summary>
internal sealed record EvidenceSourceReview(string ReviewerUid, int VersionNo, SourceVerdict Verdict, string? Comment, DateTime AtUtc);

/// <summary>R4c (D12): the current version of one active (not withdrawn) missed-risk record on a boxed image/frame. Human-marked, not AI.</summary>
internal sealed record EvidenceMissedRisk(string ReviewerUid, string? RiskClass, string Comment, double? XMin, double? YMin, double? XMax, double? YMax, DateTime AtUtc);

/// <summary>One analysable unit: a still image, or one extracted frame of a video. State = the current run's latest attempt.</summary>
internal sealed record EvidenceSource(
    Guid MediaId, Guid? FrameId, MediaKind Kind, string Name, long? TimestampMs, string StorageKey,
    AnalysisAttemptState? State, InferenceProvenance? Provenance, string? ModelName, string? ModelVersion, int? Width, int? Height,
    IReadOnlyList<EvidenceDetection> Detections, Guid? AttemptId = null, IReadOnlyList<EvidenceSourceReview>? SourceReviews = null,
    int BelowThreshold = 0, // D34: raw boxes of the current run below the test/demo review threshold (kept, not findings)
    string? CheckpointSha256 = null, string? ClassMapSha256 = null,
    string? FileSha256 = null, // R5 provenance: SHA-256 (hex) of the stored image or extracted frame
    IReadOnlyList<EvidenceMissedRisk>? MissedRisks = null)
{
    /// <summary>C-04 4.1 target: the current run completed without any AI box.</summary>
    public bool NoBox => State == AnalysisAttemptState.Completed && Detections.Count == 0;
    public IReadOnlyList<EvidenceSourceReview> Decisions => SourceReviews ?? [];
    public SourceVerdict? SourceEffective => ReviewCoverage.SourceEffective(Decisions.Select(r => r.Verdict).ToList());
    /// <summary>R4c: active missed-risk records (disclosure only, never a FINAL blocker: D12.2 a).</summary>
    public IReadOnlyList<EvidenceMissedRisk> Missed => MissedRisks ?? [];
}

internal sealed record FlightEvidenceSet(Guid FlightId, int MediaCount, int VideosNotReady, int VideosExtractionFailed, IReadOnlyList<EvidenceSource> Sources)
{
    /// <summary>Every video has its frames and every image/frame has a successful current run (Failed never counts).</summary>
    public bool AllAnalysed => MediaCount > 0 && VideosNotReady == 0 && Sources.All(s => s.State == AnalysisAttemptState.Completed);
    public bool AllReviewed => AllAnalysed && Sources.All(s => s.Detections.All(d => d.Effective is not null) && (!s.NoBox || s.SourceEffective is not null));
}

/// <summary>
/// Current evidence of flights: per image/frame only the newest run that covered it (same rule as the dashboard, video
/// page and review queue), its latest attempt, its boxes and each reviewer's current verdict.
/// </summary>
internal static class FlightEvidence
{
    public static async Task<Dictionary<Guid, FlightEvidenceSet>> LoadAsync(AeroGuardDbContext db, IReadOnlyCollection<Guid> flightIds, CancellationToken ct,
        double? reviewThreshold = null)
    {
        var media = await db.MediaAssets.AsNoTracking().Where(a => flightIds.Contains(a.FlightId))
            .Select(a => new { a.Id, a.FlightId, a.Kind, a.OriginalFileName, a.StorageKey, a.ProcessingState, a.Sha256 }).ToListAsync(ct);
        var frames = await (from fr in db.VideoFrames
                            join a in db.MediaAssets on fr.MediaAssetId equals a.Id
                            where flightIds.Contains(a.FlightId) && a.ProcessingState == MediaProcessingState.Completed
                            select new { fr.Id, fr.MediaAssetId, fr.FrameIndex, fr.TimestampMs, fr.StorageKey, fr.Sha256 }).AsNoTracking().ToListAsync(ct);

        var jobs = db.AiJobs.Where(j => flightIds.Contains(j.FlightId));
        var items = await (from i in db.AiJobItems join j in jobs on i.JobId equals j.Id
                           select new { i.Id, i.MediaAssetId, i.VideoFrameId, j.CreatedAtUtc }).ToListAsync(ct);
        var newestItem = items.GroupBy(i => i.VideoFrameId ?? i.MediaAssetId!.Value)
            .ToDictionary(g => g.Key, g => g.MaxBy(i => i.CreatedAtUtc)!.Id);

        var latest = from a in db.AnalysisAttempts join j in jobs on a.JobId equals j.Id
                     where !db.AnalysisAttempts.Any(n => n.JobItemId == a.JobItemId && n.AttemptNumber > a.AttemptNumber)
                     select a;
        var attempts = (await latest.Select(a => new { a.Id, a.JobItemId, a.State, a.Provenance, a.ModelName, a.ModelVersion, a.ImageWidth, a.ImageHeight, a.CheckpointSha256, a.ClassMapSha256 })
            .ToListAsync(ct)).ToDictionary(a => a.JobItemId);

        var detections = await (from d in db.Detections join a in latest on d.AttemptId equals a.Id
                                select new { d.Id, d.AttemptId, d.LocalIndex, d.ClassName, d.Confidence, d.XMin, d.YMin, d.XMax, d.YMax, d.Provenance }).ToListAsync(ct);
        var reviews = await (from r in db.DetectionReviews
                             join d in db.Detections on r.DetectionId equals d.Id
                             join a in latest on d.AttemptId equals a.Id
                             join u in db.Users on r.ReviewerUserId equals u.Id
                             where !db.DetectionReviews.Any(n => n.DetectionId == r.DetectionId && n.ReviewerUserId == r.ReviewerUserId && n.VersionNo > r.VersionNo)
                             select new { r.DetectionId, u.PublicUid, r.VersionNo, r.Verdict, r.Comment, r.CreatedAtUtc, r.CorrectedClassName }).ToListAsync(ct);
        var sourceReviews = await (from r in db.SourceReviews
                                   join a in latest on r.AttemptId equals a.Id
                                   join u in db.Users on r.ReviewerUserId equals u.Id
                                   where !db.SourceReviews.Any(n => n.AttemptId == r.AttemptId && n.ReviewerUserId == r.ReviewerUserId && n.VersionNo > r.VersionNo)
                                   select new { r.AttemptId, u.PublicUid, r.VersionNo, r.Verdict, r.Comment, r.CreatedAtUtc }).ToListAsync(ct);
        var sourceReviewsBy = sourceReviews.ToLookup(r => r.AttemptId);
        // R4c: the head version of each record chain on a current run; a withdrawn head drops the record.
        var missedRisks = await (from r in db.MissedRiskRecords
                                 join a in latest on r.AttemptId equals a.Id
                                 join u in db.Users on r.ReviewerUserId equals u.Id
                                 where !r.IsWithdrawn && !db.MissedRiskRecords.Any(n => n.RecordKey == r.RecordKey && n.VersionNo > r.VersionNo)
                                 select new { r.AttemptId, u.PublicUid, r.RiskClass, r.Comment, r.BoxXMin, r.BoxYMin, r.BoxXMax, r.BoxYMax, r.CreatedAtUtc }).ToListAsync(ct);
        var missedBy = missedRisks.ToLookup(r => r.AttemptId);
        var disputes = await db.ReviewDisputes.Where(d => flightIds.Contains(d.FlightId))
            .Select(d => new { d.DetectionId, d.State, d.EffectiveVerdict, d.EffectiveCorrectedClassName }).ToDictionaryAsync(d => d.DetectionId, ct);

        var reviewsBy = reviews.ToLookup(r => r.DetectionId);
        var detectionsBy = detections.Where(d => reviewThreshold is not { } t || d.Confidence >= t).ToLookup(d => d.AttemptId);
        var belowBy = reviewThreshold is { } th ? detections.Where(d => d.Confidence < th).GroupBy(d => d.AttemptId).ToDictionary(g => g.Key, g => g.Count()) : [];

        EvidenceSource Source(Guid mediaId, Guid? frameId, MediaKind kind, string name, long? ts, string key, byte[] sha)
        {
            var att = newestItem.TryGetValue(frameId ?? mediaId, out var itemId) ? attempts.GetValueOrDefault(itemId) : null;
            var boxes = att is null ? [] : detectionsBy[att.Id].OrderBy(d => d.LocalIndex).Select(d =>
            {
                var dispute = disputes.GetValueOrDefault(d.Id);
                return new EvidenceDetection(d.Id, d.ClassName, d.Confidence, d.XMin, d.YMin, d.XMax, d.YMax, d.Provenance,
                    reviewsBy[d.Id].OrderBy(r => r.CreatedAtUtc).Select(r => new EvidenceReview(r.PublicUid, r.VersionNo, r.Verdict, r.Comment, r.CreatedAtUtc, r.CorrectedClassName)).ToList(),
                    dispute?.State, dispute?.EffectiveVerdict, dispute?.EffectiveCorrectedClassName);
            }).ToList();
            return new EvidenceSource(mediaId, frameId, kind, name, ts, key, att?.State, att?.Provenance, att?.ModelName, att?.ModelVersion,
                att?.ImageWidth, att?.ImageHeight, boxes, att?.Id,
                att is null ? [] : sourceReviewsBy[att.Id].OrderBy(r => r.CreatedAtUtc)
                    .Select(r => new EvidenceSourceReview(r.PublicUid, r.VersionNo, r.Verdict, r.Comment, r.CreatedAtUtc)).ToList(),
                att is null ? 0 : belowBy.GetValueOrDefault(att.Id), att?.CheckpointSha256, att?.ClassMapSha256, Convert.ToHexStringLower(sha),
                att is null ? [] : missedBy[att.Id].OrderBy(r => r.CreatedAtUtc)
                    .Select(r => new EvidenceMissedRisk(r.PublicUid, r.RiskClass, r.Comment, r.BoxXMin, r.BoxYMin, r.BoxXMax, r.BoxYMax, r.CreatedAtUtc)).ToList());
        }

        var framesBy = frames.ToLookup(f => f.MediaAssetId);
        return flightIds.ToDictionary(id => id, id =>
        {
            var mine = media.Where(m => m.FlightId == id).OrderBy(m => m.OriginalFileName).ToList();
            var sources = new List<EvidenceSource>();
            foreach (var m in mine)
            {
                if (m.Kind == MediaKind.Image)
                    sources.Add(Source(m.Id, null, m.Kind, m.OriginalFileName, null, m.StorageKey, m.Sha256));
                else
                    sources.AddRange(framesBy[m.Id].OrderBy(f => f.FrameIndex)
                        .Select(f => Source(m.Id, f.Id, m.Kind, m.OriginalFileName, f.TimestampMs, f.StorageKey, f.Sha256)));
            }
            var notReady = mine.Count(m => m.Kind == MediaKind.Video && m.ProcessingState != MediaProcessingState.Completed);
            var failed = mine.Count(m => m.Kind == MediaKind.Video && m.ProcessingState is MediaProcessingState.Failed or MediaProcessingState.Blocked);
            return new FlightEvidenceSet(id, mine.Count, notReady, failed, sources);
        });
    }
}
