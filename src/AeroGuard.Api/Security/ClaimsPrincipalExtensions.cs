using System.Security.Claims;

namespace AeroGuard.Api.Security;

public static class ClaimsPrincipalExtensions
{
    /// <summary>Internal user GUID from the validated access token. Only reachable on authenticated endpoints.</summary>
    public static Guid GetUserId(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(AeroGuardClaims.Subject), out var id) ? id : Guid.Empty;
}

public static class RateLimitPolicies
{
    public const string Auth = "auth";
    public const string Places = "places";
}
