using System.ComponentModel.DataAnnotations;
using AeroGuard.Business.Accounts;
using AeroGuard.Business.Common;
using AeroGuard.Business.Security;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Identity;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using AeroGuard.Models.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

public class AccountService(
    AeroGuardDbContext db,
    UserManager<ApplicationUser> users,
    AuthService auth,
    TimeProvider clock) : IAccountService
{
    private static readonly TimeSpan TemporaryPasswordLifetime = TimeSpan.FromHours(72);

    public async Task<ServiceResult<CreatedAccount>> CreateSphiAsync(Guid actorId, CreateSphiCommand command, CancellationToken ct = default)
    {
        var actor = await ActiveActorAsync(actorId);
        if (actor is null || !await users.IsInRoleAsync(actor, RoleKeys.SuperAdmin))
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Forbidden);

        var error = ValidateName(command.FullName) ?? ValidateEmail(command.Email, required: true);
        if (error is not null)
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Validation, error);

        var unit = await db.OrganizationUnits.SingleOrDefaultAsync(o => o.Code == command.OrganizationUnitCode, ct);
        if (unit is null)
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Validation, "Unknown organization unit.");

        return await CreateAccountAsync(actor.Id, command.FullName, command.Email, RoleKeys.Sphi, unit.Id, ct);
    }

    public async Task<ServiceResult<CreatedAccount>> CreatePhiAsync(Guid actorId, CreatePhiCommand command, CancellationToken ct = default)
    {
        var actor = await ActiveActorAsync(actorId);
        if (actor is null || actor.OrganizationUnitId is null || !await users.IsInRoleAsync(actor, RoleKeys.Sphi))
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Forbidden);

        var error = ValidateName(command.FullName) ?? ValidateEmail(command.Email, required: false);
        if (error is not null)
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Validation, error);

        // The supervising SPHI's own unit is authoritative; the client never chooses it.
        return await CreateAccountAsync(actor.Id, command.FullName, command.Email, RoleKeys.Phi, actor.OrganizationUnitId, ct);
    }

    public async Task<ServiceResult<AccountSummary>> PromoteToSphiAsync(Guid actorId, PromoteCommand command, CancellationToken ct = default)
    {
        var actor = await ActiveActorAsync(actorId);
        if (actor is null || !await users.IsInRoleAsync(actor, RoleKeys.SuperAdmin))
            return ServiceResult<AccountSummary>.Fail(ServiceError.Forbidden);

        if (string.IsNullOrWhiteSpace(command.Reason) || command.Reason.Trim().Length is < 3 or > 400)
            return ServiceResult<AccountSummary>.Fail(ServiceError.Validation, "A reason of 3-400 characters is required.");

        var target = await FindByPublicUidAsync(command.PublicUid, ct);
        if (target is null)
            return ServiceResult<AccountSummary>.Fail(ServiceError.NotFound);
        if (target.AccountStatus != AccountStatus.Active || !await users.IsInRoleAsync(target, RoleKeys.Phi))
            return ServiceResult<AccountSummary>.Fail(ServiceError.Conflict, "Only an active PHI account can be promoted.");

        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Identity checks ConcurrencyStamp on update: a concurrent promotion of the same user fails here.
        var removed = await users.RemoveFromRoleAsync(target, RoleKeys.Phi);
        if (!removed.Succeeded)
            return await ConflictAsync(tx, ct);
        var added = await users.AddToRoleAsync(target, RoleKeys.Sphi);
        if (!added.Succeeded)
            return await ConflictAsync(tx, ct);

        // New security stamp invalidates every existing access token at its next request; refresh is revoked too.
        var stamped = await users.UpdateSecurityStampAsync(target);
        if (!stamped.Succeeded)
            return await ConflictAsync(tx, ct);
        await auth.RevokeSessionsAsync(target.Id, "ROLE_CHANGED", now, ct);

        db.RoleChangeRecords.Add(new RoleChangeRecord
        {
            UserId = target.Id, FromRoleKey = RoleKeys.Phi, ToRoleKey = RoleKeys.Sphi,
            ChangedByUserId = actor.Id, Reason = command.Reason.Trim(), ChangedAtUtc = now,
        });
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = target.Id, ActorUserId = actor.Id, EventType = "ROLE_CHANGED", Detail = "PHI->SPH", OccurredAtUtc = now,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return ServiceResult<AccountSummary>.Ok(await SummaryAsync(target, RoleKeys.Sphi, ct));
    }

    public async Task<ServiceResult<AccountSummary>> GetAsync(Guid actorId, string publicUid, CancellationToken ct = default)
    {
        var actor = await ActiveActorAsync(actorId);
        var target = await FindByPublicUidAsync(publicUid, ct);
        if (actor is null || target is null)
            return ServiceResult<AccountSummary>.Fail(ServiceError.NotFound);

        var targetRole = (await users.GetRolesAsync(target)).SingleOrDefault() ?? string.Empty;
        var visible =
            actor.Id == target.Id
            || await users.IsInRoleAsync(actor, RoleKeys.SuperAdmin)
            || (await users.IsInRoleAsync(actor, RoleKeys.Sphi) && targetRole == RoleKeys.Phi
                && actor.OrganizationUnitId is not null && actor.OrganizationUnitId == target.OrganizationUnitId);

        // Invisible targets get the same 404 as unknown ones (S06 §06.1).
        return visible
            ? ServiceResult<AccountSummary>.Ok(await SummaryAsync(target, targetRole, ct))
            : ServiceResult<AccountSummary>.Fail(ServiceError.NotFound);
    }

    private async Task<ServiceResult<CreatedAccount>> CreateAccountAsync(
        Guid actorId, string fullName, string? email, string roleKey, Guid? unitId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var temporary = PasswordRules.GenerateTemporary();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var publicUid = await NextPublicUidAsync(ct);

        var user = new ApplicationUser
        {
            UserName = publicUid,
            PublicUid = publicUid,
            Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
            FullName = fullName.Trim(),
            AccountStatus = AccountStatus.Active,
            OrganizationUnitId = unitId,
            MustChangePassword = true,
            TemporaryPasswordExpiresAtUtc = now.Add(TemporaryPasswordLifetime),
            CreatedAtUtc = now,
        };

        IdentityResult created;
        try
        {
            created = await users.CreateAsync(user, temporary);
        }
        catch (DbUpdateException)
        {
            // Filtered unique index on NormalizedEmail (or PublicUid) rejected the row.
            await tx.RollbackAsync(ct);
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Conflict, "An account with this e-mail already exists.");
        }
        if (!created.Succeeded)
        {
            await tx.RollbackAsync(ct);
            var duplicate = created.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName");
            return ServiceResult<CreatedAccount>.Fail(duplicate ? ServiceError.Conflict : ServiceError.Validation,
                duplicate ? "An account with this e-mail already exists." : "Account data is invalid.");
        }

        var inRole = await users.AddToRoleAsync(user, roleKey);
        if (!inRole.Succeeded)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Conflict, "Role assignment failed.");
        }

        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = user.Id, ActorUserId = actorId, EventType = "ACCOUNT_CREATED", Detail = roleKey, OccurredAtUtc = now,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return ServiceResult<CreatedAccount>.Ok(new CreatedAccount(user.Id, publicUid, roleKey, temporary));
    }

    /// <summary>Concurrency-safe allocation from the shared SQL Server SEQUENCE (no MAX()+1).</summary>
    public async Task<string> NextPublicUidAsync(CancellationToken ct)
    {
        // Not composed by EF on purpose: NEXT VALUE FOR is not allowed inside derived tables.
        var values = await db.Database
            .SqlQuery<long>($"SELECT NEXT VALUE FOR dbo.PublicUidSequence AS [Value]")
            .ToListAsync(ct);
        return PublicUid.Format(values.Single());
    }

    private async Task<ApplicationUser?> ActiveActorAsync(Guid actorId)
    {
        var actor = await users.FindByIdAsync(actorId.ToString());
        return actor?.AccountStatus == AccountStatus.Active ? actor : null;
    }

    private Task<ApplicationUser?> FindByPublicUidAsync(string? publicUid, CancellationToken ct) =>
        PublicUid.IsValid(publicUid)
            ? db.Users.SingleOrDefaultAsync(u => u.PublicUid == publicUid, ct)
            : Task.FromResult<ApplicationUser?>(null);

    private async Task<AccountSummary> SummaryAsync(ApplicationUser user, string roleKey, CancellationToken ct)
    {
        var unitCode = user.OrganizationUnitId is null
            ? null
            : await db.OrganizationUnits.Where(o => o.Id == user.OrganizationUnitId).Select(o => o.Code).SingleOrDefaultAsync(ct);
        return new AccountSummary(user.PublicUid, user.FullName, roleKey, user.AccountStatus.ToString().ToUpperInvariant(), unitCode);
    }

    private static async Task<ServiceResult<AccountSummary>> ConflictAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, CancellationToken ct)
    {
        await tx.RollbackAsync(ct);
        return ServiceResult<AccountSummary>.Fail(ServiceError.Conflict, "The account was changed concurrently. Reload and retry.");
    }

    private static string? ValidateName(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Length > 200 ? "Full name is required (max 200 characters)." : null;

    private static string? ValidateEmail(string? email, bool required)
    {
        if (string.IsNullOrWhiteSpace(email))
            return required ? "E-mail is required." : null;
        return email.Length > 256 || !new EmailAddressAttribute().IsValid(email) ? "E-mail is invalid." : null;
    }
}
