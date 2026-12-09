using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Auth;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AeroGuard.Api.Tests;

/// <summary>Captures queued account e-mails instead of delivering them (no network in tests).</summary>
public sealed class CapturingEmailSender : IEmailSender
{
    public ConcurrentQueue<EmailMessage> Sent { get; } = new();

    public Task<EmailSendOutcome> SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        Sent.Enqueue(message);
        return Task.FromResult(EmailSendOutcome.Sent);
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
        throw new TimeoutException($"No '{subjectPart}' e-mail was dispatched.");
    }

    public int CountTo(string to) => Sent.Count(x => x.To == to);
}

public class RecoveryApiFactory : AeroGuardApiFactory
{
    public CapturingEmailSender Mail { get; } = new();

    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
    [
        new("Email:FrontendBaseUrl", "https://aeroguard.test"),
        new("Email:MaxMailsPerAccountPerHour", "3"),
    ];

    protected override void ConfigureTestServices(IServiceCollection services) => services.AddSingleton<IEmailSender>(Mail);
}

/// <summary>AUTH-SMTP (Abi, 8 Dec 2026): e-mail self-service reset for PHI/SPHI, Super Admin refused, verification.</summary>
public class AccountRecoveryTests(RecoveryApiFactory factory) : IClassFixture<RecoveryApiFactory>
{
    private const string NewPassword = "Brand-New-Lantern-Pass-42";
    private const string Accepted = "If this account can be recovered by e-mail, a reset link has been sent to its verified address.";

    private static string Gmail() => $"ag.test.{Guid.NewGuid():N}"[..24] + "@gmail.com";

    private static (string Uid, string Token) ParseLink(EmailMessage m, string page)
    {
        var match = Regex.Match(m.TextBody, $@"https://aeroguard\.test/{page}#uid=([^&\s]+)&token=(\S+)");
        Assert.True(match.Success, "link with the token in the URL fragment");
        return (Uri.UnescapeDataString(match.Groups[1].Value), Uri.UnescapeDataString(match.Groups[2].Value));
    }

    private async Task<HttpResponseMessage> RequestAsync(string identifier) =>
        await factory.NewClient().PostAsJsonAsync("/api/v1/auth/password-reset/request", new { identifier });

    private async Task<HttpResponseMessage> ConfirmAsync(string uid, string token, string password = NewPassword) =>
        await factory.NewClient().PostAsJsonAsync("/api/v1/auth/password-reset/confirm", new { publicUid = uid, token, newPassword = password });

    [Fact]
    public async Task Phi_resets_by_email_old_password_and_sessions_die_link_is_single_use()
    {
        var email = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: true);
        var client = factory.NewClient();
        var (_, oldSession) = await Session.LoginAsync(client, user.PublicUid, user.Password);

        var request = await RequestAsync(user.PublicUid);
        Assert.Equal(HttpStatusCode.Accepted, request.StatusCode);
        var mail = await factory.Mail.WaitForAsync(email, "password reset");
        Assert.DoesNotContain(user.Password, mail.TextBody);
        var (uid, token) = ParseLink(mail, "reset-password");
        Assert.Equal(user.PublicUid, uid);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(oldSession!.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ConfirmAsync(uid, token)).StatusCode);
        // The old access token dies at once too (session check on every request), not only its refresh token.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(oldSession.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Session.LoginAsync(client, user.PublicUid, user.Password)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Session.LoginAsync(client, user.PublicUid, NewPassword)).Response.StatusCode);
        var refresh = await client.SendAsync(oldSession!.Request(HttpMethod.Post, "/api/v1/auth/refresh", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

        var reuse = await ConfirmAsync(uid, token, "Another-Fresh-Pass-77x");
        Assert.Equal(HttpStatusCode.BadRequest, reuse.StatusCode);
        Assert.Contains("invalid or has expired", await reuse.Content.ReadAsStringAsync());
        await factory.Mail.WaitForAsync(email, "password was changed");
    }

    [Fact]
    public async Task Sphi_can_request_by_verified_email_address()
    {
        var email = Gmail();
        await factory.CreateUserAsync(RoleKeys.Sphi, email, emailConfirmed: true);
        Assert.Equal(HttpStatusCode.Accepted, (await RequestAsync(email.ToUpperInvariant())).StatusCode);
        await factory.Mail.WaitForAsync(email, "password reset");
    }

    [Fact]
    public async Task Unknown_unverified_and_super_admin_get_the_identical_answer_and_no_mail()
    {
        var adminMail = Gmail();
        var admin = await factory.CreateUserAsync(RoleKeys.SuperAdmin, adminMail, emailConfirmed: true);
        var unverifiedMail = Gmail();
        var unverified = await factory.CreateUserAsync(RoleKeys.Phi, unverifiedMail, emailConfirmed: false);

        foreach (var identifier in new[] { admin.PublicUid, adminMail, unverified.PublicUid, unverifiedMail, "AG-999999999", Gmail(), "" })
        {
            var response = await RequestAsync(identifier);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Contains(Accepted, await response.Content.ReadAsStringAsync());
        }
        await Task.Delay(500); // give the dispatch worker time to (not) send
        Assert.Equal(0, factory.Mail.CountTo(adminMail));
        Assert.Equal(0, factory.Mail.CountTo(unverifiedMail));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        Assert.True(await db.AccountSecurityEvents.AnyAsync(e => e.UserId == admin.Id && e.EventType == "PASSWORD_RESET_REFUSED"
                                                                  && e.Detail!.Contains("administrator-assisted")));
    }

    [Fact]
    public async Task Super_admin_cannot_redeem_a_reset_token_either()
    {
        var admin = await factory.CreateUserAsync(RoleKeys.SuperAdmin, Gmail(), emailConfirmed: true);
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DataAccess.Identity.ApplicationUser>>();
        var token = await users.GeneratePasswordResetTokenAsync((await users.FindByIdAsync(admin.Id.ToString()))!);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConfirmAsync(admin.PublicUid, token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Session.LoginAsync(factory.NewClient(), admin.PublicUid, admin.Password)).Response.StatusCode);
    }

    [Fact]
    public async Task Tampered_token_and_weak_password_are_rejected_and_the_link_still_works_after_a_weak_try()
    {
        var email = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: true);
        await RequestAsync(user.PublicUid);
        var (uid, token) = ParseLink(await factory.Mail.WaitForAsync(email, "password reset"), "reset-password");

        Assert.Equal(HttpStatusCode.BadRequest, (await ConfirmAsync(uid, token[..^4] + "AAAA")).StatusCode);
        var weak = await ConfirmAsync(uid, token, "password");
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.DoesNotContain("invalid or has expired", await weak.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await ConfirmAsync(uid, token)).StatusCode);
    }

    [Fact]
    public async Task Concurrent_redemptions_of_one_token_succeed_exactly_once()
    {
        var email = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: true);
        await RequestAsync(user.PublicUid);
        var (uid, token) = ParseLink(await factory.Mail.WaitForAsync(email, "password reset"), "reset-password");

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => ConfirmAsync(uid, token, $"Parallel-Reset-Pass-{i}x")));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.NoContent));
        Assert.All(results.Where(r => r.StatusCode != HttpStatusCode.NoContent), r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
    }

    [Fact]
    public async Task Per_account_limit_caps_reset_mails()
    {
        var email = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: true);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Accepted, (await RequestAsync(user.PublicUid)).StatusCode);
        await Task.Delay(500);
        Assert.Equal(3, factory.Mail.CountTo(email));
    }

    [Fact]
    public async Task Signed_in_user_verifies_own_email_then_can_recover()
    {
        var email = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: false);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);

        var send = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email/verification"));
        Assert.Equal(HttpStatusCode.Accepted, send.StatusCode);
        var (uid, token) = ParseLink(await factory.Mail.WaitForAsync(email, "Verify"), "verify-email");

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = uid, token = "x" + token })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = uid, token })).StatusCode);

        var again = await client.SendAsync(session.Request(HttpMethod.Post, "/api/v1/auth/email/verification"));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode); // already verified

        await RequestAsync(user.PublicUid);
        await factory.Mail.WaitForAsync(email, "password reset");
    }

    [Fact]
    public async Task Unverified_address_is_corrected_with_the_current_password_and_old_links_die()
    {
        var typo = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, typo, emailConfirmed: false);
        var taken = Gmail();
        await factory.CreateUserAsync(RoleKeys.Phi, taken, emailConfirmed: true);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        Task<HttpResponseMessage> Correct(string password, string address) =>
            client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email", new { currentPassword = password, email = address }));

        await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email/verification"));
        var (uid, oldToken) = ParseLink(await factory.Mail.WaitForAsync(typo, "Verify"), "verify-email");

        var fixedAddress = Gmail();
        Assert.Equal(HttpStatusCode.BadRequest, (await Correct("Wrong-Password-123x", fixedAddress)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Correct(user.Password, "someone@example.com")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Correct(user.Password, taken)).StatusCode);

        var ok = await Correct(user.Password, fixedAddress);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var body = await ok.Content.ReadAsStringAsync();
        Assert.Contains(fixedAddress, body);
        Assert.Contains("\"emailVerified\":false", body);

        // The link sent to the mistyped address no longer verifies anything.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = uid, token = oldToken })).StatusCode);

        await client.SendAsync(session.Request(HttpMethod.Post, "/api/v1/auth/email/verification"));
        var (_, token) = ParseLink(await factory.Mail.WaitForAsync(fixedAddress, "Verify"), "verify-email");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = uid, token })).StatusCode);
        Assert.Contains("\"emailVerified\":true", await (await client.SendAsync(session.Request(HttpMethod.Get, "/api/v1/auth/me"))).Content.ReadAsStringAsync());

        // Once verified, the address cannot be changed on this path (needs pending-address storage, M-FP).
        Assert.Equal(HttpStatusCode.Conflict, (await Correct(user.Password, Gmail())).StatusCode);
    }

    [Fact]
    public async Task Verification_link_is_single_use_and_bound_to_its_own_account()
    {
        var emailA = Gmail();
        var a = await factory.CreateUserAsync(RoleKeys.Phi, emailA, emailConfirmed: false);
        var b = await factory.CreateUserAsync(RoleKeys.Phi, Gmail(), emailConfirmed: false);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, a.PublicUid, a.Password);
        await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email/verification"));
        var (uid, token) = ParseLink(await factory.Mail.WaitForAsync(emailA, "Verify"), "verify-email");

        // A's token presented for B: refused, B stays unverified.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = b.PublicUid, token })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = uid, token })).StatusCode);
        var replay = await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = uid, token });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Contains("invalid or has expired", await replay.Content.ReadAsStringAsync());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        Assert.False(await db.Users.Where(u => u.Id == b.Id).Select(u => u.EmailConfirmed).SingleAsync());
        Assert.True(await db.Users.Where(u => u.Id == a.Id).Select(u => u.EmailConfirmed).SingleAsync());
    }

    [Fact]
    public async Task D55_failed_reset_keeps_the_lockout_and_only_a_successful_reset_clears_it()
    {
        var email = Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: true);
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DataAccess.Identity.ApplicationUser>>();
            var u = (await users.FindByIdAsync(user.Id.ToString()))!;
            await users.SetLockoutEnabledAsync(u, true);
            Assert.True((await users.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddMinutes(15))).Succeeded);
        }
        var client = factory.NewClient();
        Assert.NotEqual(HttpStatusCode.OK, (await Session.LoginAsync(client, user.PublicUid, user.Password)).Response.StatusCode);

        await RequestAsync(user.PublicUid);
        var (uid, token) = ParseLink(await factory.Mail.WaitForAsync(email, "password reset"), "reset-password");
        Assert.Equal(HttpStatusCode.BadRequest, (await ConfirmAsync(uid, token[..^4] + "AAAA")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConfirmAsync(uid, token, "password")).StatusCode);

        async Task<DateTimeOffset?> LockoutEnd()
        {
            using var s = factory.Services.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            return await db.Users.Where(x => x.Id == user.Id).Select(x => x.LockoutEnd).SingleAsync();
        }
        Assert.True(await LockoutEnd() > DateTimeOffset.UtcNow, "failed resets must not unlock");
        Assert.NotEqual(HttpStatusCode.OK, (await Session.LoginAsync(client, user.PublicUid, user.Password)).Response.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await ConfirmAsync(uid, token)).StatusCode);
        Assert.Null(await LockoutEnd());
        Assert.Equal(HttpStatusCode.OK, (await Session.LoginAsync(client, user.PublicUid, NewPassword)).Response.StatusCode);
    }

    [Fact]
    public async Task Availability_reports_off_while_smtp_is_disabled()
    {
        var body = await factory.NewClient().GetStringAsync("/api/v1/auth/recovery");
        Assert.Contains("\"emailRecovery\":false", body);
    }

    [Fact]
    public async Task Verification_requires_a_signed_in_user()
    {
        var response = await factory.NewClient().PostAsync("/api/v1/auth/email/verification", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var correct = await factory.NewClient().PostAsJsonAsync("/api/v1/auth/email", new { currentPassword = "x", email = Gmail() });
        Assert.Equal(HttpStatusCode.Unauthorized, correct.StatusCode);
    }
}

/// <summary>Token lifetime is enforced (lifespan shortened for the test only).</summary>
public class ShortTokenRecoveryFactory : RecoveryApiFactory
{
    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);
        services.PostConfigure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromSeconds(1));
    }
}

public class AccountRecoveryExpiryTests(ShortTokenRecoveryFactory factory) : IClassFixture<ShortTokenRecoveryFactory>
{
    [Fact]
    public async Task Expired_reset_token_is_rejected()
    {
        var email = $"ag.exp.{Guid.NewGuid():N}"[..22] + "@gmail.com";
        var user = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: true);
        await factory.NewClient().PostAsJsonAsync("/api/v1/auth/password-reset/request", new { identifier = user.PublicUid });
        var mail = await factory.Mail.WaitForAsync(email, "password reset");
        var m = Regex.Match(mail.TextBody, @"#uid=([^&\s]+)&token=(\S+)");
        await Task.Delay(2500);
        var response = await factory.NewClient().PostAsJsonAsync("/api/v1/auth/password-reset/confirm",
            new { publicUid = Uri.UnescapeDataString(m.Groups[1].Value), token = Uri.UnescapeDataString(m.Groups[2].Value), newPassword = "Late-Arrival-Pass-31x" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("invalid or has expired", doc.RootElement.GetRawText());
    }

    [Fact]
    public async Task Expired_verification_link_is_rejected()
    {
        var email = $"ag.vex.{Guid.NewGuid():N}"[..22] + "@gmail.com";
        var user = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: false);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email/verification"));
        var m = Regex.Match((await factory.Mail.WaitForAsync(email, "Verify")).TextBody, @"#uid=([^&\s]+)&token=(\S+)");
        await Task.Delay(2500);
        var response = await client.PostAsJsonAsync("/api/v1/auth/email/confirm",
            new { publicUid = Uri.UnescapeDataString(m.Groups[1].Value), token = Uri.UnescapeDataString(m.Groups[2].Value) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

/// <summary>The real sender fails closed without touching the network.</summary>
public class SmtpEmailSenderTests
{
    private static SmtpEmailSender Sender(EmailOptions o) => new(Options.Create(o), NullLogger<SmtpEmailSender>.Instance);

    private static EmailOptions Smtp() => new()
    {
        Mode = EmailOptions.ModeSmtp, From = "sender@example.test", UserName = "sender@example.test", Password = "not-a-secret",
        FrontendBaseUrl = "https://aeroguard.test", AllowedRecipients = ["allowed@example.test"],
    };

    [Fact]
    public async Task Disabled_by_default_sends_nothing() =>
        Assert.Equal(EmailSendOutcome.Disabled, await Sender(new EmailOptions()).SendAsync(new EmailMessage("a@example.test", "s", "b")));

    [Fact]
    public async Task Recipient_outside_the_allowlist_is_refused_before_any_connection() =>
        Assert.Equal(EmailSendOutcome.RecipientNotAllowed, await Sender(Smtp()).SendAsync(new EmailMessage("other@example.test", "s", "b")));

    [Fact]
    public async Task Smtp_failure_returns_failed_and_never_logs_the_password_or_body()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // nothing listens: the connection is refused locally, no external network
        var o = Smtp(); o.Host = "127.0.0.1"; o.Port = port; o.Password = "pw-must-not-be-logged-9137"; o.SendTimeoutSeconds = 5;
        var log = new CapturingLogger();

        var outcome = await new SmtpEmailSender(Options.Create(o), log).SendAsync(new EmailMessage("allowed@example.test", "s", "body-with-link-4471"));

        Assert.Equal(EmailSendOutcome.Failed, outcome);
        Assert.NotEmpty(log.Lines);
        Assert.DoesNotContain(log.Lines, l => l.Contains("pw-must-not-be-logged-9137") || l.Contains("body-with-link-4471") || l.Contains("allowed@example.test"));
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<SmtpEmailSender>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? ex, Func<TState, Exception?, string> f) =>
            Lines.Add(f(state, ex) + ex);
    }

    [Fact]
    public void Configuration_fails_closed()
    {
        Assert.Null(new EmailOptions().Validate());
        Assert.Null(Smtp().Validate());
        var noAllowlist = Smtp(); noAllowlist.AllowedRecipients = [];
        Assert.NotNull(noAllowlist.Validate());
        var noPassword = Smtp(); noPassword.Password = null;
        Assert.NotNull(noPassword.Validate());
        var plainHttp = Smtp(); plainHttp.FrontendBaseUrl = "http://aeroguard.example";
        Assert.NotNull(plainHttp.Validate());
        var badMode = Smtp(); badMode.Mode = "Console";
        Assert.NotNull(badMode.Validate());
    }
}
