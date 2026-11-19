using System.Security.Claims;
using System.Text;
using AeroGuard.Business.Auth;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AeroGuard.Api.Security;

public class JwtOptions
{
    public const string Section = "Jwt";
    public string Issuer { get; set; } = "aeroguard-api";
    public string Audience { get; set; } = "aeroguard-web";

    /// <summary>HMAC-SHA256 key, at least 32 bytes. Supplied via user-secrets/environment only.</summary>
    public string SigningKey { get; set; } = string.Empty;

    public SymmetricSecurityKey GetKey()
    {
        var bytes = Encoding.UTF8.GetBytes(SigningKey);
        if (bytes.Length < 32)
            throw new InvalidOperationException("Jwt:SigningKey must be configured with at least 32 bytes (user-secrets/environment).");
        return new SymmetricSecurityKey(bytes);
    }
}

public static class AeroGuardClaims
{
    public const string Subject = "sub";
    public const string Session = "sid";
    public const string Role = "role";
    /// <summary>Present ("true") only on a session opened with a temporary password.</summary>
    public const string PasswordChangeRequired = "pcr";
}

/// <summary>Short-lived access tokens with minimal claims (sub, sid, role, jti); held in client memory only.</summary>
public class JwtTokenIssuer(IOptions<JwtOptions> jwt, IOptions<AuthOptions> auth, TimeProvider clock) : ITokenIssuer
{
    private readonly JsonWebTokenHandler _handler = new();

    public (string Token, DateTime ExpiresAtUtc) CreateAccessToken(Guid userId, Guid sessionId, string roleKey, bool passwordChangeRequired)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var expires = now.AddMinutes(auth.Value.AccessTokenMinutes);
        var options = jwt.Value;
        var claims = new List<Claim>
        {
            new(AeroGuardClaims.Subject, userId.ToString()),
            new(AeroGuardClaims.Session, sessionId.ToString()),
            new(AeroGuardClaims.Role, roleKey),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };
        if (passwordChangeRequired)
            claims.Add(new Claim(AeroGuardClaims.PasswordChangeRequired, "true"));
        var token = _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            Subject = new ClaimsIdentity(claims),
            NotBefore = now,
            IssuedAt = now,
            Expires = expires,
            SigningCredentials = new SigningCredentials(options.GetKey(), SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }
}
