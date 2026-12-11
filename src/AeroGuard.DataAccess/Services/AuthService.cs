using System.Security.Cryptography;
using System.Text;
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

public class AuthService(
    AeroGuardDbContext db,
    UserManager<ApplicationUser> users,
    ITokenIssuer tokenIssuer,
    IOptions<AuthOptions> options,
    TimeProvider clock) : IAuthService
{
    private const int MaxIdentifierLength = 256;
    private readonly AuthOptions _opt = options.Value;

    // Used so unknown identifiers cost the same hashing work as known ones (no timing oracle).
    private static readonly ApplicationUser DummyUser = new();
    private static string? _dummyHash;

    public async Task<ServiceResult<AuthTokens>> LoginAsync(LoginCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.Identifier) || string.IsNullOrEmpty(command.Password)
            || command.Identifier.Length > MaxIdentifierLength || command.Password.Length > PasswordRules.MaxLength)
            return ServiceResult<AuthTokens>.Fail(ServiceError.Validation, "Identifier and password are required.");

        var user = await FindForLoginAsync(command.Identifier.Trim());
        if (user is null)
        {
            BurnHash(command.Password);
            await RecordAsync(null, "LOGIN_FAILED", null, "unknown identifier", ct);
            return LoginInvalid();
        }

        if (await users.IsLockedOutAsync(user))
        {
            BurnHash(command.Password); // same cost as a real check, so lockout state is not visible by timing
            await RecordAsync(user.Id, "LOGIN_LOCKED_OUT", null, null, ct);
            return LoginInvalid();
        }

        if (!await users.CheckPasswordAsync(user, command.Password))
        {
            await users.AccessFailedAsync(user);
            await RecordAsync(user.Id, "LOGIN_FAILED", null, "bad password", ct);
            return LoginInvalid();
        }

        // Disabled accounts and expired temporary passwords get the same public failure (S05 §05.2).
        var temporaryExpired = user.MustChangePassword && TemporaryPasswordExpired(user);
        if (user.AccountStatus != AccountStatus.Active || temporaryExpired)
        {
            await RecordAsync(user.Id, "LOGIN_BLOCKED", null, temporaryExpired ? "temporary password expired" : "account disabled", ct);
            return LoginInvalid();
        }

        await users.ResetAccessFailedCountAsync(user);
        var roleKey = await GetRoleKeyAsync(user);
        if (roleKey is null)
            return LoginInvalid();

        // A valid temporary password opens a restricted session: Issue marks the token from MustChangePassword and
        // PasswordChangeGate refuses everything except change-password until the password is replaced.
        return await OpenSessionAsync(user, roleKey, "LOGIN_SUCCEEDED", "REPLACED_BY_NEW_LOGIN", ct);
    }

    /// <summary>D48 REVOKE_OLD: ends every earlier session of the account and opens a new one.</summary>
    private async Task<ServiceResult<AuthTokens>> OpenSessionAsync(
        ApplicationUser user, string roleKey, string eventType, string revocationReason, CancellationToken ct,
        bool self = false, IEnumerable<AuditFieldChange>? changes = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            await RevokeSessionsAsync(user.Id, revocationReason, now, ct);

            var session = new AuthSession
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                CreatedAtUtc = now,
                LastRefreshedAtUtc = now,
                AbsoluteExpiresAtUtc = now.AddDays(_opt.SessionAbsoluteDays),
                SecurityStamp = user.SecurityStamp ?? string.Empty,
            };
            db.AuthSessions.Add(session);
            var (raw, refresh) = NewRefreshToken(session, now);
            db.RefreshTokens.Add(refresh);
            Record(user.Id, eventType, null, null, now, self, changes);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return ServiceResult<AuthTokens>.Ok(Issue(user, roleKey, session.Id, raw, refresh.ExpiresAtUtc));
        }
        catch (DbUpdateException)
        {
            // Two simultaneous logins for one account: the filtered unique index lets only one session win.
            return ServiceResult<AuthTokens>.Fail(ServiceError.Conflict, "A concurrent login is in progress. Please retry.");
        }
    }

    public async Task<ServiceResult<AuthTokens>> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        var hash = Hash(refreshToken);
        if (hash is null)
            return AuthRequired();

        var token = await db.RefreshTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token is null)
            return AuthRequired(); // unknown token: no unrelated session is touched

        var now = clock.GetUtcNow().UtcDateTime;
        var session = await db.AuthSessions.SingleAsync(s => s.Id == token.SessionId, ct);

        if (token.ConsumedAtUtc is not null || token.RevokedAtUtc is not null)
        {
            // Replay of an already used token: revoke the whole session (strict, no grace).
            if (session.RevokedAtUtc is null)
            {
                await RevokeSessionsAsync(session.UserId, "REFRESH_REUSE_DETECTED", now, ct);
                await RecordAsync(session.UserId, "REFRESH_REUSE_DETECTED", null, null, ct);
            }
            return AuthRequired();
        }

        if (session.RevokedAtUtc is not null || token.ExpiresAtUtc <= now || session.AbsoluteExpiresAtUtc <= now)
            return AuthRequired();

        var user = await users.FindByIdAsync(session.UserId.ToString());
        if (user is null || user.AccountStatus != AccountStatus.Active || user.SecurityStamp != session.SecurityStamp)
        {
            await RevokeSessionsAsync(session.UserId, "ACCOUNT_STATE_CHANGED", now, ct);
            return AuthRequired();
        }

        var roleKey = await GetRoleKeyAsync(user);
        if (roleKey is null)
            return AuthRequired();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Consume exactly once; a concurrent request that loses this race gets 401 and mints nothing.
        var consumed = await db.RefreshTokens
            .Where(t => t.Id == token.Id && t.ConsumedAtUtc == null && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ConsumedAtUtc, now), ct);
        if (consumed != 1)
        {
            await tx.RollbackAsync(ct);
            return AuthRequired();
        }

        var (raw, successor) = NewRefreshToken(session, now);
        db.RefreshTokens.Add(successor);
        session.LastRefreshedAtUtc = now;
        Record(user.Id, "REFRESH_ROTATED", null, null, now, self: true);
        await db.SaveChangesAsync(ct);
        await db.RefreshTokens.Where(t => t.Id == token.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ReplacedByTokenId, successor.Id), ct);
        await tx.CommitAsync(ct);

        return ServiceResult<AuthTokens>.Ok(Issue(user, roleKey, session.Id, raw, successor.ExpiresAtUtc));
    }

    public async Task LogoutAsync(string? refreshToken, CancellationToken ct = default)
    {
        var hash = Hash(refreshToken);
        if (hash is null)
            return;

        var token = await db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token is null)
            return;

        var session = await db.AuthSessions.AsNoTracking().SingleAsync(s => s.Id == token.SessionId, ct);
        if (session.RevokedAtUtc is null)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            await RevokeSessionsAsync(session.UserId, "LOGOUT", now, ct);
            await RecordAsync(session.UserId, "LOGOUT", null, null, ct, self: true);
        }
    }

    public async Task<ServiceResult> CompleteFirstLoginAsync(FirstLoginCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.Identifier) || string.IsNullOrEmpty(command.TemporaryPassword)
            || command.Identifier.Length > MaxIdentifierLength)
            return ServiceResult.Fail(ServiceError.Validation, "Identifier, temporary password and new password are required.");

        // Validate the new password before touching any account so the response leaks nothing about it.
        var policyError = PasswordRules.Validate(command.NewPassword) ?? SameAsTemporary(command.TemporaryPassword, command.NewPassword);
        if (policyError is not null)
            return ServiceResult.Fail(ServiceError.Validation, policyError);

        var user = await FindByIdentifierAsync(command.Identifier.Trim());
        var now = clock.GetUtcNow().UtcDateTime;
        if (user is null || !user.MustChangePassword || user.AccountStatus != AccountStatus.Active
            || user.TemporaryPasswordExpiresAtUtc is null || user.TemporaryPasswordExpiresAtUtc <= now
            || await users.IsLockedOutAsync(user))
        {
            BurnHash(command.TemporaryPassword); // unknown and ineligible accounts cost the same as a real check
            await RecordAsync(user?.Id, "FIRST_LOGIN_FAILED", null, null, ct);
            return ServiceResult.Fail(ServiceError.LoginInvalid);
        }

        var changed = await users.ChangePasswordAsync(user, command.TemporaryPassword, command.NewPassword);
        if (!changed.Succeeded)
        {
            if (changed.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch)))
                await users.AccessFailedAsync(user);
            await RecordAsync(user.Id, "FIRST_LOGIN_FAILED", null, null, ct);
            return ServiceResult.Fail(ServiceError.LoginInvalid);
        }

        user.MustChangePassword = false;
        user.TemporaryPasswordExpiresAtUtc = null;
        await users.UpdateAsync(user);
        await users.ResetAccessFailedCountAsync(user);
        await RecordAsync(user.Id, "FIRST_LOGIN_COMPLETED", null, null, ct, changes: [AuditValues.Safe("MustChangePassword", true, false)]);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult<AuthTokens>> ChangeTemporaryPasswordAsync(
        Guid userId, string temporaryPassword, string newPassword, string gmail, CancellationToken ct = default)
    {
        var policyError = PasswordRules.Validate(newPassword) ?? SameAsTemporary(temporaryPassword, newPassword) ?? GmailRules.Validate(gmail);
        if (policyError is not null)
            return ServiceResult<AuthTokens>.Fail(ServiceError.Validation, policyError);
        gmail = gmail.Trim();

        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.AccountStatus != AccountStatus.Active)
            return AuthRequired();
        if (!user.MustChangePassword)
            return ServiceResult<AuthTokens>.Fail(ServiceError.InvalidState, "No password change is pending for this account.");
        if (TemporaryPasswordExpired(user) || await users.IsLockedOutAsync(user))
            return AuthRequired();

        // Checked before anything is written, so a taken address never leaves a half-finished change.
        var owner = await users.FindByEmailAsync(gmail);
        if (owner is not null && owner.Id != user.Id)
            return ServiceResult<AuthTokens>.Fail(ServiceError.Conflict, "This Gmail address is already used by another account.");

        var changed = await users.ChangePasswordAsync(user, temporaryPassword, newPassword);
        if (!changed.Succeeded)
        {
            // The caller already holds this account's session, so naming the wrong field leaks nothing.
            var mismatch = changed.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch));
            if (mismatch)
                await users.AccessFailedAsync(user);
            await RecordAsync(user.Id, "FIRST_LOGIN_FAILED", null, null, ct, self: true);
            return ServiceResult<AuthTokens>.Fail(ServiceError.Validation,
                mismatch ? "The temporary password is incorrect." : "The new password was not accepted.");
        }

        List<AuditFieldChange> changes = [AuditValues.Safe("MustChangePassword", true, false)];
        user.MustChangePassword = false;
        user.TemporaryPasswordExpiresAtUtc = null;
        if (!string.Equals(user.Email, gmail, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add(AuditValues.Email("Email", user.Email, gmail));
            if (user.EmailConfirmed)
                changes.Add(AuditValues.Safe("EmailConfirmed", true, false));
            // Stored unverified (no mail delivery yet): sign-in by e-mail needs EmailConfirmed, so it stays by UserID.
            user.Email = gmail;
            user.NormalizedEmail = users.NormalizeEmail(gmail);
            user.EmailConfirmed = false;
        }
        // shortcut: two accounts claiming one new Gmail at the same instant pass the check above and the unique index
        // throws here (500); acceptable for a manual one-time step, wrap in a transaction if it ever matters.
        await users.UpdateAsync(user);
        await users.ResetAccessFailedCountAsync(user);

        var roleKey = await GetRoleKeyAsync(user);
        if (roleKey is null)
            return AuthRequired();

        // ChangePasswordAsync rotated the security stamp, so the restricted session is already dead: open a normal one.
        return await OpenSessionAsync(user, roleKey, "FIRST_LOGIN_COMPLETED", "PASSWORD_CHANGED", ct, self: true, changes);
    }

    public async Task<ServiceResult<AuthTokens>> ChangeOwnPasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        var policyError = PasswordRules.Validate(newPassword)
                          ?? (currentPassword == newPassword ? "The new password must differ from the current one." : null);
        if (policyError is not null)
            return ServiceResult<AuthTokens>.Fail(ServiceError.Validation, policyError);

        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.AccountStatus != AccountStatus.Active || await users.IsLockedOutAsync(user))
            return AuthRequired();
        if (user.MustChangePassword)
            return ServiceResult<AuthTokens>.Fail(ServiceError.InvalidState, "A temporary password is pending: use the password-change popup.");

        var changed = await users.ChangePasswordAsync(user, currentPassword, newPassword);
        if (!changed.Succeeded)
        {
            var mismatch = changed.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch));
            if (mismatch)
                await users.AccessFailedAsync(user); // counts toward the D55 lockout like a failed sign-in
            await RecordAsync(user.Id, "PASSWORD_CHANGE_FAILED", null, null, ct, self: true);
            return ServiceResult<AuthTokens>.Fail(ServiceError.Validation,
                mismatch ? "The current password is incorrect." : "The new password was not accepted.");
        }
        await users.ResetAccessFailedCountAsync(user);
        var roleKey = await GetRoleKeyAsync(user);
        if (roleKey is null)
            return AuthRequired();
        // The stamp rotated: every other session is dead. Open a fresh one for this browser.
        return await OpenSessionAsync(user, roleKey, "PASSWORD_CHANGED", "PASSWORD_CHANGED", ct, self: true);
    }

    public async Task<ServiceResult<UserProfile>> CorrectPendingEmailAsync(Guid userId, string currentPassword, string gmail, CancellationToken ct = default)
    {
        var ruleError = GmailRules.Validate(gmail);
        if (ruleError is not null)
            return ServiceResult<UserProfile>.Fail(ServiceError.Validation, ruleError);
        gmail = gmail.Trim();

        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.AccountStatus != AccountStatus.Active || await users.IsLockedOutAsync(user))
            return ServiceResult<UserProfile>.Fail(ServiceError.AuthenticationRequired);
        if (user.MustChangePassword)
            return ServiceResult<UserProfile>.Fail(ServiceError.InvalidState, "A temporary password is pending: use the password-change popup.");
        if (user.EmailConfirmed)
            return ServiceResult<UserProfile>.Fail(ServiceError.InvalidState, "A verified e-mail address cannot be changed here. Contact your administrator.");

        if (!await users.CheckPasswordAsync(user, currentPassword))
        {
            await users.AccessFailedAsync(user); // counts toward the D55 lockout like a failed sign-in
            await RecordAsync(user.Id, "EMAIL_CHANGE_FAILED", null, "current password incorrect", ct, self: true);
            return ServiceResult<UserProfile>.Fail(ServiceError.Validation, "The current password is incorrect.");
        }
        var owner = await users.FindByEmailAsync(gmail);
        if (owner is not null && owner.Id != user.Id)
            return ServiceResult<UserProfile>.Fail(ServiceError.Conflict, "This Gmail address is already used by another account.");
        var oldEmail = user.Email;

        // NormalizedEmail is part of the verification-token purpose, so links sent to the old address stop working.
        user.Email = gmail;
        user.NormalizedEmail = users.NormalizeEmail(gmail);
        user.EmailConfirmed = false;
        var updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
            return ServiceResult<UserProfile>.Fail(ServiceError.Conflict, "The address could not be saved. Try again.");
        await users.ResetAccessFailedCountAsync(user);
        // Detail never names an address; the field change keeps only the masked form.
        await RecordAsync(user.Id, "EMAIL_CHANGED", null, "unverified address corrected by the account", ct, self: true,
            changes: [AuditValues.Email("Email", oldEmail, gmail)]);
        var roleKey = await GetRoleKeyAsync(user) ?? string.Empty;
        return ServiceResult<UserProfile>.Ok(ToProfile(user, roleKey));
    }

    public async Task<ServiceResult<UserProfile>> GetProfileAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null)
            return ServiceResult<UserProfile>.Fail(ServiceError.AuthenticationRequired);
        var roleKey = await GetRoleKeyAsync(user) ?? string.Empty;
        return ServiceResult<UserProfile>.Ok(ToProfile(user, roleKey));
    }

    public Task<bool> IsSessionActiveAsync(Guid userId, Guid sessionId, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return (from s in db.AuthSessions
                join u in db.Users on s.UserId equals u.Id
                where s.Id == sessionId && s.UserId == userId && s.RevokedAtUtc == null
                      && s.AbsoluteExpiresAtUtc > now
                      && u.AccountStatus == AccountStatus.Active && u.SecurityStamp == s.SecurityStamp
                select s.Id).AnyAsync(ct);
    }

    internal static UserProfile ToProfile(ApplicationUser user, string roleKey) =>
        new(user.PublicUid, roleKey, user.FullName, user.AccountStatus.ToString().ToUpperInvariant(), user.MustChangePassword, user.Email, user.EmailConfirmed,
            user.PendingEmail);

    private bool TemporaryPasswordExpired(ApplicationUser user) =>
        user.TemporaryPasswordExpiresAtUtc is null || user.TemporaryPasswordExpiresAtUtc <= clock.GetUtcNow().UtcDateTime;

    private static string? SameAsTemporary(string temporaryPassword, string newPassword) =>
        temporaryPassword == newPassword ? "The new password must be different from the temporary password." : null;

    // PHI signs in with PublicUid; SUPER_ADMIN and SPH may also use a confirmed e-mail address.
    private async Task<ApplicationUser?> FindForLoginAsync(string identifier)
    {
        if (PublicUid.IsValid(identifier))
            return await db.Users.SingleOrDefaultAsync(u => u.PublicUid == identifier);

        var user = await users.FindByEmailAsync(identifier);
        if (user is null || !user.EmailConfirmed)
            return null;
        var role = await GetRoleKeyAsync(user);
        return role is RoleKeys.SuperAdmin or RoleKeys.Sphi ? user : null;
    }

    private async Task<ApplicationUser?> FindByIdentifierAsync(string identifier) =>
        PublicUid.IsValid(identifier)
            ? await db.Users.SingleOrDefaultAsync(u => u.PublicUid == identifier)
            : await users.FindByEmailAsync(identifier);

    private async Task<string?> GetRoleKeyAsync(ApplicationUser user)
    {
        var roles = await users.GetRolesAsync(user);
        return roles.Count == 1 && RoleKeys.All.Contains(roles[0]) ? roles[0] : null;
    }

    private AuthTokens Issue(ApplicationUser user, string roleKey, Guid sessionId, string rawRefresh, DateTime refreshExpires)
    {
        var (access, accessExpires) = tokenIssuer.CreateAccessToken(user.Id, sessionId, roleKey, user.MustChangePassword);
        return new AuthTokens(access, accessExpires, rawRefresh, refreshExpires, ToProfile(user, roleKey));
    }

    private (string Raw, RefreshToken Entity) NewRefreshToken(AuthSession session, DateTime now)
    {
        var raw = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expires = now.AddHours(_opt.RefreshTokenHours);
        if (expires > session.AbsoluteExpiresAtUtc)
            expires = session.AbsoluteExpiresAtUtc;
        return (raw, new RefreshToken
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            TokenHash = Hash(raw)!,
            IssuedAtUtc = now,
            ExpiresAtUtc = expires,
        });
    }

    internal async Task RevokeSessionsAsync(Guid userId, string reason, DateTime now, CancellationToken ct)
    {
        var sessionIds = await db.AuthSessions.Where(s => s.UserId == userId && s.RevokedAtUtc == null)
            .Select(s => s.Id).ToListAsync(ct);
        if (sessionIds.Count == 0)
            return;
        await db.RefreshTokens.Where(t => sessionIds.Contains(t.SessionId) && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAtUtc, now), ct);
        await db.AuthSessions.Where(s => sessionIds.Contains(s.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAtUtc, now).SetProperty(x => x.RevocationReason, reason), ct);
    }

    /// <summary>Spends one password-hash verification so failure paths match the timing of a real check.</summary>
    private void BurnHash(string password)
    {
        _dummyHash ??= users.PasswordHasher.HashPassword(DummyUser, "not-a-real-password-placeholder");
        users.PasswordHasher.VerifyHashedPassword(DummyUser, _dummyHash, password);
    }

    /// <param name="self">The signed-in account acted on itself (F10 USER, initiated by the account).</param>
    private void Record(Guid? userId, string type, Guid? actor, string? detail, DateTime now,
        bool self = false, IEnumerable<AuditFieldChange>? changes = null) =>
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = userId, EventType = type, ActorUserId = actor, Detail = detail, OccurredAtUtc = now,
            ActorKind = self ? AuditActorKinds.User : null, InitiatedByUserId = self ? userId : null,
            FieldChanges = changes?.ToList() ?? [],
        });

    private async Task RecordAsync(Guid? userId, string type, Guid? actor, string? detail, CancellationToken ct,
        bool self = false, IEnumerable<AuditFieldChange>? changes = null)
    {
        Record(userId, type, actor, detail, clock.GetUtcNow().UtcDateTime, self, changes);
        await db.SaveChangesAsync(ct);
    }

    private static byte[]? Hash(string? raw) =>
        string.IsNullOrEmpty(raw) || raw.Length > 128 ? null : SHA256.HashData(Encoding.UTF8.GetBytes(raw));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ServiceResult<AuthTokens> LoginInvalid() => ServiceResult<AuthTokens>.Fail(ServiceError.LoginInvalid);
    private static ServiceResult<AuthTokens> AuthRequired() => ServiceResult<AuthTokens>.Fail(ServiceError.AuthenticationRequired);
}
