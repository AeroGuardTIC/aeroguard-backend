using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Auth;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Identity;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AeroGuard.Api.Tests;

/// <summary>
/// Test double with the SAME decision order as <see cref="SmtpEmailSender"/> (allowlist, then AccountBound through the REAL
/// <see cref="RecipientAuthorizer"/>), but it captures the message instead of opening an SMTP connection. The real sender's
/// own precedence is tested directly in <see cref="AccountBoundSenderTests"/>.
/// </summary>
public sealed class PolicyCapturingEmailSender(IOptions<EmailOptions> options, IRecipientAuthorizer authorizer) : IEmailSender
{
    public ConcurrentQueue<EmailMessage> Sent { get; } = new();
    /// <summary>Failure injection: messages whose subject contains this text are reported as an SMTP failure (and not captured).</summary>
    public volatile string? FailSubjectPart;

    public async Task<EmailSendOutcome> SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        var o = options.Value;
        if (o.IsAccountBound)
        {
            var d = await authorizer.AuthorizeAsync(message, ct);
            if (d == RecipientDecision.Error)
                return EmailSendOutcome.Failed;
            if (d != RecipientDecision.Authorized)
                return EmailSendOutcome.RecipientNotAccountBound;
        }
        else if (!o.IsAllowedRecipient(message.To))
            return EmailSendOutcome.RecipientNotAllowed;
        if (FailSubjectPart is { } fail && message.Subject.Contains(fail))
            return EmailSendOutcome.Failed;
        Sent.Enqueue(message);
        return EmailSendOutcome.Sent;
    }

    public async Task<EmailMessage> WaitForAsync(string to, string subjectPart)
    {
        for (var i = 0; i < 100; i++)
        {
            var m = Sent.FirstOrDefault(x => x.To == to && x.Subject.Contains(subjectPart));
            if (m is not null)
                return m;
            await Task.Delay(50);
        }
        throw new TimeoutException($"No '{subjectPart}' e-mail was dispatched to the expected recipient.");
    }

    public int IndexOf(string to, string subjectPart) =>
        Sent.Select((m, i) => (m, i)).Where(x => x.m.To == to && x.m.Subject.Contains(subjectPart)).Select(x => x.i).DefaultIfEmpty(-1).First();

    public int CountTo(string to) => Sent.Count(x => x.To == to);
}

public class AccountBoundApiFactory : AeroGuardApiFactory
{
    public const string FixedAllowed = "fixed.allowed.only@gmail.com";
    public PolicyCapturingEmailSender Mail { get; private set; } = null!;

    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
    [
        new("Email:FrontendBaseUrl", "https://aeroguard.test"),
        new("Email:MaxMailsPerAccountPerHour", "3"),
        new("Email:RecipientPolicy", RecipientPolicies.AccountBound),
        new("Email:AllowedRecipients:0", FixedAllowed),
    ];

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.AddSingleton<IEmailSender>(sp => Mail = new PolicyCapturingEmailSender(sp.GetRequiredService<IOptions<EmailOptions>>(), sp.GetRequiredService<IRecipientAuthorizer>()));
}

/// <summary>Account-bound recipient authorization (Abi-approved): all five mail kinds reach the account's own recorded address with no allowlist edit.</summary>
public partial class AccountBoundFlowTests(AccountBoundApiFactory factory) : IClassFixture<AccountBoundApiFactory>
{
    private const string NewPassword = "Brand-New-Lantern-Pass-42";
    private static string Gmail() => $"ag.test.{Guid.NewGuid():N}"[..24] + "@gmail.com";

    private static (string Uid, string Token) ParseLink(EmailMessage m, string page)
    {
        var match = Regex.Match(m.TextBody, $@"https://aeroguard\.test/{page}#uid=([^&\s]+)&token=(\S+)");
        Assert.True(match.Success, "link with the token in the URL fragment");
        return (Uri.UnescapeDataString(match.Groups[1].Value), Uri.UnescapeDataString(match.Groups[2].Value));
    }

    private async Task<List<EmailOutboxEntry>> LedgerAsync(Guid userId)
    {
        for (var i = 0; i < 100; i++)
        {
            using var scope = factory.Services.CreateScope();
            var rows = await scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>().EmailOutboxEntries.AsNoTracking()
                .Where(e => e.UserId == userId).OrderBy(e => e.Id).ToListAsync();
            if (rows.Count > 0 && rows.All(e => e.Status != EmailOutboxStatuses.Queued))
                return rows;
            await Task.Delay(50);
        }
        throw new TimeoutException("ledger rows stayed QUEUED");
    }

    // On a timeout, report what the ledger says (kind/status/outcome only, no addresses) so a failure is diagnosable.
    private async Task<EmailMessage> WaitMailAsync(Guid userId, string to, string subjectPart)
    {
        try { return await factory.Mail.WaitForAsync(to, subjectPart); }
        catch (TimeoutException)
        {
            using var scope = factory.Services.CreateScope();
            var rows = await scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>().EmailOutboxEntries.AsNoTracking()
                .Where(e => e.UserId == userId).OrderBy(e => e.Id).Select(e => $"{e.Kind}/{e.Status}/{e.OutcomeCode}/{e.Attempts}").ToListAsync();
            throw new TimeoutException($"No '{subjectPart}' mail. Ledger: {string.Join(", ", rows)}");
        }
    }

    [Fact]
    public async Task Initial_verification_reaches_a_non_allowlisted_address_without_any_allowlist_edit()
    {
        var address = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, address, emailConfirmed: false);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        var sent = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email/verification"));
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        var mail = await factory.Mail.WaitForAsync(address, "Verify your AeroGuard");
        var (uid, token) = ParseLink(mail, "verify-email");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = uid, token })).StatusCode);
        var row = Assert.Single(await LedgerAsync(user.Id));
        Assert.Equal((EmailOutboxKinds.EmailVerification, EmailOutboxStatuses.Sent, "SENT", 1), (row.Kind, row.Status, row.OutcomeCode, row.Attempts));
    }

    [Fact]
    public async Task Change_to_a_new_gmail_then_recover_the_password_and_change_again_all_without_allowlist_edits()
    {
        var oldAddress = Gmail();
        var newAddress = Gmail();
        var thirdAddress = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Sphi, oldAddress, emailConfirmed: true);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        Task<HttpResponseMessage> Change(Session s, string password, string address) =>
            client.SendAsync(s.Request(HttpMethod.Post, "/api/v1/auth/email/change", new { currentPassword = password, email = address }));

        // Request: the old address stays active and is told; the new one gets the link.
        Assert.Equal(HttpStatusCode.Accepted, (await Change(session!, user.Password, newAddress)).StatusCode);
        var link = await factory.Mail.WaitForAsync(newAddress, "Confirm your new");
        await factory.Mail.WaitForAsync(oldAddress, "change requested");
        var (uid, token) = ParseLink(link, "confirm-email-change");
        Assert.Equal(0, factory.Mail.CountTo(AccountBoundApiFactory.FixedAllowed));

        // Confirm: sessions end, the old address is gone, the new one signs in, the permanent UserID is unchanged.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm", new { publicUid = uid, token })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(session!.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);
        Assert.Null((await Session.LoginAsync(factory.NewClient(), oldAddress, user.Password)).Session);
        var (_, fresh) = await Session.LoginAsync(client, newAddress, user.Password);
        Assert.NotNull(fresh);
        var me = await (await client.SendAsync(fresh!.Request(HttpMethod.Get, "/api/v1/auth/me"))).Content.ReadAsStringAsync();
        Assert.Contains($"\"publicUid\":\"{user.PublicUid}\"", me, StringComparison.OrdinalIgnoreCase);

        // Recovery now goes to the NEW verified address, and so does the password-changed notice. The old address gets nothing more.
        var oldCountBefore = factory.Mail.CountTo(oldAddress);
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/v1/auth/password-reset/request", new { identifier = user.PublicUid })).StatusCode);
        var reset = await WaitMailAsync(user.Id, newAddress, "password reset");
        var (ruid, rtoken) = ParseLink(reset, "reset-password");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/password-reset/confirm",
            new { publicUid = ruid, token = rtoken, newPassword = NewPassword })).StatusCode);
        await factory.Mail.WaitForAsync(newAddress, "password was changed");
        Assert.Equal(oldCountBefore, factory.Mail.CountTo(oldAddress));

        // Subsequent change: the previous new address is now the "old" one and is notified.
        var (_, again) = await Session.LoginAsync(client, user.PublicUid, NewPassword);
        Assert.Equal(HttpStatusCode.Accepted, (await Change(again!, NewPassword, thirdAddress)).StatusCode);
        await factory.Mail.WaitForAsync(thirdAddress, "Confirm your new");
        await factory.Mail.WaitForAsync(newAddress, "change requested");

        var ledger = await LedgerAsync(user.Id);
        Assert.All(ledger, e => Assert.Equal((EmailOutboxStatuses.Sent, "SENT", 1), (e.Status, e.OutcomeCode, e.Attempts)));
        // Four kinds in this history; the fifth (EMAIL_VERIFICATION) is covered by the initial-verification test above.
        Assert.Equal(4, ledger.Select(e => e.Kind).Distinct().Count());
    }

    [Fact]
    public async Task Verification_is_the_only_unverified_kind_and_a_verified_account_cannot_request_it()
    {
        var user = await factory.CreateUserAsync(RoleKeys.Phi, Gmail(), emailConfirmed: true);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        var response = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email/verification"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); // existing business rule, unchanged
    }
}

public partial class AccountBoundFlowTests
{
    private async Task<List<EmailMessage>> WaitManyAsync(string to, string subjectPart, int count)
    {
        for (var i = 0; i < 120; i++)
        {
            var all = factory.Mail.Sent.Where(x => x.To == to && x.Subject.Contains(subjectPart)).ToList();
            if (all.Count >= count)
                return all;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Expected {count} '{subjectPart}' mails.");
    }

    [Fact]
    public async Task Old_address_notice_is_dispatched_before_the_confirmation_mail_and_the_ledger_agrees()
    {
        var (oldAddress, newAddress) = (Gmail(), Gmail());
        var user = await factory.CreateUserAsync(RoleKeys.Sphi, oldAddress, emailConfirmed: true);
        var client = factory.NewClient();
        var (_, s) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(s!.Request(HttpMethod.Post, "/api/v1/auth/email/change", new { currentPassword = user.Password, email = newAddress }))).StatusCode);
        await WaitMailAsync(user.Id, newAddress, "Confirm your new");
        await WaitMailAsync(user.Id, oldAddress, "change requested");

        Assert.True(factory.Mail.IndexOf(oldAddress, "change requested") < factory.Mail.IndexOf(newAddress, "Confirm your new"), "notice is dispatched first");
        var ledger = await LedgerAsync(user.Id);
        Assert.Equal(new[] { EmailOutboxKinds.EmailChangeNotice, EmailOutboxKinds.EmailChangeVerification }, ledger.Select(e => e.Kind));
        Assert.True(ledger[0].CompletedAtUtc <= ledger[1].CompletedAtUtc);
    }

    [Fact]
    public async Task A_failed_old_address_notice_neither_blocks_nor_forges_the_confirmation_and_is_recorded_as_failed()
    {
        var (oldAddress, newAddress) = (Gmail(), Gmail());
        var user = await factory.CreateUserAsync(RoleKeys.Phi, oldAddress, emailConfirmed: true);
        var client = factory.NewClient();
        var (_, s) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        factory.Mail.FailSubjectPart = "change requested";
        try
        {
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(s!.Request(HttpMethod.Post, "/api/v1/auth/email/change", new { currentPassword = user.Password, email = newAddress }))).StatusCode);
            var link = await WaitMailAsync(user.Id, newAddress, "Confirm your new");
            var ledger = await LedgerAsync(user.Id);
            var notice = Assert.Single(ledger, e => e.Kind == EmailOutboxKinds.EmailChangeNotice);
            Assert.Equal((EmailOutboxStatuses.Failed, 1), (notice.Status, notice.Attempts));
            Assert.Equal(0, factory.Mail.CountTo(oldAddress));
            var (uid, token) = ParseLink(link, "confirm-email-change");
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm", new { publicUid = uid, token })).StatusCode);
        }
        finally { factory.Mail.FailSubjectPart = null; }
    }

    [Fact]
    public async Task Repeating_the_request_for_the_same_pending_address_keeps_earlier_links_valid_until_one_is_used()
    {
        var (old, pending) = (Gmail(), Gmail());
        var user = await factory.CreateUserAsync(RoleKeys.Sphi, old, emailConfirmed: true);
        var client = factory.NewClient();
        var (_, s) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(s!.Request(HttpMethod.Post, "/api/v1/auth/email/change", new { currentPassword = user.Password, email = pending }))).StatusCode);
        var mails = await WaitManyAsync(pending, "Confirm your new", 2);
        var (u1, t1) = ParseLink(mails[0], "confirm-email-change");
        var (u2, t2) = ParseLink(mails[1], "confirm-email-change");
        Assert.NotEqual(t1, t2); // two distinct tokens for the same pending address (documented behaviour, both reach the same mailbox)

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm", new { publicUid = u1, token = t1 })).StatusCode);
        // The first redemption cleared the pending address, so the other link is dead (single use across the pair).
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm", new { publicUid = u2, token = t2 })).StatusCode);
    }

    [Fact]
    public async Task Replacing_the_pending_address_kills_the_earlier_link_and_the_earlier_mail_cannot_be_authorized_again()
    {
        var (old, first, second) = (Gmail(), Gmail(), Gmail());
        var user = await factory.CreateUserAsync(RoleKeys.Phi, old, emailConfirmed: true);
        var client = factory.NewClient();
        var (_, s) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        foreach (var address in new[] { first, second })
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(s!.Request(HttpMethod.Post, "/api/v1/auth/email/change", new { currentPassword = user.Password, email = address }))).StatusCode);
        var (uFirst, tFirst) = ParseLink(await WaitMailAsync(user.Id, first, "Confirm your new"), "confirm-email-change");
        var (uSecond, tSecond) = ParseLink(await WaitMailAsync(user.Id, second, "Confirm your new"), "confirm-email-change");

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm", new { publicUid = uFirst, token = tFirst })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm", new { publicUid = uSecond, token = tSecond })).StatusCode);
    }
}

// ---- Direct tests of the authorization decision against synthetic accounts and synthetic ledger rows (test catalog only). ----
// They live in the same class as the flow tests so this file adds ONE test host, not two: every host start closes older
// QUEUED ledger rows as LOST_ON_RESTART (EmailOutboxLedger.CloseLostAsync), which other suites' synthetic rows are exposed to.
public partial class AccountBoundFlowTests
{
    private async Task<(Guid UserId, long EntryId)> ArrangeAsync(string kind, string? email, bool confirmed, string? pending = null,
        string status = EmailOutboxStatuses.Queued, int ageMinutes = 0, AccountStatus account = AccountStatus.Active)
    {
        var u = await factory.CreateUserAsync(RoleKeys.Phi, email, confirmed);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var user = await db.Users.SingleAsync(x => x.Id == u.Id);
        user.PendingEmail = pending;
        user.PendingNormalizedEmail = pending?.ToUpperInvariant();
        user.AccountStatus = account;
        var entry = new EmailOutboxEntry
        {
            UserId = u.Id, Kind = kind, Status = status, QueuedAtUtc = ageMinutes > 0 ? DateTime.UtcNow.AddMinutes(-ageMinutes) : DateTime.UtcNow.AddHours(1), // future-dated: immune to another test host closing older QUEUED rows
        };
        db.EmailOutboxEntries.Add(entry);
        await db.SaveChangesAsync();
        return (u.Id, entry.Id);
    }

    private async Task<RecipientDecision> DecideAsync(string to, long? entryId)
    {
        using var scope = factory.Services.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IRecipientAuthorizer>();
        return await authorizer.AuthorizeAsync(new EmailMessage(to, "s", "b", entryId));
    }

    [Theory]
    [InlineData(EmailOutboxKinds.PasswordReset)]
    [InlineData(EmailOutboxKinds.PasswordChanged)]
    [InlineData(EmailOutboxKinds.EmailChangeNotice)]
    public async Task Verified_address_kinds_authorize_only_the_verified_address(string kind)
    {
        var a = Gmail();
        var (_, id) = await ArrangeAsync(kind, a, confirmed: true);
        Assert.Equal(RecipientDecision.Authorized, await DecideAsync(a, id));
        Assert.Equal(RecipientDecision.Authorized, await DecideAsync(a.ToUpperInvariant(), id)); // normalized comparison
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(Gmail(), id));                // any other address
        var (_, unverified) = await ArrangeAsync(kind, a = Gmail(), confirmed: false);
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(a, unverified));              // unverified address is not a recovery/notice target
    }

    [Fact]
    public async Task Verification_authorizes_only_the_unverified_own_address()
    {
        var a = Gmail();
        var (_, id) = await ArrangeAsync(EmailOutboxKinds.EmailVerification, a, confirmed: false);
        Assert.Equal(RecipientDecision.Authorized, await DecideAsync(a, id));
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(Gmail(), id));
        var (_, verified) = await ArrangeAsync(EmailOutboxKinds.EmailVerification, a = Gmail(), confirmed: true); // verified meanwhile: nothing to verify
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(a, verified));
    }

    [Fact]
    public async Task Change_verification_authorizes_only_the_current_pending_address_and_a_replaced_request_is_refused()
    {
        var pending = Gmail();
        var current = Gmail();
        var (userId, id) = await ArrangeAsync(EmailOutboxKinds.EmailChangeVerification, current, confirmed: true, pending: pending);
        Assert.Equal(RecipientDecision.Authorized, await DecideAsync(pending, id));
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(current, id));   // the verified address is not the target of this kind
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(Gmail(), id));

        var replacement = Gmail();                                                   // a newer request replaced the pending address
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            var u = await db.Users.SingleAsync(x => x.Id == userId);
            u.PendingEmail = replacement; u.PendingNormalizedEmail = replacement.ToUpperInvariant();
            await db.SaveChangesAsync();
        }
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(pending, id));   // the stale entry can no longer go out
        Assert.Equal(RecipientDecision.Authorized, await DecideAsync(replacement, id));

        var (_, noPending) = await ArrangeAsync(EmailOutboxKinds.EmailChangeVerification, Gmail(), confirmed: true, pending: null);
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(pending, noPending)); // completed or cancelled request
    }

    [Fact]
    public async Task Stale_non_queued_disabled_unknown_and_non_gmail_are_refused()
    {
        var a = Gmail();
        var (_, stale) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, a, true, ageMinutes: 11);
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(a, stale));
        var (_, fresh) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, a = Gmail(), true, ageMinutes: 9);
        Assert.Equal(RecipientDecision.Authorized, await DecideAsync(a, fresh));

        var (_, sent) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, a = Gmail(), true, status: EmailOutboxStatuses.Sent);
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(a, sent));          // replay of a finished entry
        var (_, dropped) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, a = Gmail(), true, status: EmailOutboxStatuses.Dropped);
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(a, dropped));

        var (_, disabled) = await ArrangeAsync(EmailOutboxKinds.EmailChangeNotice, a = Gmail(), true, account: AccountStatus.Disabled);
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(a, disabled));

        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(Gmail(), 999_999_999L));     // unknown entry
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(Gmail(), null));              // no entry id: nothing to bind to
        var nonGmail = $"ag.test.{Guid.NewGuid():N}"[..24] + "@example.com"; // the test catalog keeps rows between runs: unique per run
        var (_, any) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, nonGmail, true);
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(nonGmail, any)); // not a Gmail address
    }

    [Fact]
    public async Task A_notice_is_refused_once_the_address_it_was_queued_for_is_no_longer_the_account_address()
    {
        // Documents the confirmation race (decision D-1, notice-first ordering): strict binding fails closed, never open.
        var oldAddress = Gmail();
        var (userId, id) = await ArrangeAsync(EmailOutboxKinds.EmailChangeNotice, oldAddress, confirmed: true);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            var u = await db.Users.SingleAsync(x => x.Id == userId);
            var next = Gmail(); u.Email = next; u.NormalizedEmail = next.ToUpperInvariant();
            await db.SaveChangesAsync();
        }
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(oldAddress, id));
    }

    [Fact]
    public async Task Process_interruption_closes_claimed_and_unclaimed_entries_as_lost_and_they_can_never_be_sent_afterwards()
    {
        // Start-up closes QUEUED rows older than the new process (EmailOutboxLedger.CloseLostAsync). The cut-off is placed in the year 2000
        // so only this test's synthetic rows are affected; rows of other tests in the shared catalog are untouched.
        var cutoff = new DateTime(2000, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var a = Gmail(); var b = Gmail();
        var (_, unclaimed) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, a, true);
        var (_, claimed) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, b, true);
        var (_, afterRestart) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, Gmail(), true);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            await db.EmailOutboxEntries.Where(e => e.Id == unclaimed || e.Id == claimed).ExecuteUpdateAsync(s => s.SetProperty(e => e.QueuedAtUtc, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            await db.EmailOutboxEntries.Where(e => e.Id == afterRestart).ExecuteUpdateAsync(s => s.SetProperty(e => e.QueuedAtUtc, new DateTime(2000, 1, 3, 0, 0, 0, DateTimeKind.Utc)));
        }
        using (var scope = factory.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<EmailOutboxLedger>().TryClaimAsync(claimed)); // dispatch had started, then the process died

        using (var scope = factory.Services.CreateScope())
            Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<EmailOutboxLedger>().CloseLostAsync(cutoff));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            var rows = await db.EmailOutboxEntries.AsNoTracking().Where(e => e.Id == unclaimed || e.Id == claimed || e.Id == afterRestart).ToDictionaryAsync(e => e.Id);
            Assert.All(new[] { unclaimed, claimed }, id => Assert.Equal((EmailOutboxStatuses.Dropped, "LOST_ON_RESTART"), (rows[id].Status, rows[id].OutcomeCode)));
            Assert.Equal(EmailOutboxStatuses.Queued, rows[afterRestart].Status); // queued after the new process started: untouched
            var ledger = scope.ServiceProvider.GetRequiredService<EmailOutboxLedger>();
            Assert.False(await ledger.TryClaimAsync(unclaimed));
            Assert.False(await ledger.TryClaimAsync(claimed));
        }
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(a, unclaimed)); // a closed entry can never be authorized (no resend after restart)
        Assert.Equal(RecipientDecision.NotBound, await DecideAsync(b, claimed));
    }

    [Fact]
    public async Task A_ledger_entry_can_be_claimed_only_once()
    {
        var (_, id) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, Gmail(), true);
        async Task<bool> Claim(long entry)
        {
            using var scope = factory.Services.CreateScope(); // one context per caller, like one scope per dispatch
            return await scope.ServiceProvider.GetRequiredService<EmailOutboxLedger>().TryClaimAsync(entry);
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Claim(id)));
        Assert.Equal(1, results.Count(r => r));
        Assert.False(await Claim(id));
        var (_, sent) = await ArrangeAsync(EmailOutboxKinds.PasswordReset, Gmail(), true, status: EmailOutboxStatuses.Sent);
        Assert.False(await Claim(sent));
    }
}

/// <summary>The real sender: policy precedence, fail-closed behaviour, no bypass, no network for refusals.</summary>
public class AccountBoundSenderTests
{
    private sealed class FixedAuthorizer(RecipientDecision? decision, Exception? error = null) : IRecipientAuthorizer
    {
        public int Calls { get; private set; }
        public Task<RecipientDecision> AuthorizeAsync(EmailMessage message, CancellationToken ct = default)
        {
            Calls++;
            return error is null ? Task.FromResult(decision!.Value) : Task.FromException<RecipientDecision>(error);
        }
    }

    private static EmailOptions Options_(string policy, string? mode = null)
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // nothing listens: an authorized send fails locally with a refused connection, no external network
        return new EmailOptions
        {
            Mode = mode ?? EmailOptions.ModeSmtp, From = "sender@example.test", UserName = "sender@example.test", Password = "not-a-secret",
            FrontendBaseUrl = "https://aeroguard.test", AllowedRecipients = ["allowed@example.test"], RecipientPolicy = policy,
            Host = "127.0.0.1", Port = port, SendTimeoutSeconds = 5,
        };
    }

    private static SmtpEmailSender Sender(EmailOptions o, IRecipientAuthorizer? a) => new(Options.Create(o), NullLogger<SmtpEmailSender>.Instance, a);
    private static EmailMessage Msg(string to = "other@example.test") => new(to, "s", "b", 1);

    [Fact]
    public async Task Default_allowlist_policy_never_consults_the_authorizer_even_if_one_is_registered()
    {
        var a = new FixedAuthorizer(RecipientDecision.Authorized);
        Assert.Equal(EmailSendOutcome.RecipientNotAllowed, await Sender(Options_(RecipientPolicies.Allowlist), a).SendAsync(Msg()));
        Assert.Equal(0, a.Calls);
    }

    [Fact]
    public async Task Account_bound_authorized_recipient_proceeds_to_the_send_attempt() =>
        Assert.Equal(EmailSendOutcome.Failed, await Sender(Options_(RecipientPolicies.AccountBound), new FixedAuthorizer(RecipientDecision.Authorized)).SendAsync(Msg()));

    [Fact]
    public async Task Account_bound_refusal_is_final_and_makes_no_connection()
    {
        var a = new FixedAuthorizer(RecipientDecision.NotBound);
        Assert.Equal(EmailSendOutcome.RecipientNotAccountBound, await Sender(Options_(RecipientPolicies.AccountBound), a).SendAsync(Msg()));
        Assert.Equal(1, a.Calls);
        Assert.Equal(EmailSendOutcome.RecipientNotAccountBound, await Sender(Options_(RecipientPolicies.AccountBound), null).SendAsync(Msg())); // no authorizer: closed
    }

    [Fact]
    public async Task Authorizer_error_or_exception_sends_nothing()
    {
        Assert.Equal(EmailSendOutcome.Failed, await Sender(Options_(RecipientPolicies.AccountBound), new FixedAuthorizer(RecipientDecision.Error)).SendAsync(Msg()));
        Assert.Equal(EmailSendOutcome.Failed, await Sender(Options_(RecipientPolicies.AccountBound), new FixedAuthorizer(null, new InvalidOperationException("boom"))).SendAsync(Msg()));
    }

    [Fact]
    public async Task Under_account_bound_the_static_allowlist_cannot_authorize_and_disabled_mode_overrides_everything()
    {
        // An address that is on the fixed allowlist but not bound to the message's account/kind is refused under AccountBound.
        var refused = new FixedAuthorizer(RecipientDecision.NotBound);
        Assert.Equal(EmailSendOutcome.RecipientNotAccountBound, await Sender(Options_(RecipientPolicies.AccountBound), refused).SendAsync(Msg("allowed@example.test")));
        Assert.Equal(1, refused.Calls);
        Assert.Equal(EmailSendOutcome.RecipientNotAccountBound, await Sender(Options_(RecipientPolicies.AccountBound), null).SendAsync(Msg("allowed@example.test")));
        // ...and the same allowlisted address is still served under the separate Allowlist policy (rollback path).
        Assert.Equal(EmailSendOutcome.Failed, await Sender(Options_(RecipientPolicies.Allowlist), refused).SendAsync(Msg("allowed@example.test"))); // reached SMTP
        Assert.Equal(1, refused.Calls); // the authorizer was not consulted under Allowlist

        Assert.Equal(EmailSendOutcome.Disabled, await Sender(Options_(RecipientPolicies.AccountBound, EmailOptions.ModeDisabled), new FixedAuthorizer(RecipientDecision.Authorized)).SendAsync(Msg()));
    }

    [Fact]
    public void Policy_configuration_is_validated_and_allowlist_stays_the_default()
    {
        Assert.Equal(RecipientPolicies.Allowlist, new EmailOptions().RecipientPolicy);
        var empty = Options_(RecipientPolicies.Allowlist); empty.AllowedRecipients = [];
        Assert.NotNull(empty.Validate());                                    // Allowlist still needs an allowlist
        var bound = Options_(RecipientPolicies.AccountBound); bound.AllowedRecipients = [];
        Assert.Null(bound.Validate());                                       // AccountBound does not
        Assert.False(bound.AllowAllRecipients);
        bound.AllowAllRecipients = true;                                     // AccountBound + AllowAll could bypass the binding: rejected at startup
        Assert.NotNull(bound.Validate());
        Assert.NotNull(new EmailOptions { RecipientPolicy = RecipientPolicies.AccountBound, AllowAllRecipients = true }.Validate()); // also when Disabled
        foreach (var bad in new[] { "accountbound", "AllowAll", "", "Everyone" })
        {
            var o = Options_(bad);
            Assert.NotNull(o.Validate());
            Assert.NotNull(new EmailOptions { RecipientPolicy = bad }.Validate()); // also in Disabled mode: fail closed at startup
        }
    }
}

// Option C (Abi-approved): UserID + temporary password + sign-in link are mailed to the new account's own address.
// Same class as the other flow tests so this file still adds ONE test host.
public partial class AccountBoundFlowTests
{
    private sealed record CreatedBody(string PublicUid, string RoleKey, string TemporaryPassword, bool CredentialMailQueued);

    [Fact]
    public async Task Creating_an_account_mails_uid_temporary_password_and_link_to_its_own_non_allowlisted_address()
    {
        await factory.EnsureSeededAsync();
        var sa = await factory.CreateUserAsync(RoleKeys.SuperAdmin);
        var client = factory.NewClient();
        var (_, saSession) = await Session.LoginAsync(client, sa.PublicUid, sa.Password);
        var address = Gmail();

        var response = await client.SendAsync(saSession!.Request(HttpMethod.Post, "/api/v1/accounts/sphi",
            new { fullName = "Synthetic Credential SPHI", email = address, organizationUnitCode = AeroGuardApiFactory.Unit }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreatedBody>())!;
        Assert.True(created.CredentialMailQueued);

        var mail = await factory.Mail.WaitForAsync(address, "Your AeroGuard account");
        Assert.Contains($"UserID: {created.PublicUid}", mail.TextBody);
        Assert.Contains($"Temporary password: {created.TemporaryPassword}", mail.TextBody);
        Assert.Contains("https://aeroguard.test/login", mail.TextBody);
        Assert.DoesNotContain("token=", mail.TextBody);

        // The temporary password in the mail really is the account's password, and it is still restricted to a password change.
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier = created.PublicUid, password = created.TemporaryPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.PublicUid == created.PublicUid);
        var row = Assert.Single(await LedgerAsync(user.Id));
        Assert.Equal((EmailOutboxKinds.EmailVerification, EmailOutboxStatuses.Sent, "SENT"), (row.Kind, row.Status, row.OutcomeCode));
        Assert.Contains(db.AccountSecurityEvents.Where(e => e.UserId == user.Id).Select(e => e.EventType), t => t == "ACCOUNT_CREDENTIAL_EMAIL_QUEUED");
        // The audit trail and the ledger never carry the secret.
        Assert.DoesNotContain(db.AccountSecurityEvents.Where(e => e.UserId == user.Id).Select(e => e.Detail ?? ""), d => d.Contains(created.TemporaryPassword));
    }

    [Fact]
    public async Task A_phi_without_an_address_gets_no_mail_and_a_failing_mail_never_fails_the_creation()
    {
        await factory.EnsureSeededAsync();
        var sphi = await factory.CreateUserAsync(RoleKeys.Sphi, Gmail(), emailConfirmed: true);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, sphi.PublicUid, sphi.Password);

        var noAddress = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/accounts/phi", new { fullName = "Synthetic PHI" }));
        Assert.Equal(HttpStatusCode.Created, noAddress.StatusCode);
        Assert.False((await noAddress.Content.ReadFromJsonAsync<CreatedBody>())!.CredentialMailQueued);

        var address = Gmail();
        factory.Mail.FailSubjectPart = "Your AeroGuard account";
        try
        {
            var failing = await client.SendAsync(session.Request(HttpMethod.Post, "/api/v1/accounts/phi", new { fullName = "Synthetic PHI 2", email = address }));
            Assert.Equal(HttpStatusCode.Created, failing.StatusCode);
            var body = (await failing.Content.ReadFromJsonAsync<CreatedBody>())!;
            Assert.False(string.IsNullOrEmpty(body.TemporaryPassword)); // the creator still gets the secret once
            using var scope = factory.Services.CreateScope();
            var user = await scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>().Users.AsNoTracking().SingleAsync(u => u.PublicUid == body.PublicUid);
            var row = Assert.Single(await LedgerAsync(user.Id));
            Assert.Equal(EmailOutboxStatuses.Failed, row.Status);
            Assert.DoesNotContain(factory.Mail.Sent, m => m.To == address);
        }
        finally { factory.Mail.FailSubjectPart = null; }
    }
}
