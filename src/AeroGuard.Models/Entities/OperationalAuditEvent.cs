namespace AeroGuard.Models.Entities;

/// <summary>
/// Append-only mission operational audit (D47). Written in the same transaction as the change.
/// Contains no account/security events. The read endpoint is HELD (CR-AUDIT-01).
/// </summary>
public class OperationalAuditEvent
{
    public long Id { get; set; }
    public Guid OrganizationUnitId { get; set; }
    public Guid MissionId { get; set; }
    public Guid? FlightId { get; set; }
    public required string Action { get; set; }
    public Guid ActorUserId { get; set; }
    public string? Detail { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}

/// <summary>Idempotency receipt: same actor + operation + key replays the original result.</summary>
public class IdempotencyRecord
{
    public long Id { get; set; }
    public Guid ActorUserId { get; set; }
    public required string Operation { get; set; }
    public required string Key { get; set; }
    public required byte[] RequestHash { get; set; }
    public Guid ResourceId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
