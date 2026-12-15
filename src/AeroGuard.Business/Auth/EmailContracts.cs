using AeroGuard.Business.Common;

namespace AeroGuard.Business.Auth;

/// <summary>A plain-text e-mail. Bodies may carry one-time links, so they are never logged.</summary>
/// <param name="OutboxEntryId">F3: the metadata-only ledger row this message updates when it is sent or fails.</param>
public record EmailMessage(string To, string Subject, string TextBody, long? OutboxEntryId = null);

public enum EmailSendOutcome { Sent, Disabled, RecipientNotAllowed, Failed, RecipientNotAccountBound }

public enum RecipientDecision { Authorized, NotBound, Error }

/// <summary>
/// Account-bound recipient authorization (Abi-approved, Dec 2026): decides, from the outbox entry (kind, account) and the
/// account's CURRENT state, whether a message may go to its recipient. Only consulted when Email:RecipientPolicy=AccountBound
/// (the fixed allowlist is not consulted under that policy). Fail closed: any doubt is NotBound or Error, never Authorized.
/// </summary>
public interface IRecipientAuthorizer
{
    Task<RecipientDecision> AuthorizeAsync(EmailMessage message, CancellationToken ct = default);
}

public static class RecipientPolicies
{
    public const string Allowlist = "Allowlist";
    public const string AccountBound = "AccountBound";
}

public interface IEmailSender
{
    Task<EmailSendOutcome> SendAsync(EmailMessage message, CancellationToken ct = default);
}

/// <summary>Hands a message to background delivery so request timing never depends on SMTP (anti-enumeration).</summary>
public interface IEmailOutbox
{
    /// <returns>False when the in-memory queue is full and the message was not accepted.</returns>
    bool Enqueue(EmailMessage message);
}

/// <summary>
/// AUTH-SMTP (Abi, 8 Dec 2026). Fails closed: Mode defaults to Disabled and, in Smtp mode, only allowlisted recipients
/// receive mail unless AllowAllRecipients is set (wider activation needs separate approval). Credentials come from
/// user-secrets or environment variables only.
/// </summary>
public class EmailOptions
{
    public const string Section = "Email";
    public const string ModeDisabled = "Disabled";
    public const string ModeSmtp = "Smtp";

    public string Mode { get; set; } = ModeDisabled;
    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;           // STARTTLS
    public string? From { get; set; }
    public string? UserName { get; set; }
    public string? Password { get; set; }          // Gmail App Password: user-secrets / environment only
    public string[] AllowedRecipients { get; set; } = [];
    public bool AllowAllRecipients { get; set; }
    /// <summary>"Allowlist" (default and rollback: AllowAllRecipients / the fixed allowlist) or "AccountBound" (only the account's own recorded address for the mail kind; the fixed allowlist is not consulted).</summary>
    public string RecipientPolicy { get; set; } = RecipientPolicies.Allowlist;
    public int SendTimeoutSeconds { get; set; } = 20;

    /// <summary>Trusted frontend origin for links (never taken from the request Host header).</summary>
    public string? FrontendBaseUrl { get; set; }
    public int TokenLifetimeMinutes { get; set; } = 30;
    /// <summary>Decision 9 (test-approved values): at most this many reset/verification mails per account per hour.</summary>
    public int MaxMailsPerAccountPerHour { get; set; } = 3;

    public bool IsAccountBound => string.Equals(RecipientPolicy, RecipientPolicies.AccountBound, StringComparison.Ordinal);

    public bool IsAllowedRecipient(string address) =>
        AllowAllRecipients || AllowedRecipients.Any(a => string.Equals(a.Trim(), address.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Null when the configuration is usable; otherwise the reason (no secret values).</summary>
    public string? Validate()
    {
        if (!string.IsNullOrWhiteSpace(FrontendBaseUrl)
            && (!Uri.TryCreate(FrontendBaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && !u.IsLoopback)))
            return "Email:FrontendBaseUrl must be an absolute https URL (http only for localhost).";
        if (RecipientPolicy is not (RecipientPolicies.Allowlist or RecipientPolicies.AccountBound))
            return "Email:RecipientPolicy must be Allowlist or AccountBound.";
        if (IsAccountBound && AllowAllRecipients)
            return "Email:AllowAllRecipients cannot be combined with Email:RecipientPolicy=AccountBound.";
        if (Mode == ModeDisabled)
            return null;
        if (Mode != ModeSmtp)
            return "Email:Mode must be Disabled or Smtp.";
        if (string.IsNullOrWhiteSpace(Host) || Port <= 0 || string.IsNullOrWhiteSpace(From)
            || string.IsNullOrWhiteSpace(UserName) || string.IsNullOrWhiteSpace(Password))
            return "Email:Smtp needs Host, Port, From, UserName and Password (Password from user-secrets or environment).";
        if (string.IsNullOrWhiteSpace(FrontendBaseUrl))
            return "Email:FrontendBaseUrl is required in Smtp mode.";
        if (!AllowAllRecipients && !IsAccountBound && AllowedRecipients.Length == 0)
            return "Email:AllowedRecipients is empty: controlled testing needs an explicit recipient allowlist.";
        return null;
    }
}

/// <summary>AUTH-SMTP: e-mail self-service recovery (PHI, SPHI) and e-mail verification. Super Admin is never served.</summary>
public interface IAccountRecoveryService
{
    /// <summary>Always completes the same way, whatever the identifier (anti-enumeration).</summary>
    Task RequestPasswordResetAsync(string identifier, CancellationToken ct = default);
    Task<ServiceResult> ResetPasswordAsync(string publicUid, string token, string newPassword, CancellationToken ct = default);
    Task<ServiceResult> SendEmailVerificationAsync(Guid userId, CancellationToken ct = default);
    Task<ServiceResult> ConfirmEmailAsync(string publicUid, string token, CancellationToken ct = default);

    /// <summary>Abi-approved (Option C): mails the UserID, the one-time temporary password and the sign-in link to the address
    /// recorded on a just-created, still-unverified account. Best effort: the account exists either way and the
    /// temporary password is still shown once to the creator. Uses the EMAIL_VERIFICATION ledger kind (own unverified
    /// address) so the account-bound authorizer applies and no schema change is needed.</summary>
    Task<ServiceResult> SendAccountCreatedMailAsync(Guid userId, string temporaryPassword, CancellationToken ct = default);

    /// <summary>F4: a verified account asks to move to a new address after re-proving its password. The new address is
    /// stored as pending and gets a confirmation link; the current address keeps working and is told about the request.</summary>
    Task<ServiceResult<UserProfile>> RequestEmailChangeAsync(Guid userId, string currentPassword, string email, CancellationToken ct = default);

    /// <summary>F4: redeeming the link sent to the pending address makes it the verified address of the account.</summary>
    Task<ServiceResult> ConfirmEmailChangeAsync(string publicUid, string token, CancellationToken ct = default);
}
