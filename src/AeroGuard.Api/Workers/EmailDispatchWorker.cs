using AeroGuard.Business.Auth;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.DataAccess.Services;

namespace AeroGuard.Api.Workers;

/// <summary>
/// Sends queued account e-mails one at a time, outside the request, so responses never reveal SMTP work.
/// F3 (M16): each outcome is written to the metadata-only ledger (SYSTEM work, no address or body is stored).
/// </summary>
public class EmailDispatchWorker(EmailOutbox outbox, IEmailSender sender, IServiceScopeFactory scopes, TimeProvider clock, ILogger<EmailDispatchWorker> log) : BackgroundService
{
    // Taken at construction, before the host accepts requests: only entries older than this belong to a previous process.
    private readonly DateTime _startedAtUtc = clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await LedgerAsync(l => l.CloseLostAsync(_startedAtUtc, stoppingToken), "close lost entries");

        await foreach (var message in outbox.Reader.ReadAllAsync(stoppingToken))
        {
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
