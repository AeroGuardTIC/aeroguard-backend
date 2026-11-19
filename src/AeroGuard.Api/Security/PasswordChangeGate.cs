using AeroGuard.Api.Infrastructure;
using Microsoft.AspNetCore.Authorization;

namespace AeroGuard.Api.Security;

/// <summary>Marks the only authenticated endpoints a temporary-password session may call.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AllowPasswordChangePendingAttribute : Attribute;

public static class PasswordChangeGate
{
    public const string ErrorCode = "PASSWORD_CHANGE_REQUIRED";

    /// <summary>
    /// A session opened with a temporary password carries the "pcr" claim. It is refused on every endpoint except
    /// anonymous ones and those marked <see cref="AllowPasswordChangePendingAttribute"/>. Deny by default: a new
    /// endpoint is closed to such sessions unless it opts in. Runs after authentication, before authorization,
    /// because [Authorize(Roles = ...)] does not combine with the default policy.
    /// </summary>
    public static IApplicationBuilder UsePasswordChangeGate(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var metadata = context.GetEndpoint()?.Metadata;
        var open = metadata?.GetMetadata<IAllowAnonymous>() is not null
                   || metadata?.GetMetadata<AllowPasswordChangePendingAttribute>() is not null;
        if (!open && context.User.HasClaim(AeroGuardClaims.PasswordChangeRequired, "true"))
        {
            await ApiProblems.WriteAsync(context, StatusCodes.Status403Forbidden, ErrorCode, "Password change required");
            return;
        }

        await next(context);
    });
}
