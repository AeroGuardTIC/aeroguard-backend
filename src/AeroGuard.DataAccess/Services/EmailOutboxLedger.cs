using AeroGuard.Business.Auth;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>F3 (M16): delivery-state updates of the metadata-only e-mail ledger, written by the SYSTEM dispatch worker.</summary>
public class EmailOutboxLedger(AeroGuardDbContext db, TimeProvider clock)
{
    public async Task RecordOutcomeAsync(long entryId, EmailSendOutcome outcome, string? errorType, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var (status, code) = outcome switch
        {
            EmailSendOutcome.Sent => (EmailOutboxStatuses.Sent, "SENT"),
            EmailSendOutcome.Disabled => (EmailOutboxStatuses.Disabled, "SMTP_DISABLED"),
            EmailSendOutcome.RecipientNotAllowed => (EmailOutboxStatuses.NotAllowed, "NOT_ALLOWLISTED"),
            _ => (EmailOutboxStatuses.Failed, errorType is null ? "SEND_FAILED" : Cut("ERROR_" + errorType)),
        };
        await db.EmailOutboxEntries.Where(e => e.Id == entryId && e.Status == EmailOutboxStatuses.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, status)
                .SetProperty(e => e.OutcomeCode, code)
                .SetProperty(e => e.Attempts, e => e.Attempts + 1)
                .SetProperty(e => e.LastAttemptAtUtc, now)
                .SetProperty(e => e.CompletedAtUtc, now), ct);
    }

    public Task MarkDroppedAsync(long entryId, string code, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return db.EmailOutboxEntries.Where(e => e.Id == entryId && e.Status == EmailOutboxStatuses.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, EmailOutboxStatuses.Dropped)
                .SetProperty(e => e.OutcomeCode, code)
                .SetProperty(e => e.CompletedAtUtc, now), ct);
    }

    /// <summary>
    /// At start-up the previous process's queue is gone: entries still QUEUED from before <paramref name="startedAtUtc"/> were
    /// lost with it. Entries queued after this process started are left alone, even if this update runs late.
    /// </summary>
    public Task<int> CloseLostAsync(DateTime startedAtUtc, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return db.EmailOutboxEntries.Where(e => e.Status == EmailOutboxStatuses.Queued && e.QueuedAtUtc < startedAtUtc)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, EmailOutboxStatuses.Dropped)
                .SetProperty(e => e.OutcomeCode, "LOST_ON_RESTART")
                .SetProperty(e => e.CompletedAtUtc, now), ct);
    }

    private static string Cut(string s) => s.Length <= 64 ? s : s[..64];
}
