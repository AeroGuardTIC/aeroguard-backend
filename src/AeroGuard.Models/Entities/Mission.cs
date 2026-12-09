using AeroGuard.Models.Enums;

namespace AeroGuard.Models.Entities;

/// <summary>
/// Operational mission. Code, creator and original organization unit are immutable (D25/D26, D16/D59 custody).
/// </summary>
public class Mission
{
    public Guid Id { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public required string LocationName { get; set; }
    // Migration #9 / D1: the chosen or pinned place (never drone GPS). All null = "Location unavailable".
    public string? LocationPlaceName { get; set; }
    public string? LocationAddress { get; set; }
    public decimal? LocationLat { get; set; }
    public decimal? LocationLon { get; set; }
    public string? LocationSource { get; set; }
    public string? LocationOsmRef { get; set; }
    public string? LocationDataVersion { get; set; }
    // Migration #13 / R11 (DEC-A2): inspection radius around the mission location, 50-5000 m in 50 m steps; null = not set.
    public int? InspectionRadiusM { get; set; }
    public DateOnly MissionDate { get; set; }
    public string? Notes { get; set; }
    public MissionState State { get; set; }
    public Guid OrganizationUnitId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime StateChangedAtUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>Per-mission flight number allocator and child-mutation lock (no MAX()+1 race).</summary>
public class MissionFlightCounter
{
    public Guid MissionId { get; set; }
    public int LastFlightNo { get; set; }
}
