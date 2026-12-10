using System.Security.Cryptography;
using System.Text;
using AeroGuard.Models.Entities;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// F10 value policy for <see cref="AuditFieldChange"/>. There is deliberately no helper for secrets: passwords,
/// password hashes, tokens, security/concurrency stamps and SMTP credentials are never written to the audit.
/// </summary>
public static class AuditValues
{
    public const int MaxStored = 1000;

    public static AuditFieldChange Safe(string field, object? oldValue, object? newValue) => new()
    {
        FieldName = field, ValuePolicy = AuditValuePolicies.Safe, OldValue = Text(oldValue), NewValue = Text(newValue),
    };

    public static AuditFieldChange Email(string field, string? oldValue, string? newValue) => new()
    {
        FieldName = field, ValuePolicy = AuditValuePolicies.Masked, OldValue = MaskEmail(oldValue), NewValue = MaskEmail(newValue),
    };

    public static AuditFieldChange LongText(string field, string? oldValue, string? newValue) => new()
    {
        FieldName = field, ValuePolicy = AuditValuePolicies.LongText,
        OldValue = Cut(oldValue), NewValue = Cut(newValue), OldValueSha256 = Sha(oldValue), NewValueSha256 = Sha(newValue),
    };

    /// <summary>"thikal.test@gmail.com" → "t***@gmail.com". Null/blank stays null.</summary>
    public static string? MaskEmail(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return null;
        address = address.Trim();
        var at = address.LastIndexOf('@');
        if (at <= 0)
            return "***";
        return address[0] + "***" + address[at..];
    }

    private static string? Text(object? value) => value switch
    {
        null => null,
        bool b => b ? "true" : "false",
        DateTime d => d.ToString("O"),
        _ => Cut(value.ToString()),
    };

    private static string? Cut(string? s) => s is null ? null : s.Length <= MaxStored ? s : s[..MaxStored];

    private static byte[]? Sha(string? s) => s is null ? null : SHA256.HashData(Encoding.UTF8.GetBytes(s));
}
