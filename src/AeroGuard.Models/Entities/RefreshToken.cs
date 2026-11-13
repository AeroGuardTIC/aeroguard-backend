namespace AeroGuard.Models.Entities;

/// <summary>
/// One row per issued refresh token (CP-01 per-token ledger). Only the SHA-256 hash is stored.
/// Reuse of a consumed token is replay evidence and revokes the whole session.
/// </summary>
public class RefreshToken
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public required byte[] TokenHash { get; set; }
    public DateTime IssuedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public Guid? ReplacedByTokenId { get; set; }
}
