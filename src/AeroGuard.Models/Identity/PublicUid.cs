using System.Text.RegularExpressions;

namespace AeroGuard.Models.Identity;

/// <summary>
/// Permanent, human-readable user identifier shared by SUPER_ADMIN, SPH and PHI accounts.
/// One sequence for all roles: AG-000001, AG-000002, ... (grows past 6 digits, never wraps).
/// </summary>
public static partial class PublicUid
{
    public const int MaxLength = 16;

    public static string Format(long sequenceValue)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequenceValue, 1);
        return $"AG-{sequenceValue:D6}";
    }

    public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value);

    [GeneratedRegex(@"^AG-\d{6,13}$")]
    private static partial Regex Pattern();
}
