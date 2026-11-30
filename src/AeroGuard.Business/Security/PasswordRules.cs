using System.Security.Cryptography;

namespace AeroGuard.Business.Security;

/// <summary>
/// D56-A1 password policy (amends D56; agreed by Abi for the integration preview, 25 Nov 2026,
/// docs/decisions/D56-AMENDMENT-password-policy-2026-11-25.md): 8–128 characters, at least one A–Z, a–z, 0–9 and one
/// character from <see cref="SpecialCharacters"/>, at least 4 different characters, and not a common or known-compromised
/// password (offline blocklists, no external service). Deliberate, documented deviation from NIST SP 800-63B rev 4
/// (15-character minimum for single-factor passwords, no composition rules). The frontend mirrors these rules in
/// password-policy.ts; the server is the authority.
/// </summary>
public static class PasswordRules
{
    public const int MinLength = 8;
    public const int MaxLength = 128;
    public const int MinDistinct = 4;

    /// <summary>The supported special characters: the 32 printable ASCII punctuation characters (same string in the frontend).</summary>
    public const string SpecialCharacters = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";

    /// <summary>Lower-cased entries of the embedded NCSC top-100k list (SecLists, MIT) plus the curated AeroGuard list.</summary>
    private static readonly Lazy<HashSet<string>> Blocklist = new(LoadBlocklist);

    /// <summary>Characters stripped from both ends to find a password's base word ("Password1!" → "password").</summary>
    private static readonly char[] Decoration = ("0123456789 " + SpecialCharacters).ToCharArray();

    public static int BlocklistCount => Blocklist.Value.Count;

    /// <summary>The first rule the password breaks, as a message safe to show (it reveals nothing about any account); null if it passes.</summary>
    public static string? Validate(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength)
            return $"Password must be at least {MinLength} characters.";
        if (password.Length > MaxLength)
            return $"Password must be at most {MaxLength} characters.";
        if (!password.Any(c => c is >= 'A' and <= 'Z'))
            return "Password must contain an uppercase letter (A–Z).";
        if (!password.Any(c => c is >= 'a' and <= 'z'))
            return "Password must contain a lowercase letter (a–z).";
        if (!password.Any(c => c is >= '0' and <= '9'))
            return "Password must contain a number (0–9).";
        if (!password.Any(SpecialCharacters.Contains))
            return "Password must contain a special character, for example ! @ # $ % & * - _ ?";
        if (password.Distinct().Count() < MinDistinct)
            return $"Password must use at least {MinDistinct} different characters.";
        if (IsCommon(password))
            return "Password is too common or too easy to guess. Choose a less predictable password.";
        return null;
    }

    /// <summary>
    /// Case-insensitive match of the whole password, then of its base word: decoration (digits, spaces, special characters)
    /// stripped from both ends and common swaps undone (@→a, 0→o, $→s, 3→e, 1→i or l, …), so "P@ssw0rd123!" counts as
    /// "password". Base words shorter than 4 characters are not checked (too many false positives).
    /// </summary>
    public static bool IsCommon(string password)
    {
        var list = Blocklist.Value;
        var lower = password.ToLowerInvariant();
        if (list.Contains(lower))
            return true;
        var core = lower.Trim(Decoration);
        foreach (var candidate in new[] { core, Unswap(core, 'i'), Unswap(core, 'l') })
            if (candidate.Length >= 4 && list.Contains(candidate))
                return true;
        return false;
    }

    private static string Unswap(string s, char one) => string.Concat(s.Select(c => c switch
    {
        '@' or '4' => 'a', '3' => 'e', '0' => 'o', '$' or '5' => 's', '7' => 't', '!' => 'i', '1' => one, _ => c,
    }));

    private static HashSet<string> LoadBlocklist()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, comments) in new[] { ("AeroGuard.Blocklist.Ncsc100k", false), ("AeroGuard.Blocklist.Curated", true) })
        {
            // Fails closed: a build without the list cannot validate any password.
            using var stream = typeof(PasswordRules).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Password blocklist resource '{name}' is missing.");
            using var reader = new StreamReader(stream);
            for (var line = reader.ReadLine(); line is not null; line = reader.ReadLine())
            {
                var entry = line.Trim();
                if (entry.Length > 0 && !(comments && entry[0] == '#'))
                    set.Add(entry.ToLowerInvariant());
            }
        }
        return set;
    }

    /// <summary>
    /// One-time secret (D57): 20 characters from a CSPRNG with at least one character of every required class, shuffled,
    /// and re-drawn until it passes <see cref="Validate"/>. Ambiguous characters (0/O, 1/l/I) and hard-to-type symbols are left out.
    /// </summary>
    public static string GenerateTemporary()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", lower = "abcdefghijkmnopqrstuvwxyz", digits = "23456789", special = "!#$%*+-=?@";
        const string all = upper + lower + digits + special;
        while (true)
        {
            var c = new char[20];
            c[0] = Pick(upper); c[1] = Pick(lower); c[2] = Pick(digits); c[3] = Pick(special);
            for (var i = 4; i < c.Length; i++)
                c[i] = Pick(all);
            RandomNumberGenerator.Shuffle(c.AsSpan());
            var candidate = new string(c);
            if (Validate(candidate) is null)
                return candidate;
        }

        static char Pick(string set) => set[RandomNumberGenerator.GetInt32(set.Length)];
    }
}
