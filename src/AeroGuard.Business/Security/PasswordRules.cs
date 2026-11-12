using System.Security.Cryptography;

namespace AeroGuard.Business.Security;

/// <summary>D56: length-based policy (min 15, accept long passphrases) plus a common-password blocklist.</summary>
public static class PasswordRules
{
    public const int MinLength = 15;
    public const int MaxLength = 128;

    // shortcut: small embedded blocklist; upgrade to a maintained breached-password list before production.
    private static readonly HashSet<string> Blocklist = new(StringComparer.OrdinalIgnoreCase)
    {
        "passwordpassword", "password1234567", "123456789012345", "qwertyuiopasdfg",
        "aeroguardaeroguard", "aeroguard123456", "administrator123", "letmein12345678",
        "welcome123456789", "iloveyou12345678", "111111111111111", "abcdefghijklmno",
    };

    public static string? Validate(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength)
            return $"Password must be at least {MinLength} characters.";
        if (password.Length > MaxLength)
            return $"Password must be at most {MaxLength} characters.";
        if (Blocklist.Contains(password) || password.Distinct().Count() < 4)
            return "Password is too common or too repetitive.";
        return null;
    }

    /// <summary>Strong random one-time secret (D57); 20 chars from an unambiguous alphabet.</summary>
    public static string GenerateTemporary()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return RandomNumberGenerator.GetString(alphabet, 20);
    }
}
