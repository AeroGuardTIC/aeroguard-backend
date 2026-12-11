using AeroGuard.Api.Infrastructure;
using AeroGuard.Business.Auth;
using Microsoft.AspNetCore.Authorization;

namespace AeroGuard.Api.Security;

/// <summary>I-F4: marks the authenticated endpoints an account with an unverified e-mail may still call.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AllowEmailVerificationPendingAttribute : Attribute;

public static class EmailVerificationGateMiddleware
{
    public const string ErrorCode = "EMAIL_VERIFICATION_REQUIRED";

    /// <summary>
    /// When the gate is active, a signed-in account whose e-mail is not verified (and has no automatic exception) is
    /// refused everywhere except anonymous endpoints (refresh, logout, link redemption, self-service recovery) and
    /// those marked <see cref="AllowEmailVerificationPendingAttribute"/> (me, verification, own address correction,
    /// temporary-password change). Deny by default, like <see cref="PasswordChangeGate"/>.
    /// </summary>
    public static IApplicationBuilder UseEmailVerificationGate(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var metadata = context.GetEndpoint()?.Metadata;
        var open = metadata is null
                   || metadata.GetMetadata<IAllowAnonymous>() is not null
                   || metadata.GetMetadata<AllowEmailVerificationPendingAttribute>() is not null;
        if (!open && context.User.Identity?.IsAuthenticated == true)
        {
            var gate = context.RequestServices.GetRequiredService<IEmailVerificationGate>();
            if (gate.Active && await gate.IsRestrictedAsync(context.User.GetUserId(), context.RequestAborted))
            {
                await ApiProblems.WriteAsync(context, StatusCodes.Status403Forbidden, ErrorCode, "E-mail verification required");
                return;
            }
        }

        await next(context);
    });
}
