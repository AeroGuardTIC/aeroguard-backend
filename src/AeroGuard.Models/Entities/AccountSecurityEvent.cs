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

    // ---- F10 attribution (M16). Null on rows written before migration 16. ----

    /// <summary>USER, SYSTEM, MAINTAINER or ANONYMOUS (see <see cref="AuditActorKinds"/>).</summary>
    public string? ActorKind { get; set; }
    /// <summary>The signed-in account that started the action (the officer, or the account itself for self-service).</summary>
    public Guid? InitiatedByUserId { get; set; }
    /// <summary>Background process or console command name for SYSTEM / MAINTAINER actions.</summary>
    public string? ProcessName { get; set; }
    /// <summary>MAINTAINER only: the named operator (never a credential).</summary>
    public string? MaintainerRef { get; set; }
    /// <summary>MAINTAINER only: the written approval reference.</summary>
    public string? ApprovalRef { get; set; }

    public List<AuditFieldChange> FieldChanges { get; set; } = [];
}

public static class AuditActorKinds
{
    public const string User = "USER";
    public const string System = "SYSTEM";
    public const string Maintainer = "MAINTAINER";
    public const string Anonymous = "ANONYMOUS";
}
