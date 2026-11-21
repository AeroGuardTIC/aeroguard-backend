using AeroGuard.Models.Enums;

namespace AeroGuard.Models.Entities;

/// <summary>
/// S06 §06.3 mission grant to a same-unit PHI. A change of grant revokes the row and adds a new one, so history stays.
/// Access is always checked against the CURRENT row (RevokedAtUtc null) and the grantee's current unit.
/// </summary>
public class MissionShare
{
    public Guid Id { get; set; }
    public Guid MissionId { get; set; }
    public Guid UserId { get; set; }
    public ShareGrant Grant { get; set; }
    public Guid GrantedByUserId { get; set; }
    public DateTime GrantedAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public Guid? RevokedByUserId { get; set; }
}

/// <summary>
/// In-app notification for ONE recipient (D49, B1N). Read access re-checks the mission's current visibility, so a revoked
/// grantee never sees the event. No e-mail delivery exists yet (D54).
/// </summary>
public class Notification
{
    public Guid Id { get; set; }
    public Guid RecipientUserId { get; set; }
    public required string Category { get; set; }
    public required string Text { get; set; }
    public required string Link { get; set; }
    public Guid? MissionId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ReadAtUtc { get; set; }
}
