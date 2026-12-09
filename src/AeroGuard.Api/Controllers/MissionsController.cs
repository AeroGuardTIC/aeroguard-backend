using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Missions;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Controllers;

public record MissionRequest(string? Name, string? LocationName, DateOnly? MissionDate, string? Notes, string? ExpectedVersion, LocationInput? Location = null, int? InspectionRadiusM = null);
public record TransitionRequest(string? TargetState, string? Reason, string? ExpectedVersion);
public record FlightRequest(string? Name, string? Notes, string? ExpectedVersion, LocationInput? Site = null, string? SiteOverrideReason = null);

/// <summary>Operational endpoints: SPH and PHI only. SUPER_ADMIN is account-only and receives 403.</summary>
[ApiController]
[Route("api/v1/missions")]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class MissionsController(IMissionService missions) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create(MissionRequest request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken ct)
    {
        var result = await missions.CreateAsync(User.GetUserId(),
            new CreateMissionCommand(request.Name, request.LocationName, request.MissionDate, request.Notes, idempotencyKey, request.Location, request.InspectionRadiusM), ct);
        if (!result.Succeeded)
            return ApiProblems.From(result);
        var (mission, replayed) = (result.Value!.Value, result.Value.Replayed);
        return replayed ? Ok(mission) : CreatedAtAction(nameof(Get), new { code = mission.Code }, mission);
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? state, [FromQuery] string? search,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var result = await missions.ListAsync(User.GetUserId(), new MissionQuery(state, search, page, pageSize), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("{code}")]
    public async Task<IActionResult> Get(string code, CancellationToken ct)
    {
        var result = await missions.GetAsync(User.GetUserId(), code, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPatch("{code}")]
    public async Task<IActionResult> Update(string code, MissionRequest request, CancellationToken ct)
    {
        var result = await missions.UpdateAsync(User.GetUserId(), code,
            new UpdateMissionCommand(request.Name, request.LocationName, request.MissionDate, request.Notes, request.ExpectedVersion, request.Location, request.InspectionRadiusM), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPost("{code}/transitions")]
    public async Task<IActionResult> Transition(string code, TransitionRequest request, CancellationToken ct)
    {
        var result = await missions.TransitionAsync(User.GetUserId(), code,
            new TransitionCommand(request.TargetState, request.Reason, request.ExpectedVersion), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPost("{code}/flights")]
    public async Task<IActionResult> CreateFlight(string code, FlightRequest request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken ct)
    {
        var result = await missions.CreateFlightAsync(User.GetUserId(), code, new CreateFlightCommand(request.Name, request.Notes, idempotencyKey, request.Site, request.SiteOverrideReason), ct);
        if (!result.Succeeded)
            return ApiProblems.From(result);
        var (flight, replayed) = (result.Value!.Value, result.Value.Replayed);
        return replayed ? Ok(flight) : CreatedAtAction(nameof(FlightsController.Get), "Flights", new { code = flight.Code }, flight);
    }

    [HttpGet("{code}/flights")]
    public async Task<IActionResult> ListFlights(string code, CancellationToken ct)
    {
        var result = await missions.ListFlightsAsync(User.GetUserId(), code, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }
}

[ApiController]
[Route("api/v1/flights")]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class FlightsController(IMissionService missions) : ControllerBase
{
    [HttpGet("{code}")]
    public async Task<IActionResult> Get(string code, CancellationToken ct)
    {
        var result = await missions.GetFlightAsync(User.GetUserId(), code, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPatch("{code}")]
    public async Task<IActionResult> Update(string code, FlightRequest request, CancellationToken ct)
    {
        var result = await missions.UpdateFlightAsync(User.GetUserId(), code, new UpdateFlightCommand(request.Name, request.Notes, request.ExpectedVersion, request.Site, request.SiteOverrideReason), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPost("{code}/transitions")]
    public async Task<IActionResult> Transition(string code, TransitionRequest request, CancellationToken ct)
    {
        var result = await missions.TransitionFlightAsync(User.GetUserId(), code,
            new TransitionCommand(request.TargetState, request.Reason, request.ExpectedVersion), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }
}
