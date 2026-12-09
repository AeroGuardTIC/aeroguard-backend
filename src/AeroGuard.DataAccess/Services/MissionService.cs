using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AeroGuard.Business.Common;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using AeroGuard.Models.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Actor = AeroGuard.DataAccess.Services.OperationalActor;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// Mission and flight use cases (S07). Every read and write is scoped server-side:
/// PHI = own missions in current unit, SPH = missions of own unit, SUPER_ADMIN = none.
/// Invisible targets → NotFound (404); visible but not allowed → Forbidden (403).
/// </summary>
public partial class MissionService(AeroGuardDbContext db, TimeProvider clock, FlightProgress progress,
    Microsoft.Extensions.Options.IOptions<LocationOptions> locationOptions, Microsoft.Extensions.Options.IOptions<AeroGuard.Business.Analysis.AiInferenceOptions> ai) : IMissionService
{
    private static readonly DateOnly MinMissionDate = new(2020, 1, 1);
    private static readonly int[] AllowedPageSizes = [20, 50, 100];

    // ---------------- Missions ----------------

    public async Task<ServiceResult<Created<MissionDto>>> CreateAsync(Guid actorId, CreateMissionCommand c, CancellationToken ct = default)
    {
        var actor = await LoadActorAsync(actorId, ct);
        if (actor is null)
            return ServiceResult<Created<MissionDto>>.Fail(ServiceError.Forbidden);
        if (actor.RoleKey != RoleKeys.Phi && !actor.IsSphi)   // C-01 (Abi, 26 Nov): PHI and SPHI create top-level missions; SA never
            return ServiceResult<Created<MissionDto>>.Fail(ServiceError.Forbidden);

        var error = ValidateMissionFields(c.Name, c.LocationName, c.MissionDate, c.Notes, isNew: true) ?? ValidateKey(c.IdempotencyKey) ?? LocationRules.Validate(c.Location, "location")
            ?? LocationRules.ValidateRadius(c.InspectionRadiusM);
        if (error is not null)
            return ServiceResult<Created<MissionDto>>.Fail(ServiceError.Validation, error);

        const string operation = "mission.create";
        var name = NormalizeName(c.Name!);
        // Requests without a structured location keep the pre-#9 hash, so stored receipts still replay.
        var hash = c.Location is null
            ? RequestHash(name, c.LocationName!.Trim(), c.MissionDate!.Value.ToString("yyyy-MM-dd"), c.Notes?.Trim() ?? "")
            : RequestHash(name, c.LocationName!.Trim(), c.MissionDate!.Value.ToString("yyyy-MM-dd"), c.Notes?.Trim() ?? "", LocationKey(c.Location));
        if (c.InspectionRadiusM is { } radius) // requests without a radius keep the pre-#13 hash
            hash = RequestHash(Convert.ToHexString(hash), "r=" + radius);
        var replay = await ReplayAsync(actor, operation, c.IdempotencyKey, hash, id => GetMissionDtoAsync(actor, id, ct), ct);
        if (replay is not null)
            return replay;
        // After the replay check, so a retry is replayed rather than refused; re-checked in case a same-key twin just committed.
        if (await NameTakenAsync(name, null, ct))
            return await ReplayAsync(actor, operation, c.IdempotencyKey, hash, id => GetMissionDtoAsync(actor, id, ct), ct)
                   ?? ServiceResult<Created<MissionDto>>.Fail(ServiceError.Conflict, NameTakenMessage(name));

        var now = Now();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var sequence = (await db.Database.SqlQuery<long>($"SELECT NEXT VALUE FOR dbo.MissionCodeSequence AS [Value]").ToListAsync(ct)).Single();
        var mission = new Mission
        {
            Id = Guid.NewGuid(),
            Code = OperationalCodes.Mission(sequence),
            Name = name,
            LocationName = c.LocationName.Trim(),
            MissionDate = c.MissionDate.Value,
            Notes = string.IsNullOrWhiteSpace(c.Notes) ? null : c.Notes.Trim(),
            State = MissionState.Draft,
            OrganizationUnitId = actor.UnitId,   // server-derived original group (D16/D59), never client input
            CreatedByUserId = actor.Id,          // server-derived creator (D26)
            CreatedAtUtc = now, UpdatedAtUtc = now, StateChangedAtUtc = now,
            InspectionRadiusM = c.InspectionRadiusM,
        };
        if (c.Location is not null)
            ApplyLocation(mission, c.Location);
        db.Missions.Add(mission);
        db.MissionFlightCounters.Add(new MissionFlightCounter { MissionId = mission.Id, LastFlightNo = 0 });
        Audit(mission, null, "MISSION_CREATED", actor.Id, mission.Code, now);
        AddReceipt(actor, operation, c.IdempotencyKey, hash, mission.Id, now);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException) when (c.IdempotencyKey is not null)
        {
            // A concurrent request with the same key won the race: replay its result.
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return await ReplayAsync(actor, operation, c.IdempotencyKey, hash, id => GetMissionDtoAsync(actor, id, ct), ct)
                   ?? ServiceResult<Created<MissionDto>>.Fail(ServiceError.Conflict);
        }

        return ServiceResult<Created<MissionDto>>.Ok(new Created<MissionDto>((await GetMissionDtoAsync(actor, mission.Id, ct))!, false));
    }

    public async Task<ServiceResult<PagedResult<MissionDto>>> ListAsync(Guid actorId, MissionQuery q, CancellationToken ct = default)
    {
        var actor = await LoadActorAsync(actorId, ct);
        if (actor is null)
            return ServiceResult<PagedResult<MissionDto>>.Fail(ServiceError.Forbidden);
        if (q.Page < 1 || !AllowedPageSizes.Contains(q.PageSize))
            return ServiceResult<PagedResult<MissionDto>>.Fail(ServiceError.Validation, "page must be >= 1 and pageSize one of 20, 50, 100.");
        if (q.Search is { Length: > 100 })
            return ServiceResult<PagedResult<MissionDto>>.Fail(ServiceError.Validation, "search is limited to 100 characters.");

        var query = Visible(actor);
        if (!string.IsNullOrWhiteSpace(q.State))
        {
            if (!Enum.TryParse<MissionState>(q.State, true, out var state) || !Enum.IsDefined(state))
                return ServiceResult<PagedResult<MissionDto>>.Fail(ServiceError.Validation, "Unknown mission state.");
            query = query.Where(m => m.State == state);
        }
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var s = q.Search.Trim();
            query = query.Where(m => m.Name.Contains(s) || m.LocationName.Contains(s) || m.Code.Contains(s));
        }

        var total = await query.CountAsync(ct);
        var page = query.OrderByDescending(m => m.CreatedAtUtc).ThenByDescending(m => m.Id)
            .Skip((q.Page - 1) * q.PageSize).Take(q.PageSize);
        var items = await ProjectMissionsAsync(actor, page, ct);
        return ServiceResult<PagedResult<MissionDto>>.Ok(new PagedResult<MissionDto>(items, q.Page, q.PageSize, total));
    }

    public async Task<ServiceResult<MissionDto>> GetAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var actor = await LoadActorAsync(actorId, ct);
        if (actor is null)
            return ServiceResult<MissionDto>.Fail(ServiceError.Forbidden);
        var dto = OperationalCodes.IsMissionCode(missionCode)
            ? (await ProjectMissionsAsync(actor, Visible(actor).Where(m => m.Code == missionCode), ct)).SingleOrDefault()
            : null;
        return dto is null ? ServiceResult<MissionDto>.Fail(ServiceError.NotFound) : ServiceResult<MissionDto>.Ok(dto);
    }

    public async Task<ServiceResult<MissionDto>> UpdateAsync(Guid actorId, string missionCode, UpdateMissionCommand c, CancellationToken ct = default)
    {
        var (actor, mission, fail) = await LoadMissionForWriteAsync(actorId, missionCode, ct);
        if (fail is not null)
            return fail;

        var error = ValidateMissionFields(c.Name, c.LocationName, c.MissionDate, c.Notes, isNew: false) ?? LocationRules.Validate(c.Location, "location")
            ?? LocationRules.ValidateRadius(c.InspectionRadiusM);
        if (error is not null)
            return ServiceResult<MissionDto>.Fail(ServiceError.Validation, error);
        if (!TryParseVersion(c.ExpectedVersion, out var expected))
            return ServiceResult<MissionDto>.Fail(ServiceError.Validation, "expectedVersion is required.");
        if (!LifecycleRules.MissionEditable(mission!.State))
            return ServiceResult<MissionDto>.Fail(ServiceError.InvalidState, $"A {mission.State} mission is read-only.");
        if (!expected.SequenceEqual(mission.RowVersion))
            return ServiceResult<MissionDto>.Stale(Version(mission.RowVersion));
        // Only a real rename is checked, so a legacy duplicate stays editable under its own name.
        var name = NormalizeName(c.Name!);
        if (!string.Equals(name, NormalizeName(mission.Name), StringComparison.OrdinalIgnoreCase) && await NameTakenAsync(name, mission.Id, ct))
            return ServiceResult<MissionDto>.Fail(ServiceError.Conflict, NameTakenMessage(name));

        var now = Now();
        db.Entry(mission).Property(m => m.RowVersion).OriginalValue = expected;
        mission.Name = name;
        mission.LocationName = c.LocationName!.Trim();
        mission.MissionDate = c.MissionDate!.Value;
        mission.Notes = string.IsNullOrWhiteSpace(c.Notes) ? null : c.Notes.Trim();
        var locationChanged = c.Location is not null && ApplyLocation(mission, c.Location);
        var radiusChanged = c.InspectionRadiusM is not null && c.InspectionRadiusM != mission.InspectionRadiusM;
        if (radiusChanged)
            mission.InspectionRadiusM = c.InspectionRadiusM;
        mission.UpdatedAtUtc = now;
        var detail = string.Join(';', new[] { locationChanged ? "LOCATION_CHANGED" : null, radiusChanged ? $"INSPECTION_RADIUS_M={mission.InspectionRadiusM}" : null }.OfType<string>());
        Audit(mission, null, "MISSION_UPDATED", actor!.Id, detail.Length == 0 ? null : detail, now);

        return await SaveVersionedAsync(mission, () => GetMissionDtoAsync(actor, mission.Id, ct), ct);
    }

    public async Task<ServiceResult<MissionDto>> TransitionAsync(Guid actorId, string missionCode, TransitionCommand c, CancellationToken ct = default)
    {
        var (actor, mission, fail) = await LoadMissionForWriteAsync(actorId, missionCode, ct);
        if (fail is not null)
            return fail;
        if (!Enum.TryParse<MissionState>(c.TargetState, true, out var target) || !Enum.IsDefined(target))
            return ServiceResult<MissionDto>.Fail(ServiceError.Validation, "Unknown target state.");
        if (c.Reason is { Length: > 400 })
            return ServiceResult<MissionDto>.Fail(ServiceError.Validation, "reason is limited to 400 characters.");
        if (!TryParseVersion(c.ExpectedVersion, out var expected))
            return ServiceResult<MissionDto>.Fail(ServiceError.Validation, "expectedVersion is required.");

        var decision = LifecycleRules.Mission(mission!.State, target, mission.CreatedByUserId == actor!.Id, actor.IsSphi,
            !string.IsNullOrWhiteSpace(c.Reason));
        var refused = Refuse<MissionDto>(decision, $"{mission.State} -> {target} is not an available mission transition.");
        if (refused is not null)
            return refused;
        if (!expected.SequenceEqual(mission.RowVersion))
            return ServiceResult<MissionDto>.Stale(Version(mission.RowVersion));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockMissionChildrenAsync(mission.Id, ct);

        if (target == MissionState.Completed)
        {
            // Completion checklist (minimum): at least one flight and every flight Completed. Full checklist is OPS-G02.
            var flights = await db.Flights.Where(f => f.MissionId == mission.Id).Select(f => f.State).ToListAsync(ct);
            if (flights.Count == 0 || flights.Any(s => s != FlightState.Completed))
                return await RollbackAsync<MissionDto>(tx, ServiceError.InvalidState,
                    "Completion checklist not met: the mission needs at least one flight and every flight must be Completed.", ct);
        }

        var now = Now();
        var from = mission.State;
        db.Entry(mission).Property(m => m.RowVersion).OriginalValue = expected;
        mission.State = target;
        mission.StateChangedAtUtc = now;
        mission.UpdatedAtUtc = now;
        Audit(mission, null, "MISSION_STATE_CHANGED", actor.Id, Detail(from, target, c.Reason), now);

        return await SaveVersionedAsync(mission, () => GetMissionDtoAsync(actor, mission.Id, ct), ct, tx);
    }

    // ---------------- Flights ----------------

    public async Task<ServiceResult<Created<FlightDto>>> CreateFlightAsync(Guid actorId, string missionCode, CreateFlightCommand c, CancellationToken ct = default)
    {
        var (actor, mission, fail) = await LoadMissionForWriteAsync(actorId, missionCode, ct);
        if (fail is not null)
            return ServiceResult<Created<FlightDto>>.Fail(fail.Error, fail.Detail);

        var (outsideKm, overrideReason, siteError) = SiteRadiusCheck(mission!, c.Site, c.SiteOverrideReason);
        var error = ValidateFlightName(c.Name) ?? ValidateNotes(c.Notes) ?? ValidateKey(c.IdempotencyKey)
            ?? LocationRules.Validate(c.Site, "site") ?? siteError;
        if (error is not null)
            return ServiceResult<Created<FlightDto>>.Fail(ServiceError.Validation, error);

        var operation = $"flight.create:{mission!.Code}";
        var flightName = FlightName(c.Name);
        // Unnamed flights keep the pre-name hash, so receipts stored before the upgrade still replay.
        var hash = overrideReason is not null ? RequestHash(mission.Code, c.Notes?.Trim() ?? "", flightName ?? "", LocationKey(c.Site!), overrideReason)
            : c.Site is not null ? RequestHash(mission.Code, c.Notes?.Trim() ?? "", flightName ?? "", LocationKey(c.Site))
            : flightName is null ? RequestHash(mission.Code, c.Notes?.Trim() ?? "") : RequestHash(mission.Code, c.Notes?.Trim() ?? "", flightName);
        var replay = await ReplayAsync(actor!, operation, c.IdempotencyKey, hash, id => GetFlightDtoAsync(actor!, id, ct), ct);
        if (replay is not null)
            return replay;

        var now = Now();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Atomic per-mission allocation; also locks the mission's children against concurrent completion.
        var flightNo = (await db.Database
            .SqlQuery<int>($"UPDATE dbo.MissionFlightCounters SET LastFlightNo = LastFlightNo + 1 OUTPUT inserted.LastFlightNo AS [Value] WHERE MissionId = {mission.Id}")
            .ToListAsync(ct)).Single();

        // Re-check the parent state under the lock (flights only while the mission is Active).
        var parentState = await db.Missions.AsNoTracking().Where(m => m.Id == mission.Id).Select(m => m.State).SingleAsync(ct);
        if (parentState != MissionState.Active)
            return await RollbackAsync<Created<FlightDto>>(tx, ServiceError.InvalidState, "Flights can only be added to an Active mission.", ct);
        if (flightNo > OperationalCodes.MaxFlightsPerMission)
            return await RollbackAsync<Created<FlightDto>>(tx, ServiceError.Conflict,
                $"A mission supports at most {OperationalCodes.MaxFlightsPerMission} flights (D25 overflow policy undecided).", ct);

        var flight = new Flight
        {
            Id = Guid.NewGuid(),
            MissionId = mission.Id,
            FlightNo = flightNo,
            Code = OperationalCodes.Flight(mission.Code, flightNo),
            Name = flightName,
            State = FlightState.Planned,
            Notes = string.IsNullOrWhiteSpace(c.Notes) ? null : c.Notes.Trim(),
            CapturedAtUtc = null, // set only from real capture evidence (BE-3)
            CreatedByUserId = actor!.Id,
            CreatedAtUtc = now, UpdatedAtUtc = now, StateChangedAtUtc = now,
        };
        if (c.Site is not null)
            ApplySite(flight, c.Site);
        db.Flights.Add(flight);
        Audit(mission, flight.Id, "FLIGHT_CREATED", actor.Id, flight.Code, now);
        if (overrideReason is not null)
            Audit(mission, flight.Id, SiteOverrideAction, actor.Id, overrideReason, now); // the recorded reason (append-only log)
        AddReceipt(actor, operation, c.IdempotencyKey, hash, flight.Id, now);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException) when (c.IdempotencyKey is not null)
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return await ReplayAsync(actor, operation, c.IdempotencyKey, hash, id => GetFlightDtoAsync(actor, id, ct), ct)
                   ?? ServiceResult<Created<FlightDto>>.Fail(ServiceError.Conflict);
        }

        return ServiceResult<Created<FlightDto>>.Ok(new Created<FlightDto>((await GetFlightDtoAsync(actor, flight.Id, ct))!, false));
    }

    public async Task<ServiceResult<IReadOnlyList<FlightDto>>> ListFlightsAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var actor = await LoadActorAsync(actorId, ct);
        if (actor is null)
            return ServiceResult<IReadOnlyList<FlightDto>>.Fail(ServiceError.Forbidden);
        var missionId = OperationalCodes.IsMissionCode(missionCode)
            ? await Visible(actor).Where(m => m.Code == missionCode).Select(m => (Guid?)m.Id).SingleOrDefaultAsync(ct)
            : null;
        if (missionId is null)
            return ServiceResult<IReadOnlyList<FlightDto>>.Fail(ServiceError.NotFound);
        var flights = await ProjectFlightsAsync(db.Flights.Where(f => f.MissionId == missionId).OrderBy(f => f.FlightNo), ct);
        return ServiceResult<IReadOnlyList<FlightDto>>.Ok(flights);
    }

    public async Task<ServiceResult<FlightDto>> GetFlightAsync(Guid actorId, string flightCode, CancellationToken ct = default)
    {
        var actor = await LoadActorAsync(actorId, ct);
        if (actor is null)
            return ServiceResult<FlightDto>.Fail(ServiceError.Forbidden);
        var dto = OperationalCodes.IsFlightCode(flightCode)
            ? (await ProjectFlightsAsync(VisibleFlights(actor).Where(f => f.Code == flightCode), ct)).SingleOrDefault()
            : null;
        return dto is null ? ServiceResult<FlightDto>.Fail(ServiceError.NotFound) : ServiceResult<FlightDto>.Ok(dto);
    }

    public async Task<ServiceResult<FlightDto>> UpdateFlightAsync(Guid actorId, string flightCode, UpdateFlightCommand c, CancellationToken ct = default)
    {
        var (actor, flight, mission, fail) = await LoadFlightForWriteAsync(actorId, flightCode, ct);
        if (fail is not null)
            return fail;
        var (outsideKm, overrideReason, siteError) = SiteRadiusCheck(mission!, c.Site, c.SiteOverrideReason);
        var error = ValidateFlightName(c.Name) ?? ValidateNotes(c.Notes) ?? LocationRules.Validate(c.Site, "site") ?? siteError;
        if (error is not null)
            return ServiceResult<FlightDto>.Fail(ServiceError.Validation, error);
        if (!TryParseVersion(c.ExpectedVersion, out var expected))
            return ServiceResult<FlightDto>.Fail(ServiceError.Validation, "expectedVersion is required.");
        if (mission!.State != MissionState.Active || flight!.State == FlightState.Completed)
            return ServiceResult<FlightDto>.Fail(ServiceError.InvalidState, "Flight details are editable only while the flight is open and the mission is Active.");
        if (!expected.SequenceEqual(flight.RowVersion))
            return ServiceResult<FlightDto>.Stale(Version(flight.RowVersion));

        var now = Now();
        db.Entry(flight).Property(f => f.RowVersion).OriginalValue = expected;
        flight.Name = FlightName(c.Name); // PATCH replaces the details: omitting the name clears it, like notes
        flight.Notes = string.IsNullOrWhiteSpace(c.Notes) ? null : c.Notes.Trim();
        var siteChanged = c.Site is not null && ApplySite(flight, c.Site); // a missing site leaves it unchanged
        flight.UpdatedAtUtc = now;
        Audit(mission, flight.Id, "FLIGHT_UPDATED", actor!.Id, siteChanged ? "SITE_CHANGED" : null, now);
        if (siteChanged && overrideReason is not null)
            Audit(mission, flight.Id, SiteOverrideAction, actor.Id, overrideReason, now); // the recorded reason (append-only log)
        return await SaveVersionedAsync(flight, () => GetFlightDtoAsync(actor, flight.Id, ct), ct);
    }

    public async Task<ServiceResult<FlightDto>> TransitionFlightAsync(Guid actorId, string flightCode, TransitionCommand c, CancellationToken ct = default)
    {
        var (actor, flight, mission, fail) = await LoadFlightForWriteAsync(actorId, flightCode, ct);
        if (fail is not null)
            return fail;
        if (!Enum.TryParse<FlightState>(c.TargetState, true, out var target) || !Enum.IsDefined(target))
            return ServiceResult<FlightDto>.Fail(ServiceError.Validation, "Unknown target state.");
        if (c.Reason is { Length: > 400 })
            return ServiceResult<FlightDto>.Fail(ServiceError.Validation, "reason is limited to 400 characters.");
        if (!TryParseVersion(c.ExpectedVersion, out var expected))
            return ServiceResult<FlightDto>.Fail(ServiceError.Validation, "expectedVersion is required.");

        bool isOwner = mission!.CreatedByUserId == actor!.Id, hasReason = !string.IsNullOrWhiteSpace(c.Reason);
        var refused = Refuse<FlightDto>(LifecycleRules.Flight(flight!.State, target, isOwner, actor.IsSphi, hasReason, mission.State),
            $"{flight.State} -> {target} is not an available flight transition.");
        if (refused is not null)
            return refused;
        if (!expected.SequenceEqual(flight.RowVersion))
            return ServiceResult<FlightDto>.Stale(Version(flight.RowVersion));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockMissionChildrenAsync(mission.Id, ct);
        // D61 parent check, re-evaluated under the lock against the committed parent state.
        var parentState = await db.Missions.AsNoTracking().Where(m => m.Id == mission.Id).Select(m => m.State).SingleAsync(ct);
        if (LifecycleRules.Flight(flight.State, target, isOwner, actor.IsSphi, hasReason, parentState) != TransitionDecision.Allowed)
            return await RollbackAsync<FlightDto>(tx, ServiceError.InvalidState, "The parent mission must be Active.", ct);
        // Completion checklist: the evidence itself, not only the stored (derived) state, must be fully reviewed now.
        if (target == FlightState.Completed && !(await FlightEvidence.LoadAsync(db, [flight.Id], ct, ai.Value.ReviewConfidenceThreshold))[flight.Id].AllReviewed)
            return await RollbackAsync<FlightDto>(tx, ServiceError.InvalidState,
                "Not every AI finding of this flight has a definite human review (or a dispute is open). Reload the flight.", ct);

        var now = Now();
        var from = flight.State;
        db.Entry(flight).Property(f => f.RowVersion).OriginalValue = expected;
        flight.State = target;
        flight.StateChangedAtUtc = now;
        flight.UpdatedAtUtc = now;
        Audit(mission, flight.Id, "FLIGHT_STATE_CHANGED", actor.Id, Detail(from, target, c.Reason), now);
        var saved = await SaveVersionedAsync(flight, () => GetFlightDtoAsync(actor, flight.Id, ct), ct, tx);
        if (!saved.Succeeded || target == FlightState.Completed)
            return saved;
        // D61 reopen: a review or dispute recorded while the flight was Completed must count again.
        await progress.RecalculateAsync(flight.Id, actor.Id, ct);
        return ServiceResult<FlightDto>.Ok((await GetFlightDtoAsync(actor, flight.Id, ct))!);
    }

    // ---------------- Scope and loading ----------------

    // Scope rules live in OperationalScope so media and later modules apply exactly the same visibility.
    private Task<Actor?> LoadActorAsync(Guid userId, CancellationToken ct) => OperationalScope.LoadActorAsync(db, userId, ct);

    private IQueryable<Mission> Visible(Actor a) => OperationalScope.VisibleMissions(db, a);

    private IQueryable<Flight> VisibleFlights(Actor a) => OperationalScope.VisibleFlights(db, a);

    private async Task<(Actor?, Mission?, ServiceResult<MissionDto>?)> LoadMissionForWriteAsync(Guid actorId, string code, CancellationToken ct)
    {
        var actor = await LoadActorAsync(actorId, ct);
        if (actor is null)
            return (null, null, ServiceResult<MissionDto>.Fail(ServiceError.Forbidden));
        var mission = OperationalCodes.IsMissionCode(code) ? await Visible(actor).SingleOrDefaultAsync(m => m.Code == code, ct) : null;
        if (mission is null)
            return (actor, null, ServiceResult<MissionDto>.Fail(ServiceError.NotFound));
        // S06: a Viewer reads only. Editor writes; state changes stay Owner/SPHI through LifecycleRules.
        return OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, mission.Id, ct))
            ? (actor, mission, null)
            : (actor, null, ServiceResult<MissionDto>.Fail(ServiceError.Forbidden));
    }

    private async Task<(Actor?, Flight?, Mission?, ServiceResult<FlightDto>?)> LoadFlightForWriteAsync(Guid actorId, string code, CancellationToken ct)
    {
        var actor = await LoadActorAsync(actorId, ct);
        if (actor is null)
            return (null, null, null, ServiceResult<FlightDto>.Fail(ServiceError.Forbidden));
        var flight = OperationalCodes.IsFlightCode(code) ? await VisibleFlights(actor).SingleOrDefaultAsync(f => f.Code == code, ct) : null;
        if (flight is null)
            return (actor, null, null, ServiceResult<FlightDto>.Fail(ServiceError.NotFound));
        var mission = await db.Missions.SingleAsync(m => m.Id == flight.MissionId, ct);
        if (!OperationalScope.CanEdit(await OperationalScope.AccessAsync(db, actor, mission.Id, ct)))
            return (actor, null, null, ServiceResult<FlightDto>.Fail(ServiceError.Forbidden));
        return (actor, flight, mission, null);
    }

    private Task LockMissionChildrenAsync(Guid missionId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"UPDATE dbo.MissionFlightCounters SET LastFlightNo = LastFlightNo WHERE MissionId = {missionId}", ct);

    // ---------------- Projections ----------------

    private async Task<MissionDto?> GetMissionDtoAsync(Actor actor, Guid id, CancellationToken ct) =>
        (await ProjectMissionsAsync(actor, db.Missions.Where(m => m.Id == id), ct)).SingleOrDefault();

    private async Task<IReadOnlyList<MissionDto>> ProjectMissionsAsync(Actor actor, IQueryable<Mission> query, CancellationToken ct)
    {
        var rows = await (from m in query
                          join o in db.OrganizationUnits on m.OrganizationUnitId equals o.Id
                          join u in db.Users on m.CreatedByUserId equals u.Id
                          select new
                          {
                              m.Id, m.Code, m.Name, m.LocationName, m.MissionDate, m.Notes, m.State, UnitCode = o.Code,
                              Creator = u.PublicUid, m.CreatedByUserId, m.CreatedAtUtc, m.UpdatedAtUtc, m.StateChangedAtUtc,
                              FlightCount = db.Flights.Count(f => f.MissionId == m.Id), m.RowVersion,
                              m.LocationPlaceName, m.LocationAddress, m.LocationLat, m.LocationLon, m.LocationSource, m.LocationOsmRef, m.LocationDataVersion, m.InspectionRadiusM,
                              Grant = db.MissionShares.Where(s => s.MissionId == m.Id && s.UserId == actor.Id && s.RevokedAtUtc == null)
                                  .Select(s => (ShareGrant?)s.Grant).FirstOrDefault(),
                          }).AsNoTracking().ToListAsync(ct);
        return rows.Select(r => new MissionDto(r.Code, r.Name, r.LocationName, r.MissionDate, r.Notes, r.State.ToString(), r.UnitCode,
            r.Creator, r.CreatedByUserId == actor.Id, r.CreatedAtUtc, r.UpdatedAtUtc, r.StateChangedAtUtc, r.FlightCount,
            Version(r.RowVersion),
            actor.IsSphi ? "SUPERVISOR" : r.CreatedByUserId == actor.Id ? "OWNER" : r.Grant == ShareGrant.Editor ? "EDITOR" : "VIEWER",
            Dto(r.LocationPlaceName, r.LocationAddress, r.LocationLat, r.LocationLon, r.LocationSource, r.LocationOsmRef, r.LocationDataVersion), r.InspectionRadiusM)).ToList();
    }

    private async Task<FlightDto?> GetFlightDtoAsync(Actor actor, Guid id, CancellationToken ct) =>
        (await ProjectFlightsAsync(VisibleFlights(actor).Where(f => f.Id == id), ct)).SingleOrDefault();

    private async Task<IReadOnlyList<FlightDto>> ProjectFlightsAsync(IQueryable<Flight> query, CancellationToken ct)
    {
        var rows = await (from f in query
                          join m in db.Missions on f.MissionId equals m.Id
                          join u in db.Users on f.CreatedByUserId equals u.Id
                          select new
                          {
                              f.Code, MissionCode = m.Code, f.FlightNo, f.Name, f.State, f.Notes, f.CapturedAtUtc, Creator = u.PublicUid,
                              f.CreatedAtUtc, f.UpdatedAtUtc, f.StateChangedAtUtc, f.RowVersion,
                              f.SiteName, f.SiteAddress, f.SiteLat, f.SiteLon, f.SiteSource, f.SiteOsmRef,
                              f.Id, m.LocationLat, m.LocationLon, m.InspectionRadiusM,
                          }).AsNoTracking().ToListAsync(ct);
        var outside = rows.Select(r => (r.Id, Km: OutsideKm(r.LocationLat, r.LocationLon, r.InspectionRadiusM, r.SiteLat, r.SiteLon))).Where(x => x.Km is not null)
            .ToDictionary(x => x.Id, x => x.Km);
        var ids = outside.Keys.ToList();
        // Every save beyond the radius records a new reason, so the newest one belongs to the current site.
        var reasons = ids.Count == 0 ? [] : (await db.OperationalAuditEvents.AsNoTracking()
                .Where(e => e.Action == SiteOverrideAction && e.FlightId != null && ids.Contains(e.FlightId.Value))
                .Select(e => new { FlightId = e.FlightId!.Value, e.Id, e.Detail }).ToListAsync(ct))
            .GroupBy(e => e.FlightId).ToDictionary(g => g.Key, g => g.MaxBy(e => e.Id)!.Detail);
        return rows.Select(r => new FlightDto(r.Code, r.MissionCode, r.FlightNo, r.Name, r.State.ToString(), r.Notes, r.CapturedAtUtc,
            r.Creator, r.CreatedAtUtc, r.UpdatedAtUtc, r.StateChangedAtUtc, Version(r.RowVersion),
            Dto(r.SiteName, r.SiteAddress, r.SiteLat, r.SiteLon, r.SiteSource, r.SiteOsmRef, null),
            outside.GetValueOrDefault(r.Id), outside.ContainsKey(r.Id) ? reasons.GetValueOrDefault(r.Id) : null)).ToList();
    }

    // ---------------- Location (migration #9 / D1; never drone GPS) ----------------

    private static string LocationKey(LocationInput l) =>
        string.Join(';', l.Lat, l.Lon, l.Source, l.OsmRef, l.PlaceName?.Trim(), l.Address?.Trim(), l.DataVersion?.Trim());

    private static (string?, string?, decimal?, decimal?, string?, string?, string?) Stored(LocationInput l) =>
        LocationRules.HasPoint(l)
            ? (Trimmed(l.PlaceName), Trimmed(l.Address), Math.Round(l.Lat!.Value, 6), Math.Round(l.Lon!.Value, 6), l.Source, l.OsmRef, Trimmed(l.DataVersion))
            : (null, null, null, null, null, null, null); // no coordinates clears the location

    /// <summary>Stores the input on the mission; true when anything changed (for the audit detail).</summary>
    private static bool ApplyLocation(Mission m, LocationInput l)
    {
        var next = Stored(l);
        var before = (m.LocationPlaceName, m.LocationAddress, m.LocationLat, m.LocationLon, m.LocationSource, m.LocationOsmRef, m.LocationDataVersion);
        (m.LocationPlaceName, m.LocationAddress, m.LocationLat, m.LocationLon, m.LocationSource, m.LocationOsmRef, m.LocationDataVersion) = next;
        return before != next;
    }

    private static bool ApplySite(Flight f, LocationInput l)
    {
        var (name, address, lat, lon, source, osmRef, _) = Stored(l);
        var before = (f.SiteName, f.SiteAddress, f.SiteLat, f.SiteLon, f.SiteSource, f.SiteOsmRef);
        (f.SiteName, f.SiteAddress, f.SiteLat, f.SiteLon, f.SiteSource, f.SiteOsmRef) = (name, address, lat, lon, source, osmRef);
        return before != (name, address, lat, lon, source, osmRef);
    }

    /// <summary>Audit action that records why a flight site beyond the warning radius was kept; Detail = the reason only.</summary>
    internal const string SiteOverrideAction = "FLIGHT_SITE_OUTSIDE_RADIUS";

    /// <summary>R11: the mission's inspection radius when set, else the configured warning radius (pre-#13 default).</summary>
    private double RadiusKm(int? inspectionRadiusM) => inspectionRadiusM is { } m ? m / 1000.0 : locationOptions.Value.FlightSiteWarningRadiusKm;

    // 3 decimals so a 50 m step stays visible in km.
    private double? OutsideKm(decimal? mLat, decimal? mLon, int? radiusM, decimal? lat, decimal? lon) =>
        mLat is { } a && mLon is { } b && lat is { } c && lon is { } d && LocationRules.DistanceKm(a, b, c, d) is var km && km > RadiusKm(radiusM) ? Math.Round(km, 3) : null;

    /// <summary>
    /// Configurable warning (Abi): with both points known, a flight site beyond the radius of the mission location is saved only
    /// with a recorded reason (3-500 characters). Returns the distance when outside, the reason to record, or the error to show.
    /// </summary>
    private (double? OutsideKm, string? Reason, string? Error) SiteRadiusCheck(Mission m, LocationInput? site, string? reason)
    {
        var km = site is null ? null : OutsideKm(m.LocationLat, m.LocationLon, m.InspectionRadiusM, site.Lat, site.Lon);
        if (km is null)
            return (null, null, null); // inside the radius (or no point to compare): any reason given is not needed and not recorded
        var r = reason?.Trim();
        if (string.IsNullOrEmpty(r))
            return (km, null, $"site: the flight site is {km:0.0##} km from the mission location, beyond the {RadiusKm(m.InspectionRadiusM):0.0##} km " +
                              (m.InspectionRadiusM is null ? "warning radius. " : "inspection radius. ") +
                              "If this is correct, save it again with a reason (siteOverrideReason) (SITE_OUTSIDE_MISSION_AREA).");
        if (r.Length is < LocationRules.MinOverrideReason or > LocationRules.MaxOverrideReason)
            return (km, null, $"siteOverrideReason must be {LocationRules.MinOverrideReason} to {LocationRules.MaxOverrideReason} characters.");
        return (km, r, null);
    }

    private static LocationDto? Dto(string? name, string? address, decimal? lat, decimal? lon, string? source, string? osmRef, string? dataVersion) =>
        lat is { } la && lon is { } lo ? new LocationDto(name, address, la, lo, source ?? "", osmRef, dataVersion) : null;

    private static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ---------------- Persistence helpers ----------------

    private async Task<ServiceResult<T>> SaveVersionedAsync<T>(object entity, Func<Task<T?>> reload, CancellationToken ct, IDbContextTransaction? tx = null)
        where T : class
    {
        try
        {
            await db.SaveChangesAsync(ct);
            if (tx is not null)
                await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            if (tx is not null)
                await tx.RollbackAsync(ct);
            var entry = db.Entry(entity);
            await entry.ReloadAsync(ct);
            db.ChangeTracker.Clear();
            var current = entry.Property("RowVersion").CurrentValue as byte[];
            return current is null ? ServiceResult<T>.Fail(ServiceError.NotFound) : ServiceResult<T>.Stale(Version(current));
        }
        var value = await reload();
        return value is null ? ServiceResult<T>.Fail(ServiceError.NotFound) : ServiceResult<T>.Ok(value);
    }

    private async Task<ServiceResult<Created<T>>?> ReplayAsync<T>(Actor actor, string operation, string? key, byte[] hash,
        Func<Guid, Task<T?>> load, CancellationToken ct) where T : class
    {
        if (key is null)
            return null;
        var receipt = await db.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(r => r.ActorUserId == actor.Id && r.Operation == operation && r.Key == key, ct);
        if (receipt is null)
            return null;
        if (!receipt.RequestHash.SequenceEqual(hash))
            return ServiceResult<Created<T>>.Fail(ServiceError.IdempotencyConflict, "This Idempotency-Key was already used with a different request.");
        var value = await load(receipt.ResourceId);
        return value is null
            ? ServiceResult<Created<T>>.Fail(ServiceError.NotFound)
            : ServiceResult<Created<T>>.Ok(new Created<T>(value, true));
    }

    private void AddReceipt(Actor actor, string operation, string? key, byte[] hash, Guid resourceId, DateTime now)
    {
        if (key is null)
            return;
        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            ActorUserId = actor.Id, Operation = operation, Key = key, RequestHash = hash, ResourceId = resourceId, CreatedAtUtc = now,
        });
    }

    private void Audit(Mission mission, Guid? flightId, string action, Guid actorId, string? detail, DateTime now) =>
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = mission.OrganizationUnitId, MissionId = mission.Id, FlightId = flightId,
            Action = action, ActorUserId = actorId, Detail = detail, OccurredAtUtc = now,
        });

    private static async Task<ServiceResult<T>> RollbackAsync<T>(IDbContextTransaction tx, ServiceError error, string detail, CancellationToken ct)
    {
        await tx.RollbackAsync(ct);
        return ServiceResult<T>.Fail(error, detail);
    }

    private static ServiceResult<T>? Refuse<T>(TransitionDecision decision, string invalidDetail) => decision switch
    {
        TransitionDecision.Allowed => null,
        TransitionDecision.Forbidden => ServiceResult<T>.Fail(ServiceError.Forbidden),
        TransitionDecision.ReasonRequired => ServiceResult<T>.Fail(ServiceError.Validation, "A reason is required for this transition."),
        _ => ServiceResult<T>.Fail(ServiceError.InvalidState, invalidDetail),
    };

    // ---------------- Validation ----------------

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;

    /// <summary>A new mission may not start in the past (today allowed); edits keep the historical range so old missions stay editable.</summary>
    private string? ValidateMissionFields(string? name, string? location, DateOnly? date, string? notes, bool isNew)
    {
        if (string.IsNullOrWhiteSpace(name) || NormalizeName(name).Length > 200)
            return "name is required (max 200 characters).";
        if (string.IsNullOrWhiteSpace(location) || location.Trim().Length > 200)
            return "locationName is required (max 200 characters).";
        var maxDate = DateOnly.FromDateTime(Now()).AddYears(1);
        var minDate = isNew ? SriLankaToday() : MinMissionDate;
        if (date is null || date < minDate || date > maxDate)
            return isNew
                ? $"missionDate is required and must be today or later (Sri Lanka date {minDate:yyyy-MM-dd}), up to {maxDate:yyyy-MM-dd}."
                : $"missionDate is required and must be between {MinMissionDate:yyyy-MM-dd} and {maxDate:yyyy-MM-dd}.";
        return ValidateNotes(notes);
    }

    // Sri Lanka has been on UTC+05:30 all year, without daylight saving, since 2006.
    private DateOnly SriLankaToday() => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromMinutes(330)).DateTime);

    /// <summary>Trimmed, with runs of spaces, tabs or newlines collapsed to one space.</summary>
    private static string NormalizeName(string name) => Whitespace().Replace(name.Trim(), " ");

    /// <summary>Mission names are unique across the whole system: every unit and state, archived included, ignoring case.</summary>
    // shortcut: check-then-insert can race when two people create the same name at the same instant, and legacy names keep
    // their inner double spaces; add a unique index on a normalised name column once the legacy duplicates are resolved.
    private Task<bool> NameTakenAsync(string name, Guid? exceptId, CancellationToken ct)
    {
        var key = name.ToLowerInvariant();
        var missions = exceptId is { } id ? db.Missions.Where(m => m.Id != id) : db.Missions;
        return missions.AnyAsync(m => m.Name.ToLower() == key, ct);
    }

    private static string NameTakenMessage(string name) => $"A mission named \"{name}\" already exists. Choose a different name.";

    private static string? ValidateFlightName(string? name) => name is not null && name.Trim().Length > 100 ? "name is limited to 100 characters." : null;

    private static string? FlightName(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    private static string? ValidateNotes(string? notes) => notes is { Length: > 2000 } ? "notes is limited to 2000 characters." : null;

    private static string? ValidateKey(string? key) =>
        key is null || KeyPattern().IsMatch(key) ? null : "Idempotency-Key must be 8-64 characters of A-Z, a-z, 0-9, '-' or '_'.";

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static byte[] RequestHash(params string[] parts) => SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', parts)));

    private static string Detail<TState>(TState from, TState to, string? reason) where TState : struct, Enum
    {
        var text = $"{from}->{to}";
        if (!string.IsNullOrWhiteSpace(reason))
            text += $"; reason: {reason.Trim()}";
        return text.Length > 600 ? text[..600] : text;
    }

    private static string Version(byte[] rowVersion) => Convert.ToBase64String(rowVersion);

    private static bool TryParseVersion(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            bytes = Convert.FromBase64String(value);
            return bytes.Length == 8;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
