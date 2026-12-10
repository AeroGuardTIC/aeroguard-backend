namespace AeroGuard.Models.Entities;

/// <summary>
/// F3 (M16): persistent delivery ledger of account e-mails. Metadata only: never the address, subject, body or link
/// (the body carries a one-time token and lives only in memory until it is sent).
/// </summary>
public class EmailOutboxEntry
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public required string Kind { get; set; }
    public required string Status { get; set; }
    public int Attempts { get; set; }
    public DateTime QueuedAtUtc { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    /// <summary>Short, non-secret outcome code (e.g. SENT, SMTP_DISABLED, NOT_ALLOWLISTED, ERROR_TYPE, LOST_ON_RESTART).</summary>
    public string? OutcomeCode { get; set; }
}

public static class EmailOutboxKinds
{
    public const string PasswordReset = "PASSWORD_RESET";
    public const string PasswordChanged = "PASSWORD_CHANGED";
    public const string EmailVerification = "EMAIL_VERIFICATION";
    public const string EmailChangeVerification = "EMAIL_CHANGE_VERIFICATION";
    public const string EmailChangeNotice = "EMAIL_CHANGE_NOTICE";
    public static readonly string[] All = [PasswordReset, PasswordChanged, EmailVerification, EmailChangeVerification, EmailChangeNotice];
}

public static class EmailOutboxStatuses
{
    public const string Queued = "QUEUED";
    public const string Sent = "SENT";
    public const string Failed = "FAILED";
    public const string Disabled = "DISABLED";
    public const string NotAllowed = "NOT_ALLOWED";
    public const string Dropped = "DROPPED";
    public static readonly string[] All = [Queued, Sent, Failed, Disabled, NotAllowed, Dropped];
}
