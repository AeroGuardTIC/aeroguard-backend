using AeroGuard.Business.Auth;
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
using Microsoft.Extensions.Options;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// AUTH-SMTP (Abi, 8 Dec 2026): PHI and SPHI recover by e-mail; Super Admin never (administrator-assisted only).
/// Tokens are Identity Data Protection tokens: nothing is stored, they expire after Email:TokenLifetimeMinutes and are
/// bound to the security stamp, so a successful reset (stamp rotates) kills every other reset link. Mail goes only to a
/// verified address, so a mistyped Gmail never receives an account's reset link.
/// </summary>
public class AccountRecoveryService(
    AeroGuardDbContext db,
    UserManager<ApplicationUser> users,
    AuthService auth,
    IEmailOutbox outbox,
    EmailOutboxLedger ledger,
    IOptions<EmailOptions> options,
    TimeProvider clock) : IAccountRecoveryService
{
    public const string InvalidLink = "This link is invalid or has expired. Request a new one.";
    private const int MaxIdentifierLength = 256;
    private static readonly string[] MailEvents = ["PASSWORD_RESET_EMAIL_QUEUED", "EMAIL_VERIFICATION_QUEUED", "EMAIL_CHANGE_VERIFICATION_QUEUED"];
    private readonly EmailOptions _opt = options.Value;

    public async Task RequestPasswordResetAsync(string identifier, CancellationToken ct = default)
    {
        identifier = identifier.Trim();
        if (identifier.Length is 0 or > MaxIdentifierLength)
            return;

        var user = PublicUid.IsValid(identifier)
            ? await db.Users.SingleOrDefaultAsync(u => u.PublicUid == identifier, ct)
            : await users.FindByEmailAsync(identifier);
        if (user is null || (!PublicUid.IsValid(identifier) && !user.EmailConfirmed))
        {
            await RecordAsync(null, "PASSWORD_RESET_REFUSED", "unknown identifier", ct);
            return;
        }

        var refusal = await ResetRefusalAsync(user, ct);
        if (refusal is not null)
        {
            await RecordAsync(user.Id, "PASSWORD_RESET_REFUSED", refusal, ct);
            return;
        }

        var token = await users.GeneratePasswordResetTokenAsync(user);
        await QueueMailAsync(user.Id, EmailOutboxKinds.PasswordReset, Event(user.Id, "PASSWORD_RESET_EMAIL_QUEUED"), user.Email!, "AeroGuard password reset",
            $"""
             Hello {user.FullName},

             A password reset was requested for your AeroGuard account {user.PublicUid}.
             Open this link within {_opt.TokenLifetimeMinutes} minutes to choose a new password. It works once:

             {Link("reset-password", user.PublicUid, token)}

             If you did not ask for this, ignore this e-mail: your password stays unchanged.
             AeroGuard never sends passwords by e-mail.
             """, ct);
    }

    public async Task<ServiceResult> ResetPasswordAsync(string publicUid, string token, string newPassword, CancellationToken ct = default)
    {
        // Policy first, before any account is looked at, so the response leaks nothing about the account.
        var policyError = PasswordRules.Validate(newPassword);
        if (policyError is not null)
            return ServiceResult.Fail(ServiceError.Validation, policyError);

        var user = PublicUid.IsValid(publicUid?.Trim() ?? "") && !string.IsNullOrEmpty(token) && token.Length <= 2048
            ? await db.Users.SingleOrDefaultAsync(u => u.PublicUid == publicUid!.Trim(), ct)
            : null;
        if (user is null || await ResetRefusalAsync(user, ct, checkRate: false) is not null)
        {
            await RecordAsync(user?.Id, "PASSWORD_RESET_FAILED", "invalid link or ineligible account", ct);
            return ServiceResult.Fail(ServiceError.Validation, InvalidLink);
        }

        // Verifies purpose, lifetime and security stamp; the store's concurrency stamp lets only one of two
        // simultaneous redemptions of the same token succeed.
        var reset = await users.ResetPasswordAsync(user, token, newPassword);
        if (!reset.Succeeded)
        {
            db.ChangeTracker.Clear(); // a lost race leaves a stale, modified user tracked; the audit save must not retry it
            var badToken = reset.Errors.Any(e => e.Code is nameof(IdentityErrorDescriber.InvalidToken) or nameof(IdentityErrorDescriber.ConcurrencyFailure));
            await RecordAsync(user.Id, "PASSWORD_RESET_FAILED", badToken ? "invalid, expired or used token" : "password rejected", ct);
            return ServiceResult.Fail(ServiceError.Validation, badToken ? InvalidLink : "The new password was not accepted.");
        }

        // Proven mailbox control ends a D55 lockout; every session and refresh token of the account ends too.
        var lockedBefore = user.LockoutEnd is { } lockEnd && lockEnd > clock.GetUtcNow();
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        await auth.RevokeSessionsAsync(user.Id, "PASSWORD_RESET", clock.GetUtcNow().UtcDateTime, ct);
        var completed = Event(user.Id, "PASSWORD_RESET_COMPLETED");
        if (user.LockoutEnd is null && lockedBefore)
            completed.FieldChanges.Add(AuditValues.Safe("LockedOut", true, false));
        await QueueMailAsync(user.Id, EmailOutboxKinds.PasswordChanged, completed, user.Email!, "Your AeroGuard password was changed",
            $"""
             Hello {user.FullName},

             The password of your AeroGuard account {user.PublicUid} was just reset and all sessions were signed out.
             If this was not you, contact your AeroGuard administrator immediately.
             """, ct);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult> SendEmailVerificationAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.AccountStatus != AccountStatus.Active)
            return ServiceResult.Fail(ServiceError.AuthenticationRequired);
        if (string.IsNullOrWhiteSpace(user.Email))
            return ServiceResult.Fail(ServiceError.InvalidState, "This account has no e-mail address.");
        if (user.EmailConfirmed)
            return ServiceResult.Fail(ServiceError.InvalidState, "This e-mail address is already verified.");
        if (string.IsNullOrWhiteSpace(_opt.FrontendBaseUrl))
            return ServiceResult.Fail(ServiceError.InvalidState, "E-mail delivery is not available.");
        if (await RecentMailsAsync(user.Id, ct) >= _opt.MaxMailsPerAccountPerHour)
            return ServiceResult.Fail(ServiceError.InvalidState, "Too many e-mails were sent for this account. Try again later.");

        var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, VerifyPurpose(user));
        await QueueMailAsync(user.Id, EmailOutboxKinds.EmailVerification, Event(user.Id, "EMAIL_VERIFICATION_QUEUED", self: true),
            user.Email, "Verify your AeroGuard e-mail address",
            $"""
             Hello {user.FullName},

             Open this link within {_opt.TokenLifetimeMinutes} minutes to verify this address for AeroGuard account {user.PublicUid}:

             {Link("verify-email", user.PublicUid, token)}

             A verified address is needed for password recovery by e-mail.
             """, ct);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult> SendAccountCreatedMailAsync(Guid userId, string temporaryPassword, CancellationToken ct = default)
    {
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.AccountStatus != AccountStatus.Active || string.IsNullOrWhiteSpace(user.Email) || user.EmailConfirmed
            || !user.MustChangePassword || string.IsNullOrWhiteSpace(temporaryPassword) || string.IsNullOrWhiteSpace(_opt.FrontendBaseUrl))
            return ServiceResult.Fail(ServiceError.InvalidState, "The account e-mail could not be sent.");
        if (await RecentMailsAsync(user.Id, ct) >= _opt.MaxMailsPerAccountPerHour)
            return ServiceResult.Fail(ServiceError.InvalidState, "Too many e-mails were sent for this account. Try again later.");

        await QueueMailAsync(user.Id, EmailOutboxKinds.EmailVerification, Event(user.Id, "ACCOUNT_CREDENTIAL_EMAIL_QUEUED"),
            user.Email, "Your AeroGuard account",
            $"""
             Hello {user.FullName},

             An AeroGuard account was created for you.

             UserID: {user.PublicUid}
             Temporary password: {temporaryPassword}

             Sign in here: {_opt.FrontendBaseUrl!.TrimEnd('/')}/login

             You must choose a new password at your first sign-in. The temporary password stops working after 72 hours.
             Sign in with the UserID above. Do not forward this message, and delete it after your first sign-in.
             """, ct);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult> ConfirmEmailAsync(string publicUid, string token, CancellationToken ct = default)
    {
        var user = PublicUid.IsValid(publicUid?.Trim() ?? "") && !string.IsNullOrEmpty(token) && token.Length <= 2048
            ? await db.Users.SingleOrDefaultAsync(u => u.PublicUid == publicUid!.Trim(), ct)
            : null;
        // The purpose names the address, so a link stops working if the address changes afterwards.
        // F7 (Abi, 9 Dec): single use, so a link is refused once its address is verified.
        if (user is null || user.AccountStatus != AccountStatus.Active || string.IsNullOrWhiteSpace(user.Email) || user.EmailConfirmed
            || !await users.VerifyUserTokenAsync(user, TokenOptions.DefaultProvider, VerifyPurpose(user), token))
        {
            await RecordAsync(user?.Id, "EMAIL_VERIFICATION_FAILED", null, ct);
            return ServiceResult.Fail(ServiceError.Validation, InvalidLink);
        }
        user.EmailConfirmed = true;
        var updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
            return ServiceResult.Fail(ServiceError.Validation, InvalidLink);
        var verified = Event(user.Id, "EMAIL_VERIFIED");
        verified.FieldChanges.Add(AuditValues.Safe("EmailConfirmed", false, true));
        db.AccountSecurityEvents.Add(verified);
        await db.SaveChangesAsync(ct);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult<UserProfile>> RequestEmailChangeAsync(Guid userId, string currentPassword, string email, CancellationToken ct = default)
    {
        var ruleError = GmailRules.Validate(email);
        if (ruleError is not null)
            return ServiceResult<UserProfile>.Fail(ServiceError.Validation, ruleError);
        email = email.Trim();

        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.AccountStatus != AccountStatus.Active || await users.IsLockedOutAsync(user))
            return ServiceResult<UserProfile>.Fail(ServiceError.AuthenticationRequired);
        if (user.MustChangePassword)
            return ServiceResult<UserProfile>.Fail(ServiceError.InvalidState, "A temporary password is pending: use the password-change popup.");
        if (string.IsNullOrWhiteSpace(user.Email) || !user.EmailConfirmed)
            return ServiceResult<UserProfile>.Fail(ServiceError.InvalidState, "This address is not verified yet: correct it directly instead.");
        if (string.IsNullOrWhiteSpace(_opt.FrontendBaseUrl))
            return ServiceResult<UserProfile>.Fail(ServiceError.InvalidState, "E-mail delivery is not available.");

        if (string.IsNullOrEmpty(currentPassword) || currentPassword.Length > PasswordRules.MaxLength
            || !await users.CheckPasswordAsync(user, currentPassword))
        {
            await users.AccessFailedAsync(user); // counts toward the D55 lockout like a failed sign-in
            var failed = Event(user.Id, "EMAIL_CHANGE_FAILED", "current password incorrect", self: true);
            db.AccountSecurityEvents.Add(failed);
            await db.SaveChangesAsync(ct);
            return ServiceResult<UserProfile>.Fail(ServiceError.Validation, "The current password is incorrect.");
        }
        await users.ResetAccessFailedCountAsync(user);

        var normalized = users.NormalizeEmail(email);
        if (string.Equals(user.NormalizedEmail, normalized, StringComparison.Ordinal))
            return ServiceResult<UserProfile>.Fail(ServiceError.Validation, "This is already your verified address.");
        if (await db.Users.AnyAsync(u => u.Id != user.Id && (u.NormalizedEmail == normalized || u.PendingNormalizedEmail == normalized), ct))
            return ServiceResult<UserProfile>.Fail(ServiceError.Conflict, "This Gmail address is already used by another account.");
        if (await RecentMailsAsync(user.Id, ct) >= _opt.MaxMailsPerAccountPerHour)
            return ServiceResult<UserProfile>.Fail(ServiceError.InvalidState, "Too many e-mails were sent for this account. Try again later.");

        var oldPending = user.PendingEmail;
        user.PendingEmail = email;
        user.PendingNormalizedEmail = normalized;
        user.PendingEmailRequestedAtUtc = clock.GetUtcNow().UtcDateTime;
        IdentityResult updated;
        try
        {
            updated = await users.UpdateAsync(user);
        }
        catch (DbUpdateException)
        {
            updated = IdentityResult.Failed();
        }
        if (!updated.Succeeded)
            return ServiceResult<UserProfile>.Fail(ServiceError.Conflict, "This Gmail address is already used by another account.");

        // A newer request replaces the pending address, and the purpose names it, so older change links stop working.
        var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, ChangePurpose(user));
        var requested = Event(user.Id, "EMAIL_CHANGE_VERIFICATION_QUEUED", self: true);
        requested.FieldChanges.Add(AuditValues.Email("PendingEmail", oldPending, email));
        // D-1 (Abi): the old address is told FIRST. The dispatch worker is a single FIFO consumer, so the notice has been handed to
        // SMTP (or has failed) before the confirmation link is even sent, which closes the confirmation-before-notice race.
        await QueueMailAsync(user.Id, EmailOutboxKinds.EmailChangeNotice, null, user.Email, "AeroGuard e-mail change requested",
            $"""
             Hello {user.FullName},

             A change of the e-mail address of your AeroGuard account {user.PublicUid} to {AuditValues.MaskEmail(email)} was requested.
             This address stays in use until the new one is confirmed from its own mailbox.
             If this was not you, change your password and contact your AeroGuard administrator immediately.
             """, ct);

        await QueueMailAsync(user.Id, EmailOutboxKinds.EmailChangeVerification, requested, email, "Confirm your new AeroGuard e-mail address",
            $"""
             Hello {user.FullName},

             A change of the e-mail address of AeroGuard account {user.PublicUid} to this address was requested.
             Open this link within {_opt.TokenLifetimeMinutes} minutes to confirm it. It works once:

             {Link("confirm-email-change", user.PublicUid, token)}

             If you did not ask for this, ignore this e-mail: nothing changes.
             """, ct);

        var roleKey = (await users.GetRolesAsync(user)).SingleOrDefault() ?? string.Empty;
        return ServiceResult<UserProfile>.Ok(AuthService.ToProfile(user, roleKey));
    }

    public async Task<ServiceResult> ConfirmEmailChangeAsync(string publicUid, string token, CancellationToken ct = default)
    {
        var user = PublicUid.IsValid(publicUid?.Trim() ?? "") && !string.IsNullOrEmpty(token) && token.Length <= 2048
            ? await db.Users.SingleOrDefaultAsync(u => u.PublicUid == publicUid!.Trim(), ct)
            : null;
        if (user is null || user.AccountStatus != AccountStatus.Active || user.PendingNormalizedEmail is null
            || !await users.VerifyUserTokenAsync(user, TokenOptions.DefaultProvider, ChangePurpose(user), token))
        {
            await RecordAsync(user?.Id, "EMAIL_CHANGE_FAILED", "invalid change link", ct);
            return ServiceResult.Fail(ServiceError.Validation, InvalidLink);
        }
        var pending = user.PendingNormalizedEmail;
        if (await db.Users.AnyAsync(u => u.Id != user.Id && u.NormalizedEmail == pending, ct))
        {
            await RecordAsync(user.Id, "EMAIL_CHANGE_FAILED", "address taken before confirmation", ct);
            return ServiceResult.Fail(ServiceError.Conflict, "This address is now used by another account. Request the change again with another address.");
        }

        var confirmed = Event(user.Id, "EMAIL_CHANGE_CONFIRMED");
        confirmed.FieldChanges.Add(AuditValues.Email("Email", user.Email, user.PendingEmail));
        if (!user.EmailConfirmed)
            confirmed.FieldChanges.Add(AuditValues.Safe("EmailConfirmed", false, true));
        confirmed.FieldChanges.Add(AuditValues.Email("PendingEmail", user.PendingEmail, null));

        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        user.Email = user.PendingEmail;
        user.NormalizedEmail = pending;
        user.EmailConfirmed = true; // proven by the link that reached the new mailbox
        user.PendingEmail = null;
        user.PendingNormalizedEmail = null;
        user.PendingEmailRequestedAtUtc = null;
        IdentityResult updated;
        try
        {
            updated = await users.UpdateAsync(user);
            // The sign-in address changed: a new stamp ends every session and every reset link sent to the old mailbox.
            if (updated.Succeeded)
                updated = await users.UpdateSecurityStampAsync(user);
        }
        catch (DbUpdateException)
        {
            updated = IdentityResult.Failed();
        }
        if (!updated.Succeeded)
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            await RecordAsync(user.Id, "EMAIL_CHANGE_FAILED", "address could not be saved", ct);
            return ServiceResult.Fail(ServiceError.Conflict, "The address could not be saved. Request the change again.");
        }
        await auth.RevokeSessionsAsync(user.Id, "EMAIL_CHANGED", now, ct);
        db.AccountSecurityEvents.Add(confirmed);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult.Ok();
    }

    /// <summary>Null when a reset e-mail may be sent; otherwise a redacted audit reason.</summary>
    private async Task<string?> ResetRefusalAsync(ApplicationUser user, CancellationToken ct, bool checkRate = true)
    {
        if (user.AccountStatus != AccountStatus.Active)
            return "account not active";
        var roles = await users.GetRolesAsync(user);
        if (roles.Count != 1 || roles[0] is not (RoleKeys.Phi or RoleKeys.Sphi))
            return "role not eligible (administrator-assisted recovery)";
        if (string.IsNullOrWhiteSpace(user.Email) || !user.EmailConfirmed)
            return "no verified e-mail";
        if (user.MustChangePassword)
            return "temporary password pending";
        if (string.IsNullOrWhiteSpace(_opt.FrontendBaseUrl))
            return "e-mail not configured";
        if (checkRate && await RecentMailsAsync(user.Id, ct) >= _opt.MaxMailsPerAccountPerHour)
            return "per-account limit reached";
        return null;
    }

    private Task<int> RecentMailsAsync(Guid userId, CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        return db.AccountSecurityEvents.CountAsync(e => e.UserId == userId && MailEvents.Contains(e.EventType) && e.OccurredAtUtc > since, ct);
    }

    // Token in the fragment: browsers never send it to a server or put it in a Referer header.
    private string Link(string page, string publicUid, string token) =>
        $"{_opt.FrontendBaseUrl!.TrimEnd('/')}/{page}#uid={Uri.EscapeDataString(publicUid)}&token={Uri.EscapeDataString(token)}";

    private static string VerifyPurpose(ApplicationUser user) => "VerifyEmail:" + user.NormalizedEmail;

    // F4: bound to the pending address, so a link stops working once that request is replaced or completed.
    private static string ChangePurpose(ApplicationUser user) => "ChangeEmail:" + user.PendingNormalizedEmail;

    private AccountSecurityEvent Event(Guid userId, string type, string? detail = null, bool self = false) => new()
    {
        UserId = userId, EventType = type, Detail = detail, OccurredAtUtc = clock.GetUtcNow().UtcDateTime,
        ActorKind = self ? AuditActorKinds.User : null, InitiatedByUserId = self ? userId : null,
    };

    /// <summary>
    /// F3: the audit event (if any) and a metadata-only ledger row are saved first; only then is the message handed to
    /// the in-memory queue, so every attempt to mail is on record even if the process stops before sending.
    /// </summary>
    private async Task QueueMailAsync(Guid userId, string kind, AccountSecurityEvent? audit, string to, string subject, string body, CancellationToken ct)
    {
        if (audit is not null)
            db.AccountSecurityEvents.Add(audit);
        var entry = new EmailOutboxEntry
        {
            UserId = userId, Kind = kind, Status = EmailOutboxStatuses.Queued, QueuedAtUtc = clock.GetUtcNow().UtcDateTime,
        };
        db.EmailOutboxEntries.Add(entry);
        await db.SaveChangesAsync(ct);
        if (!outbox.Enqueue(new EmailMessage(to, subject, body, entry.Id)))
            await ledger.MarkDroppedAsync(entry.Id, "QUEUE_FULL", ct);
    }

    private async Task RecordAsync(Guid? userId, string type, string? detail, CancellationToken ct)
    {
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = userId, EventType = type, Detail = detail, OccurredAtUtc = clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(ct);
    }
}
