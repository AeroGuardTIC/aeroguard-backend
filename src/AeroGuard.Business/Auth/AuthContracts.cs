using AeroGuard.Business.Common;

namespace AeroGuard.Business.Auth;

public record LoginCommand(string Identifier, string Password);

public record FirstLoginCommand(string Identifier, string TemporaryPassword, string NewPassword);

public record UserProfile(string PublicUid, string RoleKey, string DisplayName, string AccountStatus);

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
    Task<ServiceResult<UserProfile>> GetProfileAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Per-request check (D48): session live, user active, security stamp unchanged.</summary>
    Task<bool> IsSessionActiveAsync(Guid userId, Guid sessionId, CancellationToken ct = default);
}

/// <summary>Issues short-lived access tokens. Implemented in the API layer (JWT).</summary>
public interface ITokenIssuer
{
    (string Token, DateTime ExpiresAtUtc) CreateAccessToken(Guid userId, Guid sessionId, string roleKey);
}

public class AuthOptions
{
    public const string Section = "Auth";
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenHours { get; set; } = 8;      // idle window: each refresh slides it
    public int SessionAbsoluteDays { get; set; } = 7;    // hard cap regardless of refresh
}
