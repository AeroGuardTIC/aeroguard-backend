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

        // Disabled or onboarding-pending accounts get the same public failure (S05 §05.2).
        if (user.AccountStatus != AccountStatus.Active || user.MustChangePassword)
        {
            await RecordAsync(user.Id, "LOGIN_BLOCKED", null, user.MustChangePassword ? "onboarding pending" : "account disabled", ct);
            return LoginInvalid();
        }

        await users.ResetAccessFailedCountAsync(user);
        var roleKey = await GetRoleKeyAsync(user);
        if (roleKey is null)
            return LoginInvalid();

        var now = clock.GetUtcNow().UtcDateTime;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // D48 REVOKE_OLD: a new login ends every earlier session of this account.
            await RevokeSessionsAsync(user.Id, "REPLACED_BY_NEW_LOGIN", now, ct);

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
            Record(user.Id, "LOGIN_SUCCEEDED", null, null, now);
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
        Record(user.Id, "REFRESH_ROTATED", null, null, now);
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
            await RecordAsync(session.UserId, "LOGOUT", null, null, ct);
        }
    }

    public async Task<ServiceResult> CompleteFirstLoginAsync(FirstLoginCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.Identifier) || string.IsNullOrEmpty(command.TemporaryPassword)
            || command.Identifier.Length > MaxIdentifierLength)
            return ServiceResult.Fail(ServiceError.Validation, "Identifier, temporary password and new password are required.");

        // Validate the new password before touching any account so the response leaks nothing about it.
        var policyError = PasswordRules.Validate(command.NewPassword);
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
        await RecordAsync(user.Id, "FIRST_LOGIN_COMPLETED", null, null, ct);
        return ServiceResult.Ok();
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
        new(user.PublicUid, roleKey, user.FullName, user.AccountStatus.ToString().ToUpperInvariant());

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
        var (access, accessExpires) = tokenIssuer.CreateAccessToken(user.Id, sessionId, roleKey);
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

    private void Record(Guid? userId, string type, Guid? actor, string? detail, DateTime now) =>
        db.AccountSecurityEvents.Add(new AccountSecurityEvent
        {
            UserId = userId, EventType = type, ActorUserId = actor, Detail = detail, OccurredAtUtc = now,
        });

    private async Task RecordAsync(Guid? userId, string type, Guid? actor, string? detail, CancellationToken ct)
    {
        Record(userId, type, actor, detail, clock.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
    }

    private static byte[]? Hash(string? raw) =>
        string.IsNullOrEmpty(raw) || raw.Length > 128 ? null : SHA256.HashData(Encoding.UTF8.GetBytes(raw));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ServiceResult<AuthTokens> LoginInvalid() => ServiceResult<AuthTokens>.Fail(ServiceError.LoginInvalid);
    private static ServiceResult<AuthTokens> AuthRequired() => ServiceResult<AuthTokens>.Fail(ServiceError.AuthenticationRequired);
}
