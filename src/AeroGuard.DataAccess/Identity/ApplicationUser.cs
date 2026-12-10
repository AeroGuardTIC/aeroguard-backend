using AeroGuard.Models.Enums;
using Microsoft.AspNetCore.Identity;

namespace AeroGuard.DataAccess.Identity;

/// <summary>
/// Single account table for SUPER_ADMIN, SPH and PHI. Id (GUID) and PublicUid are permanent:
/// role changes (e.g. promotion) never create a new account.
/// </summary>
public class ApplicationUser : IdentityUser<Guid>
{
    public string PublicUid { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public AccountStatus AccountStatus { get; set; } = AccountStatus.Active;
    public Guid? OrganizationUnitId { get; set; }

    /// <summary>True until the one-time temporary secret is exchanged via first-login (D57).</summary>
    public bool MustChangePassword { get; set; }
    public DateTime? TemporaryPasswordExpiresAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// F4 (M16): a requested new address waiting for its confirmation link. Never used for sign-in, password reset or
    /// recovery; it replaces Email only when the link sent to it is redeemed.
    /// </summary>
    public string? PendingEmail { get; set; }
    public string? PendingNormalizedEmail { get; set; }
    public DateTime? PendingEmailRequestedAtUtc { get; set; }
}
