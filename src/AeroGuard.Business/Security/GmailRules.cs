using System.Text.RegularExpressions;

namespace AeroGuard.Business.Security;

/// <summary>
/// SPHI and PHI give a Gmail address when they replace their temporary password (D19; Abi via Thikal, 2026-11-17).
/// The address is stored unverified: sign-in stays by UserID until an e-mail verification channel exists.
/// </summary>
public static partial class GmailRules
{
    public const int MaxLength = 254;

    public static string? Validate(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return "A Gmail address is required.";
        var value = email.Trim();
        return value.Length > MaxLength || !Pattern().IsMatch(value)
            ? "Enter a valid Gmail address (name@gmail.com)."
            : null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.+_-]*@gmail\.com$", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();
}
