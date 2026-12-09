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
    IOptions<EmailOptions> options,
    TimeProvider clock) : IAccountRecoveryService
{
    public const string InvalidLink = "This link is invalid or has expired. Request a new one.";
    private const int MaxIdentifierLength = 256;
    private static readonly string[] MailEvents = ["PASSWORD_RESET_EMAIL_QUEUED", "EMAIL_VERIFICATION_QUEUED"];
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
        await RecordAsync(user.Id, "PASSWORD_RESET_EMAIL_QUEUED", null, ct);
        outbox.Enqueue(new EmailMessage(user.Email!, "AeroGuard password reset",
            $"""
             Hello {user.FullName},

             A password reset was requested for your AeroGuard account {user.PublicUid}.
             Open this link within {_opt.TokenLifetimeMinutes} minutes to choose a new password. It works once:

             {Link("reset-password", user.PublicUid, token)}

             If you did not ask for this, ignore this e-mail: your password stays unchanged.
             AeroGuard never sends passwords by e-mail.
             """));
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
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        await auth.RevokeSessionsAsync(user.Id, "PASSWORD_RESET", clock.GetUtcNow().UtcDateTime, ct);
        await RecordAsync(user.Id, "PASSWORD_RESET_COMPLETED", null, ct);
        outbox.Enqueue(new EmailMessage(user.Email!, "Your AeroGuard password was changed",
            $"""
             Hello {user.FullName},

             The password of your AeroGuard account {user.PublicUid} was just reset and all sessions were signed out.
             If this was not you, contact your AeroGuard administrator immediately.
             """));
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
        await RecordAsync(user.Id, "EMAIL_VERIFICATION_QUEUED", null, ct);
        outbox.Enqueue(new EmailMessage(user.Email, "Verify your AeroGuard e-mail address",
            $"""
             Hello {user.FullName},

             Open this link within {_opt.TokenLifetimeMinutes} minutes to verify this address for AeroGuard account {user.PublicUid}:

             {Link("verify-email", user.PublicUid, token)}

             A verified address is needed for password recovery by e-mail.
             """));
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
        await RecordAsync(user.Id, "EMAIL_VERIFIED", null, ct);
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

    private async Task RecordAsync(Guid? userId, string type, string? detail, CancellationToken ct)
    {
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = userId, EventType = type, Detail = detail, OccurredAtUtc = clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(ct);
    }
}
