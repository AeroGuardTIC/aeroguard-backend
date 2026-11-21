using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AeroGuard.Api.Controllers;

public record LoginRequest(string? Identifier, string? Password);
public record FirstLoginRequest(string? Identifier, string? TemporaryPassword, string? NewPassword);
public record ChangePasswordRequest(string? CurrentPassword, string? NewPassword, string? Email);
public record AuthResponse(string AccessToken, DateTime AccessTokenExpiresAtUtc, string TokenType, UserProfile User);

[ApiController]
[Route("api/v1/auth")]
public class AuthController(IAuthService auth) : ControllerBase
{
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await auth.LoginAsync(new LoginCommand(request.Identifier ?? "", request.Password ?? ""), ct);
        return Issue(result);
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> Refresh(CancellationToken ct)
    {
        NoStore();
        if (!AuthCookies.CsrfValid(Request))
            return CsrfRejected();
        var token = AuthCookies.ReadRefresh(Request);
        if (string.IsNullOrEmpty(token))
            return ApiProblems.From(Business.Common.ServiceError.AuthenticationRequired);
        var result = await auth.RefreshAsync(token, ct);
        if (!result.Succeeded)
            AuthCookies.Clear(Response);
        return Issue(result);
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        NoStore();
        if (!AuthCookies.CsrfValid(Request))
            return CsrfRejected();
        await auth.LogoutAsync(AuthCookies.ReadRefresh(Request), ct);
        AuthCookies.Clear(Response);
        return NoContent();
    }

    [HttpPost("first-login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> FirstLogin(FirstLoginRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await auth.CompleteFirstLoginAsync(
            new FirstLoginCommand(request.Identifier ?? "", request.TemporaryPassword ?? "", request.NewPassword ?? ""), ct);
        return result.Succeeded ? NoContent() : ApiProblems.From(result.Error, result.Detail);
    }

    /// <summary>The one call a temporary-password session may make: replace the password, receive a normal session.</summary>
    [HttpPost("change-password")]
    [AllowPasswordChangePending]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await auth.ChangeTemporaryPasswordAsync(User.GetUserId(), request.CurrentPassword ?? "", request.NewPassword ?? "", request.Email ?? "", ct);
        return Issue(result);
    }

    /// <summary>Profile &amp; Security password change for a normal (non-temporary) session.</summary>
    [HttpPost("password")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> ChangeOwnPassword(ChangePasswordRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await auth.ChangeOwnPasswordAsync(User.GetUserId(), request.CurrentPassword ?? "", request.NewPassword ?? "", ct);
        return Issue(result);
    }

    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        NoStore();
        var result = await auth.GetProfileAsync(User.GetUserId(), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result.Error);
    }

    private IActionResult Issue(Business.Common.ServiceResult<AuthTokens> result)
    {
        if (!result.Succeeded || result.Value is null)
            return ApiProblems.From(result.Error, result.Detail);
        var t = result.Value;
        AuthCookies.Issue(Response, t.RefreshToken, t.RefreshTokenExpiresAtUtc);
        return Ok(new AuthResponse(t.AccessToken, t.AccessTokenExpiresAtUtc, "Bearer", t.User));
    }

    private static ObjectResult CsrfRejected() =>
        ApiProblems.Create(StatusCodes.Status403Forbidden, "CSRF_REJECTED", "CSRF validation failed", null);

    private void NoStore() => Response.Headers.CacheControl = "no-store";
}
