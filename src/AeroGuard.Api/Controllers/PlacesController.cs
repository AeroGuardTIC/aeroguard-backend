using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Places;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace AeroGuard.Api.Controllers;

/// <summary>
/// Location search and the offline basemap for mission/flight forms. PROTOTYPE (Abi, 25 Nov): routes are PROPOSED.
/// PHI and SPHI only; SUPER_ADMIN is account-only and gets 403.
/// </summary>
[ApiController]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class PlacesController(IPlaceSearch places, IOptions<MapTilesOptions> map) : ControllerBase
{
    /// <summary>Suggestions while typing: q (2-100 chars), optional lat+lon to rank nearby places first.</summary>
    [HttpGet("api/v1/places/search")]
    [EnableRateLimiting(RateLimitPolicies.Places)]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] double? lat, [FromQuery] double? lon, CancellationToken ct)
    {
        var result = await places.SearchAsync(q, lat, lon, ct);
        if (!result.Succeeded)
            return ApiProblems.From(result);
        Response.Headers.CacheControl = "private, max-age=300";
        return Ok(result.Value);
    }

    /// <summary>The nearest named place for a map pin.</summary>
    [HttpGet("api/v1/places/reverse")]
    [EnableRateLimiting(RateLimitPolicies.Places)]
    public async Task<IActionResult> Reverse([FromQuery] double? lat, [FromQuery] double? lon, CancellationToken ct)
    {
        var result = await places.ReverseAsync(lat, lon, ct);
        if (!result.Succeeded)
            return ApiProblems.From(result);
        Response.Headers.CacheControl = "private, max-age=300";
        return Ok(result.Value);
    }

    /// <summary>
    /// Sri Lanka basemap as one PMTiles file (OpenStreetMap data via Protomaps), read by the map with HTTP range requests.
    /// Served by AeroGuard itself, so maps work without internet access and no third-party tile server sees user locations.
    /// </summary>
    [HttpGet("api/v1/map/basemap.pmtiles")]
    public IActionResult Basemap()
    {
        var path = map.Value.PmtilesPath;
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
            return ApiProblems.Create(StatusCodes.Status503ServiceUnavailable, "SERVICE_UNAVAILABLE", "Service unavailable", "The offline map is not installed.");
        Response.Headers.CacheControl = "private, max-age=86400";
        return PhysicalFile(path, "application/vnd.pmtiles", enableRangeProcessing: true);
    }
}

public sealed class MapTilesOptions
{
    public const string Section = "MapTiles";

    /// <summary>Absolute path of the Sri Lanka .pmtiles extract. Empty: maps show "offline map not installed".</summary>
    public string? PmtilesPath { get; set; }
}
