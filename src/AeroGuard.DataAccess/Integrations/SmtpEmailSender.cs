using System.Net;
using System.Net.Mail;
using System.Threading.Channels;
using AeroGuard.Business.Auth;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AeroGuard.DataAccess.Integrations;

/// <summary>
/// SMTP over STARTTLS (System.Net.Mail: EnableSsl on port 587). App Password authentication only; OAuth 2.0 would need
/// another library (not approved). Logs never contain the body, links, tokens or credentials.
/// </summary>
public sealed class SmtpEmailSender(IOptions<EmailOptions> options, ILogger<SmtpEmailSender> log, IRecipientAuthorizer? authorizer = null) : IEmailSender
{
    public async Task<EmailSendOutcome> SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        var o = options.Value;
        if (o.Mode != EmailOptions.ModeSmtp || o.Validate() is not null)
        {
            log.LogWarning("E-mail not sent: delivery is disabled or not configured");
            return EmailSendOutcome.Disabled;
        }
        // Precedence: Disabled/invalid (above) first. Then the policy decides, and the policies never mix:
        //   Allowlist   (default / rollback): AllowAllRecipients or the fixed allowlist, exactly as before.
        //   AccountBound: ONLY the account-bound authorizer decides; the static allowlist cannot authorize a recipient here
        //                 (AllowAllRecipients together with AccountBound is rejected at startup by EmailOptions.Validate).
        if (o.IsAccountBound)
        {
            RecipientDecision decision;
            try
            {
                decision = authorizer is null ? RecipientDecision.NotBound : await authorizer.AuthorizeAsync(message, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("E-mail not sent: recipient authorization failed ({Type})", ex.GetType().Name);
                return EmailSendOutcome.Failed;
            }
            if (decision == RecipientDecision.Error)
            {
                log.LogError("E-mail not sent: recipient authorization could not be completed");
                return EmailSendOutcome.Failed;
            }
            if (decision != RecipientDecision.Authorized)
            {
                log.LogWarning("E-mail not sent: recipient is not bound to the account, kind and request of this message");
                return EmailSendOutcome.RecipientNotAccountBound;
            }
        }
        else if (!o.IsAllowedRecipient(message.To))
        {
            log.LogWarning("E-mail not sent: recipient is not on the controlled-testing allowlist");
            return EmailSendOutcome.RecipientNotAllowed;
        }

        using var mail = new MailMessage(o.From!, message.To, message.Subject, message.TextBody) { IsBodyHtml = false };
        using var client = new SmtpClient(o.Host, o.Port)
        {
            EnableSsl = true,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(o.UserName, o.Password),
            Timeout = o.SendTimeoutSeconds * 1000,
        };
        try
        {
            await client.SendMailAsync(mail, ct);
            log.LogInformation("E-mail accepted by the SMTP server");
            return EmailSendOutcome.Sent;
        }
        catch (Exception ex) when (ex is SmtpException or InvalidOperationException or IOException)
        {
            // Type and status code only: server replies can echo addresses, never log the message text.
            log.LogError("E-mail delivery failed: {Type} {Status}", ex.GetType().Name, (ex as SmtpException)?.StatusCode);
            return EmailSendOutcome.Failed;
        }
    }
}

/// <summary>
/// In-memory queue between requests and the dispatch worker. Bodies carry one-time links, so they are never persisted;
/// the EmailOutboxEntries ledger (F3) records each message's delivery state, and entries still queued at start-up are
/// closed as LOST_ON_RESTART (the account holder asks again).
/// </summary>
public sealed class EmailOutbox : IEmailOutbox
{
    private readonly Channel<EmailMessage> _queue = Channel.CreateBounded<EmailMessage>(
        new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.Wait });

    // Wait mode makes TryWrite report a full queue (DropWrite would claim success) so the ledger can say DROPPED.
    public bool Enqueue(EmailMessage message) => _queue.Writer.TryWrite(message);

    public ChannelReader<EmailMessage> Reader => _queue.Reader;
}
