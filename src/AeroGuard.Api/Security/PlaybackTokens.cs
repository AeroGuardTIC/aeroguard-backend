using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace AeroGuard.Api.Security;

/// <summary>
/// Short-lived, signed, encrypted media playback tokens. A browser &lt;video&gt; element cannot send the in-memory
/// Bearer token, so the API issues one of these to an authenticated user and the stream endpoint accepts it instead.
/// The token binds media ID + user ID + session ID + expiry; the stream endpoint re-checks that the session is still
/// active (logout revokes playback at once) and that the user can still see the media.
/// </summary>
public class PlaybackTokens(IDataProtectionProvider provider, TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);
    private readonly ITimeLimitedDataProtector _protector =
        provider.CreateProtector("AeroGuard.MediaPlayback.v1").ToTimeLimitedDataProtector();

    public (string Token, DateTime ExpiresAtUtc) Issue(Guid mediaId, Guid userId, Guid sessionId)
    {
        var expires = clock.GetUtcNow().Add(Lifetime);
        return (_protector.Protect($"{mediaId:N}|{userId:N}|{sessionId:N}", expires), expires.UtcDateTime);
    }

    /// <summary>The user and session the token was issued to, or null when it is invalid, expired or for another media item.</summary>
    public (Guid UserId, Guid SessionId)? Validate(string? token, Guid mediaId)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 2048)
            return null;
        try
        {
            var parts = _protector.Unprotect(token, out var expires).Split('|');
            if (expires < clock.GetUtcNow() || parts.Length != 3 || parts[0] != mediaId.ToString("N"))
                return null;
            return Guid.TryParseExact(parts[1], "N", out var userId) && Guid.TryParseExact(parts[2], "N", out var sessionId)
                ? (userId, sessionId)
                : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
