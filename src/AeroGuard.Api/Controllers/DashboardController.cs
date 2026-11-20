using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Dashboard;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Controllers;

/// <summary>D65 operational dashboard (SPH and PHI). SUPER_ADMIN is account-only and gets 403. Route is PROPOSED.</summary>
[ApiController]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class DashboardController(IDashboardService dashboard) : ControllerBase
{
    [HttpGet("api/v1/dashboard")]
    public async Task<IActionResult> Get([FromQuery] DateOnly? from, [FromQuery] DateOnly? to,
        [FromQuery] string? missionCode, [FromQuery] string? missionName, CancellationToken ct)
    {
        var result = await dashboard.GetAsync(User.GetUserId(), new DashboardQuery(from, to, missionCode, missionName), ct);
        Response.Headers.CacheControl = "private, no-store";
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }
}
