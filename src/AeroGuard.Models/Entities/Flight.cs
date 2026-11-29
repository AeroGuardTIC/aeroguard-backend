using AeroGuard.Models.Enums;

namespace AeroGuard.Models.Entities;

/// <summary>
/// Flight attempt under exactly one mission. CapturedAtUtc is filled only from real capture evidence
/// (never fabricated); drone/operator/telemetry references await an approved contract.
/// </summary>
public class Flight
{
    public Guid Id { get; set; }
    public Guid MissionId { get; set; }
    public int FlightNo { get; set; }
    public required string Code { get; set; }
    /// <summary>Optional display name (max 100). Not unique: several flights may share one name; Code stays the identity.</summary>
    public string? Name { get; set; }
    public FlightState State { get; set; }
    public string? Notes { get; set; }
    // Migration #9 / D1: the flight site the operator chose or pinned (never drone GPS). All null = no site recorded.
    public string? SiteName { get; set; }
    public string? SiteAddress { get; set; }
    public decimal? SiteLat { get; set; }
    public decimal? SiteLon { get; set; }
    public string? SiteSource { get; set; }
    public string? SiteOsmRef { get; set; }
    public DateTime? CapturedAtUtc { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime StateChangedAtUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];
}
