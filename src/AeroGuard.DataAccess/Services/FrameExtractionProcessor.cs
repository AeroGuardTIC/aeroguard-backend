using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AeroGuard.DataAccess.Services;

public enum ExtractionOutcome { NothingToDo, Completed, Failed, Blocked }

/// <summary>
/// Claims one pending video at a time (lease via UPDLOCK/READPAST, so parallel workers never double-process),
/// extracts frames with the configured engine, and stores each frame once. If no approved engine is
/// available the video is marked Blocked: nothing is synthesized.
/// </summary>
public class FrameExtractionProcessor(
    AeroGuardDbContext db,
    IMediaStorage storage,
    IVideoFrameExtractor extractor,
    TimeProvider clock,
    ILogger<FrameExtractionProcessor> log)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(30);

    /// <param name="onlyMediaId">Restrict the claim to one video (targeted retry / tests); null = next in queue.</param>
    public async Task<(ExtractionOutcome Outcome, Guid? MediaId)> ProcessNextAsync(CancellationToken ct = default, Guid? onlyMediaId = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var staleBefore = now - Lease;
        // OUTPUT ... INTO: SQL Server rejects a bare OUTPUT clause on a table with triggers.
        var claimed = await db.Database.SqlQuery<Guid>($@"
DECLARE @claimed TABLE (Id uniqueidentifier);
UPDATE TOP (1) dbo.MediaAssets WITH (UPDLOCK, READPAST)
SET ProcessingState = 'Processing', ProcessingAttempts = ProcessingAttempts + 1, ProcessingUpdatedAtUtc = {now}
OUTPUT inserted.Id INTO @claimed
WHERE Kind = 'Video' AND RemovedAtUtc IS NULL AND ({onlyMediaId} IS NULL OR Id = {onlyMediaId})
  AND (ProcessingState = 'Pending' OR (ProcessingState = 'Processing' AND ProcessingUpdatedAtUtc < {staleBefore}));
SELECT Id AS [Value] FROM @claimed;").ToListAsync(ct);
        if (claimed.Count == 0)
            return (ExtractionOutcome.NothingToDo, null);

        var mediaId = claimed[0];
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(a => a.Id == mediaId, ct);

        if (!extractor.IsAvailable)
        {
            await FinishAsync(asset, MediaProcessingState.Blocked,
                $"FRAME_EXTRACTOR_UNAVAILABLE: no approved {extractor.EngineName} binary is configured; no frames were extracted.", ct);
            return (ExtractionOutcome.Blocked, mediaId);
        }

        var workDir = storage.CreateWorkDirectory();
        try
        {
            var frames = await extractor.ExtractAsync(storage.GetLocalPath(asset.StorageKey), asset.FrameIntervalMs ?? 5000, workDir, ct);
            var existing = (await db.VideoFrames.Where(f => f.MediaAssetId == mediaId).Select(f => f.FrameIndex).ToListAsync(ct)).ToHashSet();

            foreach (var frame in frames.Where(f => !existing.Contains(f.FrameIndex)))
            {
                var key = $"frames/{mediaId:N}/{frame.FrameIndex:D6}.png";
                storage.Delete(key); // a leftover file from a crashed attempt is replaced; its DB row never existed
                var (size, sha) = await storage.ImportFileAsync(frame.FilePath, key, ct);
                db.VideoFrames.Add(new VideoFrame
                {
                    Id = Guid.NewGuid(), MediaAssetId = mediaId, FrameIndex = frame.FrameIndex, TimestampMs = frame.TimestampMs,
                    Sha256 = sha, SizeBytes = size, StorageKey = key, CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
                });
            }
            await db.SaveChangesAsync(ct);
            await FinishAsync(asset, MediaProcessingState.Completed, null, ct);
            return (ExtractionOutcome.Completed, mediaId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            log.LogWarning(ex, "Frame extraction failed for media {MediaId}", mediaId);
            await FinishAsync(asset, MediaProcessingState.Failed, Truncate($"FRAME_EXTRACTION_FAILED: {ex.Message}"), ct);
            return (ExtractionOutcome.Failed, mediaId);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch (IOException) { /* best effort temp cleanup */ }
        }
    }

    private async Task FinishAsync(MediaAsset asset, MediaProcessingState state, string? error, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await db.MediaAssets.Where(a => a.Id == asset.Id).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.ProcessingState, state)
            .SetProperty(a => a.ProcessingError, error)
            .SetProperty(a => a.ProcessingUpdatedAtUtc, now), ct);

        var mission = await (from f in db.Flights join m in db.Missions on f.MissionId equals m.Id where f.Id == asset.FlightId select m).SingleAsync(ct);
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, FlightId = asset.FlightId,
            Action = $"FRAME_EXTRACTION_{state.ToString().ToUpperInvariant()}", ActorUserId = asset.UploadedByUserId,
            OccurredAtUtc = now, Detail = $"{asset.Id} engine={extractor.EngineName}",
        });
        await db.SaveChangesAsync(ct);
    }

    private static string Truncate(string value) => value.Length > 400 ? value[..400] : value;
}
