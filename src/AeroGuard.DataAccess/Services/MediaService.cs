using System.Text;
using System.Text.RegularExpressions;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Common;
using AeroGuard.Business.Media;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// Post-flight media intake (S07 §07.6, Abi video workflow). Same scope as missions: invisible → 404,
/// visible-but-forbidden → 403. Files are identified and validated by their bytes, hashed, stored privately,
/// and never overwritten. Upload does not start AI; the D13 flight state is then re-derived (OPS-G19, <see cref="FlightProgress"/>).
/// </summary>
public partial class MediaService(AeroGuardDbContext db, IMediaStorage storage, IOptions<MediaOptions> options, TimeProvider clock, FlightProgress progress) : IMediaService
{
    public const string UserUpload = "USER_UPLOAD";
    private static readonly FlightState[] UploadableFlightStates = [FlightState.Planned, FlightState.Uploaded, FlightState.Analyzed];
    private readonly MediaOptions _opt = options.Value;

    public async Task<ServiceResult<Created<MediaDto>>> UploadAsync(Guid actorId, string flightCode, UploadCommand c, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<Created<MediaDto>>(ServiceError.Forbidden);
        var target = await (from f in OperationalScope.VisibleFlights(db, actor)
                            join m in db.Missions on f.MissionId equals m.Id
                            where f.Code == flightCode
                            select new { Flight = f, Mission = m }).AsNoTracking().SingleOrDefaultAsync(ct);
        if (target is null)
            return Fail<Created<MediaDto>>(ServiceError.NotFound);
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, target.Mission.Id, ct)))
            return Fail<Created<MediaDto>>(ServiceError.Forbidden); // Viewer
        if (target.Mission.State != MissionState.Active || !UploadableFlightStates.Contains(target.Flight.State))
            return Fail<Created<MediaDto>>(ServiceError.InvalidState,
                "Uploads are accepted only for an Active mission and a flight that is not yet Reviewed or Completed.");
        if (c.IdempotencyKey is not null && !KeyPattern().IsMatch(c.IdempotencyKey))
            return Fail<Created<MediaDto>>(ServiceError.Validation, "Idempotency-Key must be 8-64 characters of A-Z, a-z, 0-9, '-' or '_'.");

        var staged = await storage.StageAsync(c.Content, Math.Max(_opt.MaxImageBytes, _opt.MaxVideoBytes), ct);
        var keepStaged = false;
        try
        {
            if (staged.Exceeded)
                return Fail<Created<MediaDto>>(ServiceError.PayloadTooLarge, "The file exceeds the maximum allowed size.");
            if (staged.SizeBytes == 0)
                return Fail<Created<MediaDto>>(ServiceError.Validation, "The file is empty.");

            var format = MediaInspector.Detect(staged.Header);
            if (format is null)
                return Fail<Created<MediaDto>>(ServiceError.UnsupportedMedia, "Only JPEG, PNG, MP4 and MOV files are accepted.");
            var limit = format.Kind == MediaKind.Image ? _opt.MaxImageBytes : _opt.MaxVideoBytes;
            if (staged.SizeBytes > limit)
                return Fail<Created<MediaDto>>(ServiceError.PayloadTooLarge, format.Kind == MediaKind.Image
                    ? $"Image files are limited to {limit:N0} bytes (12 MiB) so that AI analysis can accept them."
                    : $"{format.Kind} files are limited to {limit:N0} bytes.");

            await using (var file = storage.OpenStaged(staged))
            {
                var structureError = MediaInspector.ValidateStructure(file, format);
                if (structureError is not null)
                    return Fail<Created<MediaDto>>(ServiceError.InvalidMedia, structureError);
                if (format.Kind == MediaKind.Image)
                {
                    // AG-TL-AI-INTEGRATION-20261211-01: an image over 16 MP is refused here, before any AI scheduling (nothing stored).
                    // Unreadable dimensions keep the existing path: the AI step records IMAGE_DECODE_FAILED.
                    var bytes = new byte[file.Length];
                    file.ReadExactly(bytes);
                    file.Position = 0;
                    if (AnalysisRules.ReadDimensions(bytes) is (int w, int h) && (long)w * h > _opt.MaxImagePixels)
                        return Fail<Created<MediaDto>>(ServiceError.PayloadTooLarge,
                            $"The image is {w}x{h}; images are limited to {_opt.MaxImagePixels / 1e6:0.##} megapixels so that AI analysis can accept them.");
                }
            }

            // Idempotency: the same key + same bytes for the same flight replays; different bytes conflict.
            const string operationPrefix = "media.upload:";
            var operation = operationPrefix + flightCode;
            if (c.IdempotencyKey is not null)
            {
                var receipt = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(
                    r => r.ActorUserId == actor.Id && r.Operation == operation && r.Key == c.IdempotencyKey, ct);
                if (receipt is not null)
                {
                    return receipt.RequestHash.SequenceEqual(staged.Sha256)
                        ? await ReplayAsync(actor, receipt.ResourceId, ct)
                        : Fail<Created<MediaDto>>(ServiceError.IdempotencyConflict, "This Idempotency-Key was already used with a different file.");
                }
            }

            var now = clock.GetUtcNow().UtcDateTime;
            var mediaId = Guid.NewGuid();
            var finalKey = $"originals/{now:yyyy}/{now:MM}/{mediaId:N}{format.Extension}";
            var asset = new MediaAsset
            {
                Id = mediaId,
                FlightId = target.Flight.Id,
                Kind = format.Kind,
                ContentType = format.ContentType,
                OriginalFileName = SafeFileName(c.FileName, format.Extension),
                SizeBytes = staged.SizeBytes,
                Sha256 = staged.Sha256,
                StorageKey = finalKey,
                UploadedByUserId = actor.Id,
                UploadedAtUtc = now,
                EvidenceSource = UserUpload,
                CapturedAtUtc = null, // no trusted capture metadata parsed yet; never fabricated
                ProcessingState = format.Kind == MediaKind.Video ? MediaProcessingState.Pending : MediaProcessingState.NotRequired,
                FrameIntervalMs = format.Kind == MediaKind.Video ? _opt.FrameIntervalSeconds * 1000 : null,
                ProcessingUpdatedAtUtc = now,
            };

            await storage.PromoteAsync(staged, finalKey, ct);
            keepStaged = true; // the staged file is now the stored original
            // B-1: from here the original sits at its final key. A client abort (ct) must not stop the commit or the clean-up,
            // or the file would be left without a row, so this section uses CancellationToken.None. The file is deleted only
            // while its row provably does not exist: before the commit is attempted, or when a read after a failed commit
            // shows no row. If that read fails too, the file is kept (an accepted original is never deleted on a guess).
            var none = CancellationToken.None;
            var commitAttempted = false;
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(none);
                db.MediaAssets.Add(asset);
                db.OperationalAuditEvents.Add(new OperationalAuditEvent
                {
                    OrganizationUnitId = target.Mission.OrganizationUnitId, MissionId = target.Mission.Id, FlightId = target.Flight.Id,
                    Action = "MEDIA_UPLOADED", ActorUserId = actor.Id, OccurredAtUtc = now,
                    Detail = $"{format.Kind} {staged.SizeBytes} bytes sha256={Convert.ToHexString(staged.Sha256).ToLowerInvariant()}",
                });
                if (c.IdempotencyKey is not null)
                    db.IdempotencyRecords.Add(new IdempotencyRecord
                    {
                        ActorUserId = actor.Id, Operation = operation, Key = c.IdempotencyKey, RequestHash = staged.Sha256,
                        ResourceId = mediaId, CreatedAtUtc = now,
                    });
                try
                {
                    await db.SaveChangesAsync(none);
                    commitAttempted = true;
                    await tx.CommitAsync(none);
                }
                catch (DbUpdateException)
                {
                    // Never leave an unreferenced original behind.
                    await tx.RollbackAsync(none);
                    db.ChangeTracker.Clear();
                    storage.Delete(finalKey);
                    if (c.IdempotencyKey is not null)
                    {
                        var winner = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(
                            r => r.ActorUserId == actor.Id && r.Operation == operation && r.Key == c.IdempotencyKey, none);
                        if (winner is not null)
                            return winner.RequestHash.SequenceEqual(staged.Sha256)
                                ? await ReplayAsync(actor, winner.ResourceId, ct)
                                : Fail<Created<MediaDto>>(ServiceError.IdempotencyConflict, "This Idempotency-Key was already used with a different file.");
                    }
                    throw;
                }
            }
            catch (Exception e) when (e is not DbUpdateException)
            {
                db.ChangeTracker.Clear();
                if (!commitAttempted || await RowProvablyAbsentAsync(mediaId))
                    storage.Delete(finalKey);
                throw;
            }

            await progress.RecalculateAsync(target.Flight.Id, actor.Id, none); // the row is committed: keep flight progress in step
            var dto = (await ProjectAsync(actor, db.MediaAssets.Where(a => a.Id == mediaId), ct)).Single();
            return ServiceResult<Created<MediaDto>>.Ok(new Created<MediaDto>(dto, false));
        }
        finally
        {
            if (!keepStaged)
                storage.DiscardStaged(staged);
        }
    }

    public async Task<ServiceResult<IReadOnlyList<MediaDto>>> ListForFlightAsync(Guid actorId, string flightCode, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<IReadOnlyList<MediaDto>>(ServiceError.Forbidden);
        var flightId = await OperationalScope.VisibleFlights(db, actor).Where(f => f.Code == flightCode).Select(f => (Guid?)f.Id).SingleOrDefaultAsync(ct);
        if (flightId is null)
            return Fail<IReadOnlyList<MediaDto>>(ServiceError.NotFound);
        var items = await ProjectAsync(actor, db.MediaAssets.Where(a => a.FlightId == flightId).OrderBy(a => a.UploadedAtUtc), ct);
        return ServiceResult<IReadOnlyList<MediaDto>>.Ok(items);
    }

    public async Task<ServiceResult<MediaDto>> GetAsync(Guid actorId, Guid mediaId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<MediaDto>(ServiceError.Forbidden);
        var dto = (await ProjectAsync(actor, VisibleMedia(actor).Where(a => a.Id == mediaId), ct)).SingleOrDefault();
        return dto is null ? Fail<MediaDto>(ServiceError.NotFound) : ServiceResult<MediaDto>.Ok(dto);
    }

    public async Task<ServiceResult<MediaContent>> OpenContentAsync(Guid actorId, Guid mediaId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<MediaContent>(ServiceError.Forbidden);
        var asset = await VisibleMedia(actor).AsNoTracking().SingleOrDefaultAsync(a => a.Id == mediaId, ct);
        return asset is null
            ? Fail<MediaContent>(ServiceError.NotFound)
            : ServiceResult<MediaContent>.Ok(new MediaContent(storage.OpenRead(asset.StorageKey), asset.ContentType, asset.OriginalFileName));
    }

    public async Task<ServiceResult<IReadOnlyList<FrameDto>>> ListFramesAsync(Guid actorId, Guid mediaId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<IReadOnlyList<FrameDto>>(ServiceError.Forbidden);
        if (!await VisibleMedia(actor).AnyAsync(a => a.Id == mediaId, ct))
            return Fail<IReadOnlyList<FrameDto>>(ServiceError.NotFound);
        var frames = await db.VideoFrames.AsNoTracking().Where(f => f.MediaAssetId == mediaId).OrderBy(f => f.FrameIndex).ToListAsync(ct);
        return ServiceResult<IReadOnlyList<FrameDto>>.Ok(frames.Select(ToFrameDto).ToList());
    }

    public async Task<ServiceResult<MediaContent>> OpenFrameAsync(Guid actorId, Guid frameId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<MediaContent>(ServiceError.Forbidden);
        var frame = await (from f in db.VideoFrames
                           join a in VisibleMedia(actor) on f.MediaAssetId equals a.Id
                           where f.Id == frameId
                           select f).AsNoTracking().SingleOrDefaultAsync(ct);
        return frame is null
            ? Fail<MediaContent>(ServiceError.NotFound)
            : ServiceResult<MediaContent>.Ok(new MediaContent(storage.OpenRead(frame.StorageKey), "image/png", $"frame_{frame.FrameIndex:D6}.png"));
    }

    public async Task<ServiceResult<MediaDto>> RequestExtractionAsync(Guid actorId, Guid mediaId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<MediaDto>(ServiceError.Forbidden);
        var asset = await VisibleMedia(actor).AsNoTracking().SingleOrDefaultAsync(a => a.Id == mediaId, ct);
        if (asset is null)
            return Fail<MediaDto>(ServiceError.NotFound);
        var missionId = await db.Flights.Where(f => f.Id == asset.FlightId).Select(f => f.MissionId).SingleAsync(ct);
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, missionId, ct)))
            return Fail<MediaDto>(ServiceError.Forbidden); // Viewer
        if (asset.Kind != MediaKind.Video)
            return Fail<MediaDto>(ServiceError.InvalidState, "Frame extraction applies to videos only.");
        if (asset.ProcessingState == MediaProcessingState.Completed)
            return Fail<MediaDto>(ServiceError.InvalidState, "Frames have already been extracted for this video.");

        // Conditional re-queue: only Failed/Blocked move to Pending; Pending/Processing stay as they are (idempotent).
        var now = clock.GetUtcNow().UtcDateTime;
        var requeued = await db.MediaAssets
            .Where(a => a.Id == mediaId && (a.ProcessingState == MediaProcessingState.Failed || a.ProcessingState == MediaProcessingState.Blocked))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProcessingState, MediaProcessingState.Pending)
                .SetProperty(a => a.ProcessingError, (string?)null).SetProperty(a => a.ProcessingUpdatedAtUtc, now), ct);
        if (requeued == 1)
        {
            var mission = await (from f in db.Flights join m in db.Missions on f.MissionId equals m.Id where f.Id == asset.FlightId select m).SingleAsync(ct);
            db.OperationalAuditEvents.Add(new OperationalAuditEvent
            {
                OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, FlightId = asset.FlightId,
                Action = "FRAME_EXTRACTION_REQUESTED", ActorUserId = actor.Id, OccurredAtUtc = now, Detail = mediaId.ToString(),
            });
            await db.SaveChangesAsync(ct);
        }
        return await GetAsync(actorId, mediaId, ct);
    }

    /// <summary>B-1: true only when a fresh read shows no row for the media; false when the row exists or the read fails.</summary>
    private async Task<bool> RowProvablyAbsentAsync(Guid mediaId)
    {
        try
        {
            return !await db.MediaAssets.AsNoTracking().AnyAsync(a => a.Id == mediaId, CancellationToken.None);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------------- R9 / DEC-B1: permanent duplicate removal (migration #14) ----------------

    public const string RemoveConfirmation = "REMOVE";
    internal const string DuplicateRemovedAction = "MEDIA_DUPLICATE_REMOVED";

    public async Task<ServiceResult<DuplicateRemovalDto>> RemoveDuplicateAsync(Guid actorId, Guid mediaId, RemoveDuplicateCommand c, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return Fail<DuplicateRemovalDto>(ServiceError.Forbidden);
        // Removed rows are filtered everywhere; this lookup sees them so a repeated request is answered, not 404.
        var target = await (from a in db.MediaAssets.IgnoreQueryFilters()
                            join f in OperationalScope.VisibleFlights(db, actor) on a.FlightId equals f.Id
                            join m in db.Missions on f.MissionId equals m.Id
                            where a.Id == mediaId
                            select new { Asset = a, Flight = f, Mission = m }).SingleOrDefaultAsync(ct);
        if (target is null)
            return Fail<DuplicateRemovalDto>(ServiceError.NotFound);
        var (asset, flight, mission) = (target.Asset, target.Flight, target.Mission);
        // Mission owner or supervising SPHI only (DEC-B1); editors and viewers cannot remove evidence.
        if (!actor.IsSphi && mission.CreatedByUserId != actor.Id)
            return Fail<DuplicateRemovalDto>(ServiceError.Forbidden);

        // Canonical original: the earliest identical upload in the same flight (tie-break by Id), removed or not.
        var original = await db.MediaAssets.IgnoreQueryFilters()
            .Where(o => o.FlightId == asset.FlightId && o.Sha256 == asset.Sha256 && o.SizeBytes == asset.SizeBytes)
            .OrderBy(o => o.UploadedAtUtc).ThenBy(o => o.Id).Select(o => o.Id).FirstAsync(ct);

        if (asset.RemovedAtUtc is { } removedAt) // idempotent repeat: finish a file deletion that failed earlier
            return ServiceResult<DuplicateRemovalDto>.Ok(new(asset.Id, original, removedAt, await DeleteRemovedFilesAsync(asset, ct)));

        if (original == asset.Id)
            return Fail<DuplicateRemovalDto>(ServiceError.InvalidState,
                "This is the original upload (or has no byte-identical copy in this flight). Only a later duplicate can be removed.");
        if (!string.Equals(c.Confirmation?.Trim(), RemoveConfirmation, StringComparison.Ordinal))
            return Fail<DuplicateRemovalDto>(ServiceError.Validation, $"Type {RemoveConfirmation} to confirm the permanent removal.");
        var reason = c.Reason?.Trim();
        if (reason is null || reason.Length is < LocationRules.MinOverrideReason or > LocationRules.MaxOverrideReason || reason.Any(char.IsControl))
            return Fail<DuplicateRemovalDto>(ServiceError.Validation, "reason must be 3 to 500 characters.");
        // The same locks, in the same order, as report generation (mission counter row) and AI job creation (flight row):
        // a job or report committed first is seen by the checks below, and one started later waits and then no longer sees the upload.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"UPDATE dbo.MissionFlightCounters SET LastFlightNo = LastFlightNo WHERE MissionId = {mission.Id}", ct);
        await db.Database.ExecuteSqlAsync($"SELECT Id FROM dbo.Flights WITH (UPDLOCK, HOLDLOCK) WHERE Id = {flight.Id}", ct);
        var states = await (from f in db.Flights join m in db.Missions on f.MissionId equals m.Id where f.Id == flight.Id
                            select new { Mission = m.State, Flight = f.State }).AsNoTracking().SingleAsync(ct);
        if (states.Mission != MissionState.Active || !UploadableFlightStates.Contains(states.Flight))
            return Fail<DuplicateRemovalDto>(ServiceError.InvalidState,
                "Evidence can be removed only while the mission is Active and the flight is not yet Reviewed or Completed.");
        // Any AI job (and so any detection, review, source review or dispute) on this upload or its frames blocks removal.
        var frameIds = db.VideoFrames.IgnoreQueryFilters().Where(v => v.MediaAssetId == asset.Id).Select(v => (Guid?)v.Id);
        if (await db.AiJobItems.AnyAsync(i => i.MediaAssetId == asset.Id || frameIds.Contains(i.VideoFrameId), ct))
            return Fail<DuplicateRemovalDto>(ServiceError.InvalidState,
                "This upload has AI analysis, so it may have reviews or disputes. It cannot be removed in this release.");
        // A report generated after this upload may have included it, so the evidence must stay.
        if (await db.InspectionReports.AnyAsync(r => r.MissionId == mission.Id && r.CreatedAtUtc >= asset.UploadedAtUtc, ct))
            return Fail<DuplicateRemovalDto>(ServiceError.InvalidState,
                "A report was generated after this upload and may include it. It cannot be removed.");

        var now = clock.GetUtcNow().UtcDateTime;
        asset.RemovedAtUtc = now;
        asset.RemovedByUserId = actor.Id;
        asset.RemovalReason = reason;
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, FlightId = flight.Id,
            Action = DuplicateRemovedAction, ActorUserId = actor.Id, OccurredAtUtc = now,
            Detail = $"{asset.Id} duplicate of {original}: {reason}",
        });
        try
        {
            await db.SaveChangesAsync(ct); // RowVersion: a concurrent change wins and this request reports a conflict
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Fail<DuplicateRemovalDto>(ServiceError.Conflict, "The upload changed while it was being removed. Reload and try again.");
        }
        return ServiceResult<DuplicateRemovalDto>.Ok(new(asset.Id, original, now, await DeleteRemovedFilesAsync(asset, ct)));
    }

    /// <summary>Deletes the removed upload's file and its frame files from active storage; backups are untouched. False = retry later.</summary>
    private async Task<bool> DeleteRemovedFilesAsync(MediaAsset asset, CancellationToken ct)
    {
        if (asset.FileDeletedAtUtc is not null)
            return true;
        try
        {
            foreach (var key in await db.VideoFrames.IgnoreQueryFilters().Where(v => v.MediaAssetId == asset.Id).Select(v => v.StorageKey).ToListAsync(ct))
                storage.Delete(key);
            storage.Delete(asset.StorageKey);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // the tombstone is committed; a repeated request finishes the deletion
        }
        asset.FileDeletedAtUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private IQueryable<MediaAsset> VisibleMedia(OperationalActor actor) =>
        from a in db.MediaAssets join f in OperationalScope.VisibleFlights(db, actor) on a.FlightId equals f.Id select a;

    private async Task<ServiceResult<Created<MediaDto>>> ReplayAsync(OperationalActor actor, Guid mediaId, CancellationToken ct)
    {
        var dto = (await ProjectAsync(actor, VisibleMedia(actor).Where(a => a.Id == mediaId), ct)).SingleOrDefault();
        return dto is null ? Fail<Created<MediaDto>>(ServiceError.NotFound) : ServiceResult<Created<MediaDto>>.Ok(new Created<MediaDto>(dto, true));
    }

    private async Task<IReadOnlyList<MediaDto>> ProjectAsync(OperationalActor actor, IQueryable<MediaAsset> query, CancellationToken ct)
    {
        var rows = await (from a in query
                          join f in db.Flights on a.FlightId equals f.Id
                          join m in db.Missions on f.MissionId equals m.Id
                          join u in db.Users on a.UploadedByUserId equals u.Id
                          select new
                          {
                              Asset = a, FlightCode = f.Code, MissionCode = m.Code, Uploader = u.PublicUid,
                              Frames = db.VideoFrames.Count(v => v.MediaAssetId == a.Id),
                              // D12 duplicate candidate: earliest other upload with identical bytes in the same flight.
                              DuplicateOf = db.MediaAssets
                                  .Where(o => o.FlightId == a.FlightId && o.Sha256 == a.Sha256 && o.Id != a.Id && o.UploadedAtUtc <= a.UploadedAtUtc)
                                  .OrderBy(o => o.UploadedAtUtc).Select(o => (Guid?)o.Id).FirstOrDefault(),
                          }).AsNoTracking().ToListAsync(ct);
        return rows.Select(r => new MediaDto(
            r.Asset.Id, r.FlightCode, r.MissionCode, r.Asset.Kind.ToString(), r.Asset.ContentType, r.Asset.OriginalFileName,
            r.Asset.SizeBytes, Hex(r.Asset.Sha256), r.Uploader, r.Asset.UploadedAtUtc, r.Asset.EvidenceSource, r.Asset.CapturedAtUtc,
            r.Asset.ProcessingState.ToString(), r.Asset.FrameIntervalMs, r.Asset.ProcessingError, r.Frames, r.DuplicateOf)).ToList();
    }

    internal static FrameDto ToFrameDto(VideoFrame f) => new(f.Id, f.MediaAssetId, f.FrameIndex, f.TimestampMs, Hex(f.Sha256), f.SizeBytes);

    private static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();

    /// <summary>Display-only file name: no directories, no control characters, bounded length.</summary>
    public static string SafeFileName(string? name, string extension)
    {
        var baseName = Path.GetFileName(name ?? string.Empty);
        var cleaned = new StringBuilder();
        foreach (var ch in baseName)
            if (!char.IsControl(ch) && ch is not ('/' or '\\' or ':' or '"' or '<' or '>' or '|' or '?' or '*'))
                cleaned.Append(ch);
        var result = cleaned.ToString().Trim().TrimStart('.');
        if (result.Length == 0)
            result = "upload" + extension;
        return result.Length > 255 ? result[..255] : result;
    }

    private static ServiceResult<T> Fail<T>(ServiceError error, string? detail = null) => ServiceResult<T>.Fail(error, detail);

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex KeyPattern();
}
