namespace AeroGuard.Models.Entities;

/// <summary>One login session family (D48: at most one active session per user).</summary>
public class AuthSession
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime AbsoluteExpiresAtUtc { get; set; }
    public DateTime LastRefreshedAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevocationReason { get; set; }

    /// <summary>User security stamp at login; any later change (role, password, disable) invalidates the session.</summary>
    public required string SecurityStamp { get; set; }

    public byte[] RowVersion { get; set; } = [];
}
