namespace AeroGuard.Models.Entities;

/// <summary>Append-only history of role changes (e.g. PHI → SPH promotion). Identity (Id, PublicUid) never changes.</summary>
public class RoleChangeRecord
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public required string FromRoleKey { get; set; }
    public required string ToRoleKey { get; set; }
    public Guid ChangedByUserId { get; set; }
    public required string Reason { get; set; }
    public DateTime ChangedAtUtc { get; set; }
}
