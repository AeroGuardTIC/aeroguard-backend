using AeroGuard.Business.Common;

namespace AeroGuard.Business.Accounts;

public record CreateSphiCommand(string FullName, string Email, string OrganizationUnitCode);

public record CreatePhiCommand(string FullName, string? Email);

public record PromoteCommand(string PublicUid, string Reason);

/// <summary>TemporaryPassword is shown once in the originating response only (D57); it is never stored in plain text.</summary>
public record CreatedAccount(Guid Id, string PublicUid, string RoleKey, string TemporaryPassword);

public record AccountSummary(string PublicUid, string FullName, string RoleKey, string AccountStatus, string? OrganizationUnitCode);

public interface IAccountService
{
    /// <summary>SUPER_ADMIN only.</summary>
    Task<ServiceResult<CreatedAccount>> CreateSphiAsync(Guid actorId, CreateSphiCommand command, CancellationToken ct = default);

    /// <summary>SPH only; the new PHI joins the actor's own organization unit.</summary>
    Task<ServiceResult<CreatedAccount>> CreatePhiAsync(Guid actorId, CreatePhiCommand command, CancellationToken ct = default);

    /// <summary>SUPER_ADMIN only. Keeps Id and PublicUid, records history, revokes sessions.</summary>
    Task<ServiceResult<AccountSummary>> PromoteToSphiAsync(Guid actorId, PromoteCommand command, CancellationToken ct = default);

    Task<ServiceResult<AccountSummary>> GetAsync(Guid actorId, string publicUid, CancellationToken ct = default);
}
