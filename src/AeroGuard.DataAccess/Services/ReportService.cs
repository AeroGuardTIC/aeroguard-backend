using System.Text.Json;
using AeroGuard.Business.Common;
using AeroGuard.Business.Media;
using AeroGuard.Business.Reports;
using AeroGuard.Business.Review;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Reports;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using AeroGuard.Models.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// Inspection report V1 (S10, Thikal 2026-11-21): one mission, all flights, DRAFT or FINAL, synchronous PDF.
/// Visibility = mission visibility (owner PHI, or SPHI of the unit); SUPER_ADMIN has no operational actor.
/// </summary>
public class ReportService(AeroGuardDbContext db, IMediaStorage storage, TimeProvider clock, Microsoft.Extensions.Options.IOptions<AeroGuard.Business.Analysis.AiInferenceOptions> ai) : IReportService
{
    public async Task<ServiceResult<ReportReadinessDto>> ReadinessAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (actor, mission, fail) = await LoadAsync<ReportReadinessDto>(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        var (_, counts, blockers, disclosures) = await EvaluateAsync(mission!, ct);
        var mayGenerate = OperationalScope.CanManage(await OperationalScope.AccessAsync(db, actor!, mission!.Id, ct));
        return ServiceResult<ReportReadinessDto>.Ok(Readiness(mission, counts, blockers, disclosures, mayGenerate, MaySignOffFinal(actor!, mission)));
    }

    /// <summary>
    /// C-04 4.4 (Abi, 26/29 Nov): generating the operational FINAL IS the supervisory sign-off. Only an SPHI of the mission's unit
    /// (visibility already restricts to the unit) who does not own the mission may do it; the owner, PHI or SPHI, prepares DRAFTs.
    /// A unit whose only SPHI owns the mission has no eligible signatory, so FINAL stays blocked (as the C-06 single-SPHI rule).
    /// The signing SPHI is recorded on the report row, in the audit event and on the PDF.
    /// </summary>
    // C-03: the named location plus its recorded coordinates, or a clear "Location unavailable" (never drone GPS).
    private static string LocationLine(Mission m) => m.LocationLat is { } lat && m.LocationLon is { } lon
        ? $"{m.LocationName} · {lat.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)}, {lon.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)} ({(m.LocationSource == AeroGuard.Business.Missions.LocationRules.MapPin ? "map pin" : "chosen place")}; not drone GPS)"
        : $"{m.LocationName} · Location unavailable (no coordinates recorded)";

    private static bool MaySignOffFinal(OperationalActor actor, Mission mission) => actor.IsSphi && mission.CreatedByUserId != actor.Id;

    public async Task<ServiceResult<IReadOnlyList<ReportDto>>> ListAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (_, mission, fail) = await LoadAsync<IReadOnlyList<ReportDto>>(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        return ServiceResult<IReadOnlyList<ReportDto>>.Ok(await ProjectAsync(db.InspectionReports.Where(r => r.MissionId == mission!.Id), ct));
    }

    public async Task<ServiceResult<ReportDto>> GenerateAsync(Guid actorId, string missionCode, string? kind, CancellationToken ct = default)
    {
        ReportKind? k = kind?.Trim().ToUpperInvariant() switch { "DRAFT" => ReportKind.Draft, "FINAL" => ReportKind.Final, _ => null };
        if (k is null)
            return ServiceResult<ReportDto>.Fail(ServiceError.Validation, "kind must be DRAFT or FINAL.");
        var (actor, mission, fail) = await LoadAsync<ReportDto>(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        // S06 §06.6 / RPT-G06: Editor Inspection generation is default-deny; Viewers only read.
        if (!OperationalScope.CanManage(await OperationalScope.AccessAsync(db, actor!, mission!.Id, ct)))
            return ServiceResult<ReportDto>.Fail(ServiceError.Forbidden);
        if (k == ReportKind.Final && !MaySignOffFinal(actor!, mission))
            return ServiceResult<ReportDto>.Fail(ServiceError.Forbidden,
                "FINAL is the supervisory sign-off of an SPHI of this unit who does not own the mission. The owner prepares DRAFTs.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Same mission lock as flight creation/transitions: serializes version numbers and flight completion.
        // shortcut: the PDF renders while the lock is held (one mission's flights wait a few seconds); move to a job queue if reports grow large.
        await db.Database.ExecuteSqlAsync($"UPDATE dbo.MissionFlightCounters SET LastFlightNo = LastFlightNo WHERE MissionId = {mission!.Id}", ct);
        var state = await db.Missions.AsNoTracking().Where(m => m.Id == mission.Id).Select(m => m.State).SingleAsync(ct);
        if (!ReportReadiness.MissionAllowsGeneration(state))
            return ServiceResult<ReportDto>.Fail(ServiceError.InvalidState, "Reports are generated while the mission is Active. Reopen a Completed mission to create a new version.");
        mission.State = state;

        var (flights, counts, blockers, disclosures) = await EvaluateAsync(mission, ct);
        if (k == ReportKind.Final && blockers.Count > 0)
            return ServiceResult<ReportDto>.Fail(ServiceError.InvalidState, "FINAL is not ready: " + string.Join(" ", blockers.Select(b => b.Text)));

        var version = (await db.InspectionReports.Where(r => r.MissionId == mission.Id).MaxAsync(r => (int?)r.VersionNo, ct) ?? 0) + 1;
        var id = Guid.NewGuid();
        var code = $"{mission.Code}-R{version:D2}";
        var now = clock.GetUtcNow().UtcDateTime;
        var people = await db.Users.Where(u => u.Id == actor!.Id || u.Id == mission.CreatedByUserId).Select(u => new { u.Id, u.PublicUid }).ToListAsync(ct);
        var unitCode = await db.OrganizationUnits.Where(o => o.Id == mission.OrganizationUnitId).Select(o => o.Code).SingleAsync(ct);
        var containsMock = counts.MockSources > 0;
        var snapshot = new ReportSnapshot(code, version, k.Value, now, people.Single(p => p.Id == actor!.Id).PublicUid,
            mission.Code, mission.Name, LocationLine(mission), mission.MissionDate, state.ToString(),
            people.Single(p => p.Id == mission.CreatedByUserId).PublicUid, unitCode, blockers, disclosures, counts, flights, containsMock);

        var pdf = InspectionPdf.Render(snapshot, ReadAll);
        var key = $"reports/{mission.Id:N}/{id:N}.pdf";
        var work = storage.CreateWorkDirectory();
        try
        {
            var local = Path.Combine(work, "report.pdf");
            await File.WriteAllBytesAsync(local, pdf, ct);
            var (size, sha) = await storage.ImportFileAsync(local, key, ct);
            db.InspectionReports.Add(new InspectionReport
            {
                Id = id, MissionId = mission.Id, OrganizationUnitId = mission.OrganizationUnitId, VersionNo = version, Code = code, Kind = k.Value,
                CreatedByUserId = actor!.Id, CreatedAtUtc = now, StorageKey = key, SizeBytes = size, Sha256 = sha, ContainsMock = containsMock,
                SourceJson = Manifest(counts, blockers, disclosures, flights),
            });
            db.OperationalAuditEvents.Add(new OperationalAuditEvent
            {
                OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, Action = "INSPECTION_REPORT_GENERATED",
                ActorUserId = actor.Id, OccurredAtUtc = now, Detail = $"{code} {k.Value.ToString().ToUpperInvariant()} sha256={Convert.ToHexString(sha).ToLowerInvariant()}"
                    + (k == ReportKind.Final ? " SPHI-SIGN-OFF" : ""),
            });
            if (mission.CreatedByUserId != actor.Id)
                Notifier.Add(db, [mission.CreatedByUserId], "REPORT", $"Inspection {k.Value.ToString().ToUpperInvariant()} {code} was generated for your mission.", "/reports", mission.Id, now);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never leave an unreferenced PDF behind; the version number stays free.
            await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            try { storage.Delete(key); } catch (IOException) { }
            if (ex is DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 } })
                return ServiceResult<ReportDto>.Fail(ServiceError.Conflict, "Another report version was created at the same time. Try again.");
            throw;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
        return ServiceResult<ReportDto>.Ok((await ProjectAsync(db.InspectionReports.Where(r => r.Id == id), ct)).Single());
    }

    public async Task<ServiceResult<MediaContent>> OpenPdfAsync(Guid actorId, Guid reportId, CancellationToken ct = default)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return ServiceResult<MediaContent>.Fail(ServiceError.Forbidden);
        // Checked against the actor's access NOW, not when the report was created.
        var report = await (from r in db.InspectionReports
                            join m in OperationalScope.VisibleMissions(db, actor) on r.MissionId equals m.Id
                            where r.Id == reportId
                            select new { r.StorageKey, r.Code }).AsNoTracking().SingleOrDefaultAsync(ct);
        if (report is null)
            return ServiceResult<MediaContent>.Fail(ServiceError.NotFound);
        return ServiceResult<MediaContent>.Ok(new MediaContent(storage.OpenRead(report.StorageKey), "application/pdf", $"AeroGuard-{report.Code}.pdf"));
    }

    // ---- helpers ----

    private async Task<(OperationalActor?, Mission?, ServiceResult<T>?)> LoadAsync<T>(Guid actorId, string missionCode, CancellationToken ct)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return (null, null, ServiceResult<T>.Fail(ServiceError.Forbidden));
        var mission = OperationalCodes.IsMissionCode(missionCode)
            ? await OperationalScope.VisibleMissions(db, actor).AsNoTracking().SingleOrDefaultAsync(m => m.Code == missionCode, ct)
            : null;
        return mission is null ? (actor, null, ServiceResult<T>.Fail(ServiceError.NotFound)) : (actor, mission, null);
    }

    private async Task<(List<ReportFlight>, ReadinessCounts, IReadOnlyList<ReadinessItem>, IReadOnlyList<ReadinessItem>)> EvaluateAsync(Mission mission, CancellationToken ct)
    {
        var rows = await db.Flights.Where(f => f.MissionId == mission.Id).OrderBy(f => f.FlightNo)
            .Select(f => new { f.Id, f.Code, f.State }).ToListAsync(ct);
        var threshold = ai.Value.ReviewConfidenceThreshold;
        var evidence = await FlightEvidence.LoadAsync(db, rows.Select(r => r.Id).ToList(), ct, threshold);
        var flights = rows.Select(r => new ReportFlight(r.Code, r.State.ToString(), evidence[r.Id].MediaCount, evidence[r.Id])).ToList();
        var counts = Count(flights, threshold);
        var (blockers, disclosures) = ReportReadiness.Evaluate(counts);
        return (flights, counts, blockers, disclosures);
    }

    internal static ReadinessCounts Count(IReadOnlyList<ReportFlight> flights, double? reviewThreshold = null)
    {
        var sources = flights.SelectMany(f => f.Evidence.Sources).ToList();
        var dets = sources.SelectMany(s => s.Detections).ToList();
        bool open(EvidenceDetection d) => d.Dispute == ReviewDisputeState.Open;
        return new ReadinessCounts(
            flights.Count, flights.Count(f => f.MediaCount == 0),
            sources.Count,
            sources.Count(s => s.State == AnalysisAttemptState.Completed),
            sources.Count(s => s.State is AnalysisAttemptState.Failed or AnalysisAttemptState.Blocked),
            sources.Count(s => s.State is AnalysisAttemptState.Queued or AnalysisAttemptState.Processing),
            sources.Count(s => s.State is null),
            sources.Count(s => s.State == AnalysisAttemptState.Completed && s.Detections.Count == 0),
            flights.Sum(f => f.Evidence.VideosNotReady - f.Evidence.VideosExtractionFailed),
            flights.Sum(f => f.Evidence.VideosExtractionFailed),
            dets.Count,
            dets.Count(d => d.Effective is not null),
            dets.Count(d => d.Effective is null && !open(d) && d.Reviews.Count == 0),
            dets.Count(d => d.Effective is null && !open(d) && d.Reviews.Count > 0),
            dets.Count(open),
            dets.Count(d => d.Provenance == InferenceProvenance.Mock),
            dets.Count(d => d.Provenance == InferenceProvenance.Real),
            sources.Count(s => s.Provenance == InferenceProvenance.Mock),
            sources.Count(s => s.NoBox && s.Decisions.Count == 0),
            sources.Count(s => s.NoBox && s.Decisions.Count > 0 && s.SourceEffective is null),
            sources.Count(s => s.NoBox && s.SourceEffective == SourceVerdict.Incorrect),
            sources.Sum(s => s.BelowThreshold), reviewThreshold,
            sources.Sum(s => s.Missed.Count));
    }

    private static ReportReadinessDto Readiness(Mission m, ReadinessCounts c, IReadOnlyList<ReadinessItem> blockers, IReadOnlyList<ReadinessItem> disclosures, bool mayGenerate, bool maySignOff)
    {
        // Source readiness and the actor's right are separate (S10 §10.4); both must hold for an enabled button.
        var can = mayGenerate && ReportReadiness.MissionAllowsGeneration(m.State);
        return new ReportReadinessDto(m.Code, m.State.ToString(), can, can, can && maySignOff && blockers.Count == 0, blockers, disclosures, c, maySignOff);
    }

    private byte[] ReadAll(string key)
    {
        using var s = storage.OpenRead(key);
        using var buffer = new MemoryStream();
        s.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>What this version included: source ids, run states, each detection's outcome and reviewer chain heads.</summary>
    private static string Manifest(ReadinessCounts c, IReadOnlyList<ReadinessItem> blockers, IReadOnlyList<ReadinessItem> disclosures, List<ReportFlight> flights) =>
        JsonSerializer.Serialize(new
        {
            policy = "report-v1-2026-11-21", template = InspectionPdf.TemplateId, counts = c, blockers, disclosures,
            flights = flights.Select(f => new
            {
                f.Code, f.State, f.MediaCount,
                sources = f.Evidence.Sources.Select(s => new
                {
                    s.MediaId, s.FrameId, s.TimestampMs, s.Name, s.FileSha256, s.AttemptId,
                    s.ModelName, s.ModelVersion, s.CheckpointSha256, s.ClassMapSha256,
                    state = s.State?.ToString(), provenance = s.Provenance?.ToString(),
                    sourceEffective = s.SourceEffective?.ToString(),
                    sourceReviews = s.Decisions.Select(r => new { r.ReviewerUid, r.VersionNo, verdict = r.Verdict.ToString(), r.Comment, r.AtUtc }),
                    detections = s.Detections.Select(d => new
                    {
                        d.Id, d.ClassName, d.Confidence, effective = d.Effective?.ToString(), dispute = d.Dispute?.ToString(),
                        d.ResolvedCorrectedClassName,
                        reviews = d.Reviews.Select(r => new { r.ReviewerUid, r.VersionNo, verdict = r.Verdict.ToString(), r.CorrectedClassName, r.Comment, r.AtUtc }),
                    }),
                }),
            }),
        });

    private async Task<IReadOnlyList<ReportDto>> ProjectAsync(IQueryable<InspectionReport> q, CancellationToken ct)
    {
        var rows = await (from r in q
                          join m in db.Missions on r.MissionId equals m.Id
                          join u in db.Users on r.CreatedByUserId equals u.Id
                          orderby r.VersionNo descending
                          select new { r, m.Code, u.PublicUid }).AsNoTracking().ToListAsync(ct);
        return rows.Select(x => new ReportDto(x.r.Id, x.r.Code, x.Code, x.r.VersionNo, x.r.Kind.ToString().ToUpperInvariant(), x.r.CreatedAtUtc,
            x.PublicUid, x.r.SizeBytes, Convert.ToHexString(x.r.Sha256).ToLowerInvariant(), x.r.ContainsMock)).ToList();
    }
}
