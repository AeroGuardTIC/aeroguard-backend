using AeroGuard.Business.Auth;
using AeroGuard.DataAccess.Integrations;

namespace AeroGuard.Api.Workers;

/// <summary>Sends queued account e-mails one at a time, outside the request, so responses never reveal SMTP work.</summary>
public class EmailDispatchWorker(EmailOutbox outbox, IEmailSender sender, ILogger<EmailDispatchWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in outbox.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await sender.SendAsync(message, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("E-mail dispatch failed: {Type}", ex.GetType().Name);
            }
        }
    }
}
