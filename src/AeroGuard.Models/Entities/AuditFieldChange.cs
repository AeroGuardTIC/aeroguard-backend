namespace AeroGuard.Models.Entities;

/// <summary>
/// F10 (M16): one changed field of an audited account event. Append-only. Values follow <see cref="ValuePolicy"/>:
/// SAFE values are stored as they are (states, flags, role keys); MASKED values (e-mail addresses) are stored masked;
/// LONG_TEXT is cut to 1000 characters with a SHA-256 of the full text. Secrets (passwords, hashes, tokens, stamps)
/// are never recorded, not even masked.
/// </summary>
public class AuditFieldChange
{
    public long Id { get; set; }
    public long AccountSecurityEventId { get; set; }
    public required string FieldName { get; set; }
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public required string ValuePolicy { get; set; }
    public byte[]? OldValueSha256 { get; set; }
    public byte[]? NewValueSha256 { get; set; }
}

public static class AuditValuePolicies
{
    public const string Safe = "SAFE";
    public const string Masked = "MASKED";
    public const string LongText = "LONG_TEXT";
}
