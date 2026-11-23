namespace AeroGuard.Api.Security;

/// <summary>
/// Baseline security headers on every response (QA finding F1, 2026-11-20). The API never serves HTML, so its CSP
/// forbids everything and it may not be framed. API responses are not cached unless an endpoint says otherwise
/// (operational and evidence data). Headers an endpoint already set are left alone.
/// </summary>
public static class SecurityHeaders
{
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        context.Response.OnStarting(() =>
        {
            var h = context.Response.Headers;
            h.TryAdd("X-Content-Type-Options", "nosniff");
            h.TryAdd("X-Frame-Options", "DENY");
            h.TryAdd("Referrer-Policy", "no-referrer");
            h.TryAdd("Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'");
            // same-site, not same-origin: the UI may be served from a sibling host of the API in production.
            h.TryAdd("Cross-Origin-Resource-Policy", "same-site");
            h.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");
            if (context.Request.Path.StartsWithSegments("/api"))
                h.TryAdd("Cache-Control", "no-store");
            return Task.CompletedTask;
        });
        await next(context);
    });
}
