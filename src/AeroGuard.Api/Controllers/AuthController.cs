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
public record ForgotPasswordRequest(string? Identifier);
public record ResetPasswordRequest(string? PublicUid, string? Token, string? NewPassword);
public record ConfirmEmailRequest(string? PublicUid, string? Token);
public record CorrectEmailRequest(string? CurrentPassword, string? Email);
public record AuthResponse(string AccessToken, DateTime AccessTokenExpiresAtUtc, string TokenType, UserProfile User);

[ApiController]
[Route("api/v1/auth")]
public class AuthController(IAuthService auth, IAccountRecoveryService recovery, Microsoft.Extensions.Options.IOptions<EmailOptions> email,
    IEmailVerificationGate verificationGate) : ControllerBase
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
    [AllowEmailVerificationPending] // first login records the address here (unverified)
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

    /// <summary>Whether e-mail recovery is switched on (server configuration only, never account data).</summary>
    [HttpGet("recovery")]
    [AllowAnonymous]
    public IActionResult RecoveryAvailability() =>
        Ok(new { emailRecovery = email.Value.Mode == EmailOptions.ModeSmtp && email.Value.Validate() is null });

    /// <summary>AUTH-SMTP: always 202 with the same body, whether or not the account exists or is eligible.</summary>
    [HttpPost("password-reset/request")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> RequestPasswordReset(ForgotPasswordRequest request, CancellationToken ct)
    {
        NoStore();
        await recovery.RequestPasswordResetAsync(request.Identifier ?? "", ct);
        return Accepted(new { message = "If this account can be recovered by e-mail, a reset link has been sent to its verified address." });
    }

    [HttpPost("password-reset/confirm")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await recovery.ResetPasswordAsync(request.PublicUid ?? "", request.Token ?? "", request.NewPassword ?? "", ct);
        return result.Succeeded ? NoContent() : ApiProblems.From(result.Error, result.Detail);
    }

    /// <summary>Sends a verification link to the signed-in user's own (unverified) address.</summary>
    [HttpPost("email/verification")]
    [AllowEmailVerificationPending]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> SendEmailVerification(CancellationToken ct)
    {
        NoStore();
        var result = await recovery.SendEmailVerificationAsync(User.GetUserId(), ct);
        return result.Succeeded ? Accepted() : ApiProblems.From(result.Error, result.Detail);
    }

    /// <summary>F-plan #8: correct the signed-in user's own still-unverified address (current password required).</summary>
    [HttpPost("email")]
    [AllowEmailVerificationPending]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> CorrectPendingEmail(CorrectEmailRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await auth.CorrectPendingEmailAsync(User.GetUserId(), request.CurrentPassword ?? "", request.Email ?? "", ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result.Error, result.Detail);
    }

    /// <summary>F4: a verified account asks to move to a new address (current password required); a link goes to the new one.</summary>
    [HttpPost("email/change")]
    [AllowEmailVerificationPending]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> RequestEmailChange(CorrectEmailRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await recovery.RequestEmailChangeAsync(User.GetUserId(), request.CurrentPassword ?? "", request.Email ?? "", ct);
        return result.Succeeded ? Accepted(result.Value) : ApiProblems.From(result.Error, result.Detail);
    }

    /// <summary>F4: the link from the new mailbox makes it the account's verified address; every session ends.</summary>
    [HttpPost("email/change/confirm")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> ConfirmEmailChange(ConfirmEmailRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await recovery.ConfirmEmailChangeAsync(request.PublicUid ?? "", request.Token ?? "", ct);
        return result.Succeeded ? NoContent() : ApiProblems.From(result.Error, result.Detail);
    }

    [HttpPost("email/confirm")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> ConfirmEmail(ConfirmEmailRequest request, CancellationToken ct)
    {
        NoStore();
        var result = await recovery.ConfirmEmailAsync(request.PublicUid ?? "", request.Token ?? "", ct);
        return result.Succeeded ? NoContent() : ApiProblems.From(result.Error, result.Detail);
    }

    [HttpGet("me")]
    [AllowEmailVerificationPending]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        NoStore();
        var result = await auth.GetProfileAsync(User.GetUserId(), ct);
        if (!result.Succeeded)
            return ApiProblems.From(result.Error);
        return Ok(result.Value! with { EmailVerificationRequired = await verificationGate.IsRestrictedAsync(User.GetUserId(), ct) });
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
