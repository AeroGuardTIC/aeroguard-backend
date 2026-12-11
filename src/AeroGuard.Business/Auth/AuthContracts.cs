using AeroGuard.Business.Common;

namespace AeroGuard.Business.Auth;

public record LoginCommand(string Identifier, string Password);

public record FirstLoginCommand(string Identifier, string TemporaryPassword, string NewPassword);

/// <param name="MustChangePassword">True while the account still has its temporary password: the session can only replace it.</param>
/// <param name="Email">The account's own e-mail, if any (prefills the Gmail field of the password-change popup).</param>
/// <param name="PendingEmail">F4: a requested new address still waiting for its confirmation link (not usable until confirmed).</param>
/// <param name="EmailVerificationRequired">I-F4: the gate is active and this account must verify its e-mail before anything else.</param>
public record UserProfile(string PublicUid, string RoleKey, string DisplayName, string AccountStatus, bool MustChangePassword, string? Email, bool EmailVerified = false,
    string? PendingEmail = null, bool EmailVerificationRequired = false);

/// <summary>Result of login/refresh. RefreshToken is raw and must only travel in the HttpOnly cookie.</summary>
public record AuthTokens(
    string AccessToken,
    DateTime AccessTokenExpiresAtUtc,
    string RefreshToken,
    DateTime RefreshTokenExpiresAtUtc,
    UserProfile User);

public interface IAuthService
{
    Task<ServiceResult<AuthTokens>> LoginAsync(LoginCommand command, CancellationToken ct = default);
    Task<ServiceResult<AuthTokens>> RefreshAsync(string refreshToken, CancellationToken ct = default);
    Task LogoutAsync(string? refreshToken, CancellationToken ct = default);
    Task<ServiceResult> CompleteFirstLoginAsync(FirstLoginCommand command, CancellationToken ct = default);

    /// <summary>Replaces the temporary password and records the Gmail address from inside the restricted session, then opens a normal session.</summary>
    Task<ServiceResult<AuthTokens>> ChangeTemporaryPasswordAsync(Guid userId, string temporaryPassword, string newPassword, string gmail, CancellationToken ct = default);

    /// <summary>Profile &amp; Security: a normal account changes its own password (D56 rules), other sessions end, a new one opens.</summary>
    Task<ServiceResult<AuthTokens>> ChangeOwnPasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken ct = default);

    /// <summary>F-plan #8: the account corrects its own still-unverified address after re-proving the current password.
    /// The address stays unverified. A verified address cannot be changed here (that needs pending-address storage).</summary>
    Task<ServiceResult<UserProfile>> CorrectPendingEmailAsync(Guid userId, string currentPassword, string gmail, CancellationToken ct = default);

    Task<ServiceResult<UserProfile>> GetProfileAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Per-request check (D48): session live, user active, security stamp unchanged.</summary>
    Task<bool> IsSessionActiveAsync(Guid userId, Guid sessionId, CancellationToken ct = default);
}

/// <summary>Issues short-lived access tokens. Implemented in the API layer (JWT).</summary>
public interface ITokenIssuer
{
    /// <param name="passwordChangeRequired">Marks the token as a temporary-password session (see PasswordChangeGate).</param>
    (string Token, DateTime ExpiresAtUtc) CreateAccessToken(Guid userId, Guid sessionId, string roleKey, bool passwordChangeRequired);
}

public class AuthOptions
{
    public const string Section = "Auth";
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenHours { get; set; } = 8;      // idle window: each refresh slides it
    public int SessionAbsoluteDays { get; set; } = 7;    // hard cap regardless of refresh
}
