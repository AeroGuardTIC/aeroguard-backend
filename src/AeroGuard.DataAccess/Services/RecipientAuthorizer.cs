using AeroGuard.Business.Auth;
using AeroGuard.Business.Security;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// Account-bound recipient authorization. The decision comes from the outbox entry (kind, account; written only by the
/// account services) and the account's CURRENT record, never from a flag carried by the message. The recipient must be the
/// address the account holds for that mail kind right now; entries that are not QUEUED, are older than
/// <see cref="MaxEntryAge"/>, or belong to an inactive account are refused. Any failure is an Error (the sender sends nothing).
/// </summary>
public sealed class RecipientAuthorizer(IServiceScopeFactory scopes, TimeProvider clock, ILogger<RecipientAuthorizer> log) : IRecipientAuthorizer
{
    public static readonly TimeSpan MaxEntryAge = TimeSpan.FromMinutes(10);

    public async Task<RecipientDecision> AuthorizeAsync(EmailMessage message, CancellationToken ct = default)
    {
        try
        {
            if (message.OutboxEntryId is not { } entryId || string.IsNullOrWhiteSpace(message.To) || GmailRules.Validate(message.To) is not null)
                return RecipientDecision.NotBound;

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            var normalizer = scope.ServiceProvider.GetRequiredService<ILookupNormalizer>();

            var entry = await db.EmailOutboxEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == entryId, ct);
            if (entry is null || entry.Status != EmailOutboxStatuses.Queued || clock.GetUtcNow().UtcDateTime - entry.QueuedAtUtc > MaxEntryAge)
                return RecipientDecision.NotBound;

            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == entry.UserId, ct);
            if (user is null || user.AccountStatus != AccountStatus.Active)
                return RecipientDecision.NotBound;

            var to = normalizer.NormalizeEmail(message.To.Trim());
            var bound = entry.Kind switch
            {
                EmailOutboxKinds.PasswordReset or EmailOutboxKinds.PasswordChanged or EmailOutboxKinds.EmailChangeNotice
                    => user.EmailConfirmed && Matches(to, user.NormalizedEmail),
                EmailOutboxKinds.EmailVerification
                    => !user.EmailConfirmed && Matches(to, user.NormalizedEmail),
                EmailOutboxKinds.EmailChangeVerification
                    => Matches(to, user.PendingNormalizedEmail),
                _ => false,
            };
            return bound ? RecipientDecision.Authorized : RecipientDecision.NotBound;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Recipient authorization failed: {Type}", ex.GetType().Name);
            return RecipientDecision.Error;
        }
    }

    private static bool Matches(string? normalizedRecipient, string? normalizedAccountAddress) =>
        !string.IsNullOrEmpty(normalizedRecipient) && !string.IsNullOrEmpty(normalizedAccountAddress)
        && string.Equals(normalizedRecipient, normalizedAccountAddress, StringComparison.Ordinal);
}
