using System.Security.Cryptography;
using System.Text;

namespace AeroGuard.Api.Security;

/// <summary>
/// Refresh token: HttpOnly + Secure + SameSite=Strict cookie scoped to /api/v1/auth (never in JSON or JS storage).
/// CSRF: double-submit token. A readable cookie whose value must be echoed in the X-CSRF-Token header
/// on cookie-authenticated calls (refresh, logout).
/// </summary>
public static class AuthCookies
{
    public const string RefreshCookie = "__Secure-ag_rt";
    public const string CsrfCookie = "__Secure-ag_csrf";
    public const string CsrfHeader = "X-CSRF-Token";
    private const string RefreshPath = "/api/v1/auth";

    public static void Issue(HttpResponse response, string refreshToken, DateTime refreshExpiresUtc)
    {
        response.Cookies.Append(RefreshCookie, refreshToken, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = RefreshPath,
            Expires = refreshExpiresUtc, IsEssential = true,
        });
        var csrf = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        response.Cookies.Append(CsrfCookie, csrf, new CookieOptions
        {
            HttpOnly = false, Secure = true, SameSite = SameSiteMode.Strict, Path = "/",
            Expires = refreshExpiresUtc, IsEssential = true,
        });
    }

    public static void Clear(HttpResponse response)
    {
        response.Cookies.Delete(RefreshCookie, new CookieOptions { Secure = true, SameSite = SameSiteMode.Strict, Path = RefreshPath, HttpOnly = true });
        response.Cookies.Delete(CsrfCookie, new CookieOptions { Secure = true, SameSite = SameSiteMode.Strict, Path = "/" });
    }

    public static string? ReadRefresh(HttpRequest request) => request.Cookies[RefreshCookie];

    public static bool CsrfValid(HttpRequest request)
    {
        var cookie = request.Cookies[CsrfCookie];
        var header = request.Headers[CsrfHeader].ToString();
        if (string.IsNullOrEmpty(cookie) || string.IsNullOrEmpty(header) || cookie.Length != header.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(cookie), Encoding.ASCII.GetBytes(header));
    }
}
