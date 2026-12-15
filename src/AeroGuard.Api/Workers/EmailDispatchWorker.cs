using AeroGuard.Business.Auth;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.DataAccess.Services;
using Microsoft.Extensions.Options;

namespace AeroGuard.Api.Workers;

/// <summary>
/// Sends queued account e-mails one at a time, outside the request, so responses never reveal SMTP work.
/// F3 (M16): each outcome is written to the metadata-only ledger (SYSTEM work, no address or body is stored).
/// </summary>
public class EmailDispatchWorker(EmailOutbox outbox, IEmailSender sender, IServiceScopeFactory scopes, TimeProvider clock, IOptions<EmailOptions> options, ILogger<EmailDispatchWorker> log) : BackgroundService
{
    // Taken at construction, before the host accepts requests: only entries older than this belong to a previous process.
    private readonly DateTime _startedAtUtc = clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await LedgerAsync(l => l.CloseLostAsync(_startedAtUtc, stoppingToken), "close lost entries");

        await foreach (var message in outbox.Reader.ReadAllAsync(stoppingToken))
        {
            // Duplicate-dispatch guard for the AccountBound policy only; the default Allowlist policy dispatches exactly as before.
            if (options.Value.IsAccountBound && message.OutboxEntryId is { } claimId && !await ClaimAsync(claimId, stoppingToken))
            {
                log.LogWarning("E-mail skipped: the ledger entry was already claimed or is no longer queued");
                continue;
            }
            EmailSendOutcome outcome;
            string? errorType = null;
            try
            {
                outcome = await sender.SendAsync(message, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorType = ex.GetType().Name;
                outcome = EmailSendOutcome.Failed;
                log.LogError("E-mail dispatch failed: {Type}", errorType);
            }
            if (message.OutboxEntryId is { } id)
                await LedgerAsync(l => l.RecordOutcomeAsync(id, outcome, errorType, stoppingToken), "record outcome");
        }
    }

    /// <summary>False only when another dispatch already claimed the entry (or it is no longer queued). A ledger hiccup must not stop delivery.</summary>
    private async Task<bool> ClaimAsync(long id, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<EmailOutboxLedger>().TryClaimAsync(id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("E-mail ledger claim failed: {Type}", ex.GetType().Name);
            return true;
        }
    }

    private async Task LedgerAsync(Func<EmailOutboxLedger, Task> work, string what)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await work(scope.ServiceProvider.GetRequiredService<EmailOutboxLedger>());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The ledger is bookkeeping: a database hiccup must not stop mail delivery.
            log.LogError("E-mail ledger update failed ({What}): {Type}", what, ex.GetType().Name);
        }
    }
}
