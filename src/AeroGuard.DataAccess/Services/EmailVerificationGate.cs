using AeroGuard.Business.Auth;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// I-F4: reads the verification state from the database on every check (never from the access token), so an account
/// that has just confirmed its address is released at once, and one whose address was just reset to unverified is
/// restricted at once. A pending (new) address is never consulted: only Email + EmailConfirmed count.
/// </summary>
public class EmailVerificationGate(
    AeroGuardDbContext db,
    IOptions<EmailVerificationGateOptions> options,
    IOptions<EmailOptions> email,
    TimeProvider clock) : IEmailVerificationGate
{
    public const string AutoExceptionEvent = "EMAIL_GATE_AUTO_EXCEPTION";
    public const string ReasonDeliveryFailed = "DELIVERY_FAILED";
    public const string ReasonNotSent = "NOT_SENT_15_MIN";

    // Delivery failures only. NOT_ALLOWED (recipient allowlist) and DISABLED (no Smtp) are policy outcomes: an account could
    // trigger them on purpose (e.g. by correcting its address to one off the allowlist), so they never open an exception.
    private static readonly string[] FailedStatuses = [EmailOutboxStatuses.Failed, EmailOutboxStatuses.Dropped];

    private readonly EmailVerificationGateOptions _opt = options.Value;

    public bool Active => _opt.Enabled && email.Value.Mode == EmailOptions.ModeSmtp && email.Value.Validate() is null;

    public async Task<bool> IsRestrictedAsync(Guid userId, CancellationToken ct = default)
    {
        if (!Active)
            return false;
        var confirmed = await db.Users.Where(u => u.Id == userId).Select(u => (bool?)u.EmailConfirmed).SingleOrDefaultAsync(ct);
        if (confirmed is null or true)
            return false; // unknown accounts are refused by the session check, not here
        return !await AutoExceptionAsync(userId, ct);
    }

    /// <summary>
    /// Decision 6 automatic exception, derived from the M16 outbox ledger (no extra storage): each failed, dropped or
    /// 15-minute-unsent verification e-mail opens one window; overlapping problems do not open another; at most
    /// <see cref="EmailVerificationGateOptions.AutoExceptionsPer30Days"/> windows count in 30 days. Each window is
    /// audited once with its reason code.
    /// </summary>
    private async Task<bool> AutoExceptionAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var hours = TimeSpan.FromHours(_opt.AutoExceptionHours);
        var notSent = TimeSpan.FromMinutes(_opt.NotSentAfterMinutes);
        var since = now.AddDays(-30);
        var queuedBefore = now - notSent;
        var entries = await db.EmailOutboxEntries.AsNoTracking()
            .Where(e => e.UserId == userId && e.Kind == EmailOutboxKinds.EmailVerification && e.QueuedAtUtc >= since
                        && (FailedStatuses.Contains(e.Status) || (e.Status == EmailOutboxStatuses.Queued && e.QueuedAtUtc <= queuedBefore)))
            .OrderBy(e => e.QueuedAtUtc).ThenBy(e => e.Id)
            .Select(e => new { e.Id, e.Status, e.QueuedAtUtc, e.CompletedAtUtc })
            .ToListAsync(ct);

        var windows = new List<(long Id, DateTime Start, string Reason)>();
        foreach (var e in entries)
        {
            var queued = e.Status == EmailOutboxStatuses.Queued;
            var start = queued ? e.QueuedAtUtc + notSent : e.CompletedAtUtc ?? e.QueuedAtUtc;
            if (windows.Count > 0 && start < windows[^1].Start + hours)
                continue;
            if (windows.Count >= _opt.AutoExceptionsPer30Days)
                break;
            windows.Add((e.Id, start, queued ? ReasonNotSent : ReasonDeliveryFailed));
        }

        var active = windows.Where(w => w.Start <= now && now < w.Start + hours).Select(w => (long?)w.Id).FirstOrDefault();
        if (active is not { } id)
            return false;

        var window = windows.Single(w => w.Id == id);
        var marker = $"outbox:{id};";
        if (await AuditedAsync(userId, marker, ct))
            return true;
        // Parallel requests of one account (the SPA loads several at once) must not write the audit row twice: the check and
        // the insert run under a per-account application lock.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC sp_getapplock @Resource = {"ag-email-gate-" + userId.ToString("N")}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000", ct);
        if (!await AuditedAsync(userId, marker, ct))
        {
            db.AccountSecurityEvents.Add(new AccountSecurityEvent
            {
                UserId = userId, EventType = AutoExceptionEvent, OccurredAtUtc = now,
                Detail = $"{window.Reason}; {marker} until {window.Start + hours:yyyy-MM-ddTHH:mm:ssZ}",
                ActorKind = AuditActorKinds.System, ProcessName = "email-verification-gate",
            });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    private Task<bool> AuditedAsync(Guid userId, string marker, CancellationToken ct) =>
        db.AccountSecurityEvents.AnyAsync(x => x.UserId == userId && x.EventType == AutoExceptionEvent && x.Detail!.Contains(marker), ct);
}
