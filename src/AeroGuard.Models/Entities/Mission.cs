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
