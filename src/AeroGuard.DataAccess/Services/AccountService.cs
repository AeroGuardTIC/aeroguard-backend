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
            FieldChanges = [AuditValues.Safe("Role", RoleKeys.Phi, RoleKeys.Sphi)],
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

    public async Task<ServiceResult<IReadOnlyList<OrgUnitDto>>> ListOrganizationUnitsAsync(Guid actorId, CancellationToken ct = default)
    {
        var actor = await ActiveActorAsync(actorId);
        if (actor is null || await RoleOfAsync(actor.Id, ct) is not (RoleKeys.SuperAdmin or RoleKeys.Sphi))
            return ServiceResult<IReadOnlyList<OrgUnitDto>>.Fail(ServiceError.Forbidden);
        return ServiceResult<IReadOnlyList<OrgUnitDto>>.Ok(await db.OrganizationUnits.AsNoTracking()
            .OrderBy(o => o.Code).Select(o => new OrgUnitDto(o.Code, o.Name)).ToListAsync(ct));
    }

    public async Task<ServiceResult<IReadOnlyList<AccountRowDto>>> ListAsync(Guid actorId, CancellationToken ct = default)
    {
        var actor = await ActiveActorAsync(actorId);
        if (actor is null)
            return ServiceResult<IReadOnlyList<AccountRowDto>>.Fail(ServiceError.Forbidden);
        var role = await RoleOfAsync(actor.Id, ct);
        if (role is not (RoleKeys.SuperAdmin or RoleKeys.Sphi) || (role == RoleKeys.Sphi && actor.OrganizationUnitId is null))
            return ServiceResult<IReadOnlyList<AccountRowDto>>.Fail(ServiceError.Forbidden);
        return ServiceResult<IReadOnlyList<AccountRowDto>>.Ok(await RowsAsync(role == RoleKeys.Sphi ? actor.OrganizationUnitId : null, null, ct));
    }

    public async Task<ServiceResult<AccountRowDto>> SetStatusAsync(Guid actorId, string publicUid, string? status, string? reason, CancellationToken ct = default)
    {
        AccountStatus? wanted = status?.Trim().ToUpperInvariant() switch { "ACTIVE" => AccountStatus.Active, "DISABLED" => AccountStatus.Disabled, _ => null };
        if (wanted is null)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, "status must be ACTIVE or DISABLED.");
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length is < 3 or > 400)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, "A reason of 3-400 characters is required.");
        var (target, targetRole, fail) = await ManageableAsync<AccountRowDto>(actorId, publicUid, ct);
        if (fail is not null)
            return fail;
        if (target!.AccountStatus == wanted)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.InvalidState, $"The account is already {wanted.Value.ToString().ToUpperInvariant()}.");
        // D22: the unit's last active SPHI cannot be disabled while the unit still has active PHIs (transfer them first).
        if (wanted == AccountStatus.Disabled && targetRole == RoleKeys.Sphi && await LastSupervisorWithActivePhisAsync(target, ct))
            return ServiceResult<AccountRowDto>.Fail(ServiceError.InvalidState,
                "D22: this is the last active SPHI of the unit and it still has active PHIs. Transfer the PHIs to another unit first.");

        var now = clock.GetUtcNow().UtcDateTime;
        var oldStatus = target.AccountStatus;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        target.AccountStatus = wanted.Value;
        var updated = await users.UpdateAsync(target);
        if (!updated.Succeeded)
            return await FailConflictAsync<AccountRowDto>(tx, ct);
        if (wanted == AccountStatus.Disabled)
        {
            // New stamp + revoked refresh: the account's open sessions fail at their next request.
            var stamped = await users.UpdateSecurityStampAsync(target);
            if (!stamped.Succeeded)
                return await FailConflictAsync<AccountRowDto>(tx, ct);
            await auth.RevokeSessionsAsync(target.Id, "ACCOUNT_DISABLED", now, ct);
        }
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = target.Id, ActorUserId = actorId, OccurredAtUtc = now,
            EventType = wanted == AccountStatus.Disabled ? "ACCOUNT_DISABLED" : "ACCOUNT_ENABLED", Detail = reason.Trim(),
            FieldChanges = [AuditValues.Safe("AccountStatus", Upper(oldStatus), Upper(wanted.Value))],
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult<AccountRowDto>.Ok((await RowsAsync(null, target.Id, ct)).Single());
    }

    public static readonly string[] VerificationMethods = ["PHONE", "IN_PERSON"];

    public async Task<ServiceResult<CreatedAccount>> ResetAsync(Guid actorId, string publicUid, string? verificationMethod, string? reference, CancellationToken ct = default)
    {
        // F-plan #3: no assisted reset without a recorded identity check (method + request reference).
        var method = verificationMethod?.Trim().ToUpperInvariant();
        reference = reference?.Trim();
        if (method is null || !VerificationMethods.Contains(method))
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Validation, "Choose how the person's identity was verified (phone or in person).");
        if (string.IsNullOrEmpty(reference) || reference.Length is < 3 or > 64 || !reference.All(c => char.IsAsciiLetterOrDigit(c) || " ._/#:-".Contains(c)))
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Validation, "Enter the request reference (3–64 letters, digits or . _ / # : -).");

        var (target, targetRole, fail) = await ManageableAsync<CreatedAccount>(actorId, publicUid, ct);
        if (fail is not null)
            return fail;
        // Decision 5 (b), Abi 11 Dec 2026: an officer whose own e-mail is unverified cannot reset another account.
        // Decision 5 applies even when the general I-F4 gate is disabled or SMTP is unavailable.
        // Check the officer's persisted email verification state; automatic gate exceptions never bypass assisted-reset protection.
        if (!await db.Users.Where(u => u.Id == actorId).Select(u => u.EmailConfirmed).SingleAsync(ct))
        {
            // Abi, 11 Dec 2026 scope freeze: a generic 403 is fine, but the refusal must stay audited server-side.
            db.AccountSecurityEvents.Add(new AccountSecurityEvent
            {
                UserId = target!.Id, ActorUserId = actorId, EventType = "ASSISTED_RESET_REFUSED",
                OccurredAtUtc = clock.GetUtcNow().UtcDateTime,
                Detail = $"officer e-mail not verified; identity verified: {method}; request ref: {reference}",
            });
            await db.SaveChangesAsync(ct);
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Forbidden,
                "Verify your own e-mail address before resetting another account's password.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var temporary = PasswordRules.GenerateTemporary();
        var changes = CredentialResetChanges(target!, now);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Remove + add both rotate the security stamp, so every existing access token dies at its next request.
        var removed = await users.RemovePasswordAsync(target!);
        if (!removed.Succeeded)
            return await FailConflictAsync<CreatedAccount>(tx, ct);
        var added = await users.AddPasswordAsync(target!, temporary);
        if (!added.Succeeded)
            return await FailConflictAsync<CreatedAccount>(tx, ct);
        target!.MustChangePassword = true;
        target.TemporaryPasswordExpiresAtUtc = now.Add(TemporaryPasswordLifetime);
        target.LockoutEnd = null;
        target.AccessFailedCount = 0;
        var updated = await users.UpdateAsync(target);
        if (!updated.Succeeded)
            return await FailConflictAsync<CreatedAccount>(tx, ct);
        await auth.RevokeSessionsAsync(target.Id, "ACCOUNT_RESET", now, ct);
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = target.Id, ActorUserId = actorId, EventType = "ACCOUNT_RESET", OccurredAtUtc = now,
            Detail = $"{targetRole}; identity verified: {method}; request ref: {reference}", // officer = ActorUserId, time = OccurredAtUtc
            FieldChanges = changes,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult<CreatedAccount>.Ok(new CreatedAccount(target.Id, target.PublicUid, targetRole!, temporary));
    }

    /// <summary>
    /// F9 (Decision 7.2): offline Super Admin recovery, run only from the server console (no HTTP route).
    /// Every real use needs Abi's written approval; its reference, the operator and the reason are audited.
    /// </summary>
    public async Task<ServiceResult<CreatedAccount>> RecoverSuperAdminOfflineAsync(
        string publicUid, string? approvalRef, string? operatorName, string? reason, CancellationToken ct = default)
    {
        approvalRef = approvalRef?.Trim();
        operatorName = operatorName?.Trim();
        reason = reason?.Trim();
        static bool Plain(string? s, int min, int max) =>
            s is not null && s.Length >= min && s.Length <= max && s.All(c => char.IsAsciiLetterOrDigit(c) || " ._/#:,()-".Contains(c));
        if (!Plain(approvalRef, 3, 64))
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Validation, "--approval-ref is required (3-64 letters, digits or . _ / # : , ( ) -).");
        if (!Plain(operatorName, 2, 64))
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Validation, "--operator is required (2-64 letters, digits or . _ / # : , ( ) -).");
        if (!Plain(reason, 3, 200))
            return ServiceResult<CreatedAccount>.Fail(ServiceError.Validation, "--reason is required (3-200 letters, digits or . _ / # : , ( ) -).");

        var target = await db.Users.SingleOrDefaultAsync(u => u.PublicUid == publicUid.Trim(), ct);
        if (target is null || await RoleOfAsync(target.Id, ct) != RoleKeys.SuperAdmin)
            return ServiceResult<CreatedAccount>.Fail(ServiceError.NotFound, "No Super Admin account has this UserID.");
        if (target.AccountStatus != AccountStatus.Active)
            return ServiceResult<CreatedAccount>.Fail(ServiceError.InvalidState, "The Super Admin account is not active; offline recovery does not re-enable accounts.");

        var now = clock.GetUtcNow().UtcDateTime;
        var temporary = PasswordRules.GenerateTemporary();
        var changes = CredentialResetChanges(target, now);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Remove + add both rotate the security stamp, so every existing access token dies at its next request.
        if (!(await users.RemovePasswordAsync(target)).Succeeded || !(await users.AddPasswordAsync(target, temporary)).Succeeded)
            return await FailConflictAsync<CreatedAccount>(tx, ct);
        target.MustChangePassword = true;
        target.TemporaryPasswordExpiresAtUtc = now.Add(TemporaryPasswordLifetime);
        target.LockoutEnd = null;
        target.AccessFailedCount = 0;
        if (!(await users.UpdateAsync(target)).Succeeded)
            return await FailConflictAsync<CreatedAccount>(tx, ct);
        await auth.RevokeSessionsAsync(target.Id, "SUPERADMIN_OFFLINE_RECOVERY", now, ct);
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = target.Id, ActorUserId = null, EventType = "SUPERADMIN_OFFLINE_RECOVERY", OccurredAtUtc = now,
            Detail = $"approval: {approvalRef}; operator: {operatorName}; reason: {reason}", // <= 400 by the limits above
            // F10: console work is a MAINTAINER action, never an anonymous one.
            ActorKind = AuditActorKinds.Maintainer, ProcessName = "console --recover-superadmin",
            MaintainerRef = operatorName, ApprovalRef = approvalRef, FieldChanges = changes,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult<CreatedAccount>.Ok(new CreatedAccount(target.Id, target.PublicUid, RoleKeys.SuperAdmin, temporary));
    }

    public async Task<ServiceResult<IReadOnlyList<AccountAuditDto>>> AuditAsync(Guid actorId, CancellationToken ct = default)
    {
        var actor = await ActiveActorAsync(actorId);
        if (actor is null || await RoleOfAsync(actor.Id, ct) != RoleKeys.SuperAdmin)
            return ServiceResult<IReadOnlyList<AccountAuditDto>>.Fail(ServiceError.Forbidden);
        // shortcut: newest 300 only; add paging/filters when the history grows.
        var rows = await (from e in db.AccountSecurityEvents
                          orderby e.Id descending
                          select new
                          {
                              e.Id, e.OccurredAtUtc, e.EventType, e.Detail, e.ActorKind, e.ProcessName, e.MaintainerRef, e.ApprovalRef,
                              ActorUid = db.Users.Where(u => u.Id == e.ActorUserId).Select(u => u.PublicUid).FirstOrDefault(),
                              TargetUid = db.Users.Where(u => u.Id == e.UserId).Select(u => u.PublicUid).FirstOrDefault(),
                              InitiatedByUid = db.Users.Where(u => u.Id == e.InitiatedByUserId).Select(u => u.PublicUid).FirstOrDefault(),
                          }).Take(300).AsNoTracking().ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var changes = (await db.AuditFieldChanges.AsNoTracking().Where(c => ids.Contains(c.AccountSecurityEventId))
                .OrderBy(c => c.Id).ToListAsync(ct))
            .ToLookup(c => c.AccountSecurityEventId,
                c => new AuditFieldChangeDto(c.FieldName, c.OldValue, c.NewValue, c.ValuePolicy));
        return ServiceResult<IReadOnlyList<AccountAuditDto>>.Ok(rows.Select(r => new AccountAuditDto(
            r.OccurredAtUtc, r.ActorUid, r.TargetUid, r.EventType, r.Detail,
            r.ActorKind, r.InitiatedByUid, r.ProcessName, r.MaintainerRef, r.ApprovalRef, changes[r.Id].ToList())).ToList());
    }

    /// <summary>
    /// F-plan #8: an officer who may reset the account (S06 §06.2) corrects its still-unverified address after an
    /// identity check (method + request reference, as for assisted reset). The address stays unverified: only the
    /// account holder's own confirmation link verifies it. A verified address is changed by the holder (F4) only.
    /// </summary>
    public async Task<ServiceResult<AccountRowDto>> CorrectEmailAsync(Guid actorId, string publicUid, string? email,
        string? verificationMethod, string? reference, CancellationToken ct = default)
    {
        var method = verificationMethod?.Trim().ToUpperInvariant();
        reference = reference?.Trim();
        if (method is null || !VerificationMethods.Contains(method))
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, "Choose how the person's identity was verified (phone or in person).");
        if (string.IsNullOrEmpty(reference) || reference.Length is < 3 or > 64 || !reference.All(c => char.IsAsciiLetterOrDigit(c) || " ._/#:-".Contains(c)))
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, "Enter the request reference (3–64 letters, digits or . _ / # : -).");
        var ruleError = GmailRules.Validate(email);
        if (ruleError is not null)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, ruleError);
        email = email!.Trim();

        var (target, _, fail) = await ManageableAsync<AccountRowDto>(actorId, publicUid, ct);
        if (fail is not null)
            return fail;
        if (target!.EmailConfirmed)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.InvalidState,
                "This address is verified. Only the account holder can change it, from Profile & Security.");
        var normalized = users.NormalizeEmail(email);
        if (await db.Users.AnyAsync(u => u.Id != target.Id && (u.NormalizedEmail == normalized || u.PendingNormalizedEmail == normalized), ct))
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Conflict, "This Gmail address is already used by another account.");
        if (string.Equals(target.NormalizedEmail, normalized, StringComparison.Ordinal))
            return ServiceResult<AccountRowDto>.Fail(ServiceError.InvalidState, "The account already has this address.");

        var now = clock.GetUtcNow().UtcDateTime;
        List<AuditFieldChange> changes = [AuditValues.Email("Email", target.Email, email)];
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // NormalizedEmail is part of the verification-token purpose, so earlier links to the old address stop working.
        target.Email = email;
        target.NormalizedEmail = normalized;
        target.EmailConfirmed = false;
        if (!(await users.UpdateAsync(target)).Succeeded)
            return await FailConflictAsync<AccountRowDto>(tx, ct);
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = target.Id, ActorUserId = actorId, EventType = "EMAIL_CORRECTED_BY_OFFICER", OccurredAtUtc = now,
            Detail = $"unverified address corrected; identity verified: {method}; request ref: {reference}",
            FieldChanges = changes,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult<AccountRowDto>.Ok((await RowsAsync(null, target.Id, ct)).Single());
    }

    private static string Upper(AccountStatus status) => status.ToString().ToUpperInvariant();

    /// <summary>Field changes of an assisted / offline credential reset. The new temporary secret is never recorded.</summary>
    private static List<AuditFieldChange> CredentialResetChanges(ApplicationUser target, DateTime now)
    {
        List<AuditFieldChange> changes = [];
        if (!target.MustChangePassword)
            changes.Add(AuditValues.Safe("MustChangePassword", false, true));
        if (target.LockoutEnd is { } end && end.UtcDateTime > now)
            changes.Add(AuditValues.Safe("LockedOut", true, false));
        return changes;
    }

    /// <summary>
    /// D22 / D16 / D24 (A10): a supervising SPHI of the PHI's CURRENT unit (the old supervisor, or a replacement SPHI of that
    /// unit) moves the PHI to another unit that has an active SPHI. The SPHI's action with a recorded reason is the old-group
    /// approval; Super Admin cannot do it (D24: no direct override). Missions, flights, reviews, reports and AI jobs keep their
    /// original unit and creator (D16/D59); because operational visibility is always checked against the PHI's current unit,
    /// the PHI loses old-group access at once. Its live grants on old-unit missions are revoked and its sessions end.
    /// </summary>
    public async Task<ServiceResult<AccountRowDto>> TransferPhiAsync(Guid actorId, string publicUid, string? unitCode, string? reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length is < 3 or > 300)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, "A reason of 3-300 characters is required.");
        if (string.IsNullOrWhiteSpace(unitCode))
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, "Choose the unit the PHI moves to.");
        var actor = await ActiveActorAsync(actorId);
        var target = await FindByPublicUidAsync(publicUid, ct);
        if (actor is null || target is null)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.NotFound);
        var actorRole = await RoleOfAsync(actor.Id, ct);
        if (actorRole != RoleKeys.Sphi)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Forbidden, "Only a supervising SPHI of the PHI's current unit can transfer it (D16/D24).");
        if (await RoleOfAsync(target.Id, ct) != RoleKeys.Phi || actor.OrganizationUnitId is null || actor.OrganizationUnitId != target.OrganizationUnitId)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.NotFound);
        if (target.AccountStatus != AccountStatus.Active)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.InvalidState, "Only an active PHI can be transferred.");
        var to = await db.OrganizationUnits.SingleOrDefaultAsync(o => o.Code == unitCode.Trim(), ct);
        if (to is null)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, "Unknown organization unit.");
        if (to.Id == target.OrganizationUnitId)
            return ServiceResult<AccountRowDto>.Fail(ServiceError.Validation, "The PHI is already in this unit.");
        if (!await ActiveSphiInUnitAsync(to.Id, null, ct))
            return ServiceResult<AccountRowDto>.Fail(ServiceError.InvalidState, "The new unit has no active SPHI to supervise the PHI.");

        var from = await db.OrganizationUnits.Where(o => o.Id == target.OrganizationUnitId).Select(o => o.Code).SingleAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        target.OrganizationUnitId = to.Id;
        if (!(await users.UpdateAsync(target)).Succeeded)
            return await FailConflictAsync<AccountRowDto>(tx, ct);
        if (!(await users.UpdateSecurityStampAsync(target)).Succeeded)
            return await FailConflictAsync<AccountRowDto>(tx, ct);
        await auth.RevokeSessionsAsync(target.Id, "PHI_TRANSFERRED", now, ct);
        // Old-unit grants would be dormant anyway (visibility needs the current unit); revoke them so they never revive.
        var revoked = await (from s in db.MissionShares
                             join m in db.Missions on s.MissionId equals m.Id
                             where s.UserId == target.Id && s.RevokedAtUtc == null && m.OrganizationUnitId != to.Id
                             select s).ToListAsync(ct);
        foreach (var s in revoked)
        {
            s.RevokedAtUtc = now;
            s.RevokedByUserId = actor.Id;
        }
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = target.Id, ActorUserId = actor.Id, EventType = "PHI_TRANSFERRED", OccurredAtUtc = now,
            Detail = $"{from} -> {to.Code}; grants revoked: {revoked.Count}; reason: {reason.Trim()}",
            FieldChanges = [AuditValues.Safe("OrganizationUnit", from, to.Code)], // F10 field-level audit (M16)
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult<AccountRowDto>.Ok((await RowsAsync(null, target.Id, ct)).Single());
    }

    private Task<bool> ActiveSphiInUnitAsync(Guid unitId, Guid? except, CancellationToken ct) =>
        (from u in db.Users
         join ur in db.UserRoles on u.Id equals ur.UserId
         join r in db.Roles on ur.RoleId equals r.Id
         where r.Name == RoleKeys.Sphi && u.OrganizationUnitId == unitId && u.AccountStatus == AccountStatus.Active && u.Id != except
         select u.Id).AnyAsync(ct);

    private async Task<bool> LastSupervisorWithActivePhisAsync(ApplicationUser sphi, CancellationToken ct)
    {
        if (sphi.OrganizationUnitId is not { } unit || await ActiveSphiInUnitAsync(unit, sphi.Id, ct))
            return false;
        return await (from u in db.Users
                      join ur in db.UserRoles on u.Id equals ur.UserId
                      join r in db.Roles on ur.RoleId equals r.Id
                      where r.Name == RoleKeys.Phi && u.OrganizationUnitId == unit && u.AccountStatus == AccountStatus.Active
                      select u.Id).AnyAsync(ct);
    }

    /// <summary>
    /// S06 §06.2: SA manages PHI and SPH accounts (never another SA); an SPH manages the PHIs of its own unit.
    /// Nobody manages their own account here. Invisible targets → 404, visible but not allowed → 403.
    /// </summary>
    private async Task<(ApplicationUser?, string?, ServiceResult<T>?)> ManageableAsync<T>(Guid actorId, string publicUid, CancellationToken ct)
    {
        var actor = await ActiveActorAsync(actorId);
        var target = await FindByPublicUidAsync(publicUid, ct);
        if (actor is null || target is null)
            return (null, null, ServiceResult<T>.Fail(ServiceError.NotFound));
        var actorRole = await RoleOfAsync(actor.Id, ct);
        var targetRole = await RoleOfAsync(target.Id, ct);
        if (actorRole == RoleKeys.SuperAdmin)
            return targetRole is RoleKeys.Phi or RoleKeys.Sphi ? (target, targetRole, null) : (null, null, ServiceResult<T>.Fail(ServiceError.Forbidden));
        if (actorRole == RoleKeys.Sphi && targetRole == RoleKeys.Phi && actor.OrganizationUnitId is not null && actor.OrganizationUnitId == target.OrganizationUnitId)
            return (target, targetRole, null);
        return (null, null, ServiceResult<T>.Fail(ServiceError.NotFound));
    }

    private Task<string?> RoleOfAsync(Guid userId, CancellationToken ct) =>
        (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ur.UserId == userId select r.Name).FirstOrDefaultAsync(ct);

    private async Task<IReadOnlyList<AccountRowDto>> RowsAsync(Guid? phisOfUnit, Guid? onlyUser, CancellationToken ct)
    {
        var q = from u in db.Users
                join ur in db.UserRoles on u.Id equals ur.UserId
                join r in db.Roles on ur.RoleId equals r.Id
                select new { u, Role = r.Name! };
        if (phisOfUnit is { } unit)
            q = q.Where(x => x.Role == RoleKeys.Phi && x.u.OrganizationUnitId == unit);
        if (onlyUser is { } id)
            q = q.Where(x => x.u.Id == id);
        var rows = await q.OrderBy(x => x.u.PublicUid).Select(x => new
        {
            x.u.PublicUid, x.u.FullName, x.u.Email, x.Role, x.u.AccountStatus, x.u.MustChangePassword,
            LastLogin = db.AuthSessions.Where(s => s.UserId == x.u.Id).Max(s => (DateTime?)s.CreatedAtUtc),
            Unit = db.OrganizationUnits.Where(o => o.Id == x.u.OrganizationUnitId).Select(o => o.Code).FirstOrDefault(),
        }).AsNoTracking().ToListAsync(ct);
        return rows.Select(x => new AccountRowDto(x.PublicUid, x.FullName, x.Email, x.Role,
            x.AccountStatus == AccountStatus.Disabled ? "DISABLED" : x.MustChangePassword ? "PENDING" : "ACTIVE", x.LastLogin, x.Unit)).ToList();
    }

    private static async Task<ServiceResult<T>> FailConflictAsync<T>(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, CancellationToken ct)
    {
        await tx.RollbackAsync(ct);
        return ServiceResult<T>.Fail(ServiceError.Conflict, "The account was changed concurrently. Reload and retry.");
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
            FieldChanges = user.Email is null
                ? [AuditValues.Safe("Role", null, roleKey)]
                : [AuditValues.Safe("Role", null, roleKey), AuditValues.Email("Email", null, user.Email)],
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
