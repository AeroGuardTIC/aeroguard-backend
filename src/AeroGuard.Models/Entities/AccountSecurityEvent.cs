namespace AeroGuard.Models.Entities;

/// <summary>Append-only account/security audit (separate from mission operational audit).</summary>
public class AccountSecurityEvent
{
    public long Id { get; set; }
    public Guid? UserId { get; set; }
    public required string EventType { get; set; }
    public DateTime OccurredAtUtc { get; set; }
    public Guid? ActorUserId { get; set; }

    /// <summary>Redacted detail only. Never a password, token, temporary secret or raw failed identifier.</summary>
    public string? Detail { get; set; }
}
