using AeroGuard.Business.Common;

namespace AeroGuard.Business.Accounts;

public record CreateSphiCommand(string FullName, string Email, string OrganizationUnitCode);

public record CreatePhiCommand(string FullName, string? Email);

public record PromoteCommand(string PublicUid, string Reason);

/// <summary>TemporaryPassword is shown once in the originating response only (D57); it is never stored in plain text.</summary>
public record CreatedAccount(Guid Id, string PublicUid, string RoleKey, string TemporaryPassword);

public record AccountSummary(string PublicUid, string FullName, string RoleKey, string AccountStatus, string? OrganizationUnitCode);

/// <summary>R7: an organization unit as offered to the Super Admin's SPHI form (code and name only).</summary>
public record OrgUnitDto(string Code, string Name);

/// <summary>Account-only directory row (S06 §06.2). Status PENDING = active but the temporary password is not yet replaced.</summary>
public record AccountRowDto(string Uid, string Name, string? Email, string RoleKey, string Status, DateTime? LastLoginUtc, string? Unit);

/// <summary>Account-security audit row for Super Admin. Detail is already redacted at write time (never a secret).</summary>
/// <remarks>F10 (M16): ActorKind/InitiatedByUid/ProcessName/MaintainerRef/ApprovalRef and Changes are null/empty on older rows.</remarks>
public record AccountAuditDto(DateTime OccurredAtUtc, string? ActorUid, string? TargetUid, string EventType, string? Detail,
    string? ActorKind = null, string? InitiatedByUid = null, string? ProcessName = null, string? MaintainerRef = null,
    string? ApprovalRef = null, IReadOnlyList<AuditFieldChangeDto>? Changes = null);

/// <summary>A changed field as stored: SAFE values verbatim, MASKED e-mail addresses, LONG_TEXT cut. Never a secret.</summary>
public record AuditFieldChangeDto(string Field, string? OldValue, string? NewValue, string ValuePolicy);

public interface IAccountService
{
    /// <summary>SUPER_ADMIN only.</summary>
    Task<ServiceResult<CreatedAccount>> CreateSphiAsync(Guid actorId, CreateSphiCommand command, CancellationToken ct = default);

    /// <summary>SPH only; the new PHI joins the actor's own organization unit.</summary>
    Task<ServiceResult<CreatedAccount>> CreatePhiAsync(Guid actorId, CreatePhiCommand command, CancellationToken ct = default);

    /// <summary>SUPER_ADMIN only. Keeps Id and PublicUid, records history, revokes sessions.</summary>
    Task<ServiceResult<AccountSummary>> PromoteToSphiAsync(Guid actorId, PromoteCommand command, CancellationToken ct = default);

    Task<ServiceResult<AccountSummary>> GetAsync(Guid actorId, string publicUid, CancellationToken ct = default);

    /// <summary>R7: SUPER_ADMIN only. Every organization unit, ordered by code, for choosing the new SPHI's unit.</summary>
    Task<ServiceResult<IReadOnlyList<OrgUnitDto>>> ListOrganizationUnitsAsync(Guid actorId, CancellationToken ct = default);

    /// <summary>SUPER_ADMIN: every account. SPH: the PHIs of its own unit. PHI: forbidden.</summary>
    Task<ServiceResult<IReadOnlyList<AccountRowDto>>> ListAsync(Guid actorId, CancellationToken ct = default);

    /// <summary>S06 D21/D22: SA for PHI/SPH (SPH disable HELD), SPH for its unit's PHIs. Disabling revokes every session.</summary>
    Task<ServiceResult<AccountRowDto>> SetStatusAsync(Guid actorId, string publicUid, string? status, string? reason, CancellationToken ct = default);

    /// <summary>Assisted recovery (Abi 9 Dec, Decision 3; F-plan #3): after the officer has verified the person by phone or in
    /// person, a new one-time temporary password (shown once), sessions revoked, password-change popup on next sign-in.
    /// The verification method and the request reference are mandatory and audited with the acting officer.</summary>
    Task<ServiceResult<CreatedAccount>> ResetAsync(Guid actorId, string publicUid, string? verificationMethod, string? reference, CancellationToken ct = default);

    /// <summary>SUPER_ADMIN only: account-security events, newest first. Never operational mission data.</summary>
    Task<ServiceResult<IReadOnlyList<AccountAuditDto>>> AuditAsync(Guid actorId, CancellationToken ct = default);

    /// <summary>D22/D16/D24: a supervising SPHI of the PHI's current unit moves it to another unit with an active SPHI.</summary>
    Task<ServiceResult<AccountRowDto>> TransferPhiAsync(Guid actorId, string publicUid, string? unitCode, string? reason, CancellationToken ct = default);

    /// <summary>F-plan #8: officer-assisted correction of a still-unverified address (identity check recorded; never verifies).</summary>
    Task<ServiceResult<AccountRowDto>> CorrectEmailAsync(Guid actorId, string publicUid, string? email,
        string? verificationMethod, string? reference, CancellationToken ct = default);
}
