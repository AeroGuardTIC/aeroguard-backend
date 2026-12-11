namespace AeroGuard.Business.Auth;

/// <summary>
/// I-F4 mandatory e-mail verification gate (Abi, AG-TL-R10-LICENSING-20261211-01 item 1) and Decision 5 option (b).
/// Off by default. Do not enable in a protected operational environment until Gmail delivery and the recovery paths
/// pass acceptance. It also stays inactive unless Email:Mode is a valid Smtp configuration, because without delivery
/// nobody could verify an address (no unintended lockout).
/// </summary>
public class EmailVerificationGateOptions
{
    public const string Section = "EmailVerificationGate";
    public bool Enabled { get; set; }

    /// <summary>Decision 6 automatic exception: a failed or unsent verification e-mail lifts the gate for this many hours.</summary>
    public int AutoExceptionHours { get; set; } = 24;
    /// <summary>Decision 6: at most this many automatic exception windows per account in any 30 days.</summary>
    public int AutoExceptionsPer30Days { get; set; } = 3;
    /// <summary>Decision 6: a verification e-mail still queued after this many minutes counts as not sent.</summary>
    public int NotSentAfterMinutes { get; set; } = 15;
}

public interface IEmailVerificationGate
{
    /// <summary>True when the gate is enabled and e-mail delivery is configured.</summary>
    bool Active { get; }

    /// <summary>True when the account must verify its e-mail before using anything outside the allowlist.</summary>
    Task<bool> IsRestrictedAsync(Guid userId, CancellationToken ct = default);
}
