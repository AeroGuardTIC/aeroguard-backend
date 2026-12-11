using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Auth;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests;

/// <summary>I-F4 gate switched on with a (captured, never delivered) Smtp configuration.</summary>
public class GateOnApiFactory : RecoveryApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings => base.ExtraSettings.Concat(
    [
        new("EmailVerificationGate:Enabled", "true"),
        new("Email:Mode", "Smtp"),
        new("Email:From", "sender@example.test"),
        new("Email:UserName", "sender@example.test"),
        new("Email:Password", "not-a-secret"),
        new("Email:AllowAllRecipients", "true"),
    ]);
}

/// <summary>Switched on, but e-mail delivery is not configured: the gate must stay inactive (no lockout).</summary>
public class GateOnWithoutSmtpApiFactory : RecoveryApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        base.ExtraSettings.Concat([new KeyValuePair<string, string?>("EmailVerificationGate:Enabled", "true")]);
}

internal static class GateTestKit
{
    public const string Code = "EMAIL_VERIFICATION_REQUIRED";
    public static readonly object ResetBody = new { verificationMethod = "PHONE", reference = "IF4-REQ-1" };

    public static string Gmail() => $"ag.gate.{Guid.NewGuid():N}"[..24] + "@gmail.com";

    public static async Task<Session> LoginAsync(HttpClient client, TestUser user)
    {
        var (response, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return session!;
    }

    public static Task<HttpResponseMessage> SendAsync(HttpClient client, Session s, HttpMethod method, string url, object? json = null) =>
        client.SendAsync(s.Request(method, url, json));

    public static async Task AssertGatedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(Code, await response.Content.ReadAsStringAsync());
    }

    public static async Task<bool> RequiredFlagAsync(HttpClient client, Session s)
    {
        var me = await SendAsync(client, s, HttpMethod.Get, "/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        return (await me.Content.ReadFromJsonAsync<UserProfile>())!.EmailVerificationRequired;
    }
}

public class EmailVerificationGateOffTests(RecoveryApiFactory factory) : IClassFixture<RecoveryApiFactory>
{
    [Fact]
    public async Task Default_gate_off_keeps_normal_access_but_decision5_blocks_unverified_officer_resets()
    {
        var client = factory.NewClient();
        var phi = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        var sphi = await factory.CreateUserAsync(RoleKeys.Sphi, GateTestKit.Gmail(), emailConfirmed: false);
        var p = await GateTestKit.LoginAsync(client, phi);
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, p, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        Assert.False(await GateTestKit.RequiredFlagAsync(client, p));

        var url = $"/api/v1/accounts/{phi.PublicUid}/reset";
        var s = await GateTestKit.LoginAsync(client, sphi);
        var refused = await GateTestKit.SendAsync(client, s, HttpMethod.Post, url, GateTestKit.ResetBody);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("\"code\":\"FORBIDDEN\"", await refused.Content.ReadAsStringAsync());
        Assert.NotNull((await Session.LoginAsync(client, phi.PublicUid, phi.Password)).Session);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            var denial = Assert.Single(await db.AccountSecurityEvents.AsNoTracking()
                .Where(e => e.UserId == phi.Id && e.EventType == "ASSISTED_RESET_REFUSED").ToListAsync());
            Assert.Equal(sphi.Id, denial.ActorUserId);
        }

        var verified = await GateTestKit.LoginAsync(client,
            await factory.CreateUserAsync(RoleKeys.Sphi, GateTestKit.Gmail(), emailConfirmed: true));
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, verified, HttpMethod.Post, url, GateTestKit.ResetBody)).StatusCode);
    }
}

public class EmailVerificationGateWithoutSmtpTests(GateOnWithoutSmtpApiFactory factory) : IClassFixture<GateOnWithoutSmtpApiFactory>
{
    [Fact]
    public async Task Enabled_without_mail_delivery_stays_inactive_so_nobody_is_locked_out()
    {
        var client = factory.NewClient();
        var phi = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        var p = await GateTestKit.LoginAsync(client, phi);
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, p, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        Assert.False(await GateTestKit.RequiredFlagAsync(client, p));

        // I-F4 cannot gate general traffic without SMTP, but Decision 5 still protects assisted reset.
        var unverifiedOfficer = await factory.CreateUserAsync(RoleKeys.Sphi, GateTestKit.Gmail(), emailConfirmed: false);
        var officer = await GateTestKit.LoginAsync(client, unverifiedOfficer);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await GateTestKit.SendAsync(client, officer, HttpMethod.Post,
                $"/api/v1/accounts/{phi.PublicUid}/reset", GateTestKit.ResetBody)).StatusCode);
    }
}

public class EmailVerificationGateTests(GateOnApiFactory factory) : IClassFixture<GateOnApiFactory>
{
    private static (string Uid, string Token) ParseLink(EmailMessage m, string page)
    {
        var match = Regex.Match(m.TextBody, $@"https://aeroguard\.test/{page}#uid=([^&\s]+)&token=(\S+)");
        Assert.True(match.Success, "link with the token in the URL fragment");
        return (Uri.UnescapeDataString(match.Groups[1].Value), Uri.UnescapeDataString(match.Groups[2].Value));
    }

    private async Task VerifyOwnEmailAsync(HttpClient client, Session s, string email)
    {
        Assert.Equal(HttpStatusCode.Accepted, (await GateTestKit.SendAsync(client, s, HttpMethod.Post, "/api/v1/auth/email/verification")).StatusCode);
        var (uid, token) = ParseLink(await factory.Mail.WaitForAsync(email, "Verify"), "verify-email");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/confirm", new { publicUid = uid, token })).StatusCode);
    }

    private async Task AddVerificationOutboxAsync(Guid userId, string status, DateTime queuedAtUtc, DateTime? completedAtUtc)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        db.EmailOutboxEntries.Add(new EmailOutboxEntry
        {
            UserId = userId, Kind = EmailOutboxKinds.EmailVerification, Status = status, QueuedAtUtc = queuedAtUtc,
            CompletedAtUtc = completedAtUtc, LastAttemptAtUtc = completedAtUtc, Attempts = completedAtUtc is null ? 0 : 1,
            OutcomeCode = status == EmailOutboxStatuses.Failed ? "ERROR_SmtpException" : null,
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<AccountSecurityEvent>> EventsAsync(Guid userId, string type)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        return await db.AccountSecurityEvents.AsNoTracking().Where(e => e.UserId == userId && e.EventType == type).ToListAsync();
    }

    [Fact]
    public async Task Unverified_account_is_limited_to_the_allowlist_and_released_at_once_after_verifying()
    {
        var client = factory.NewClient();
        var email = GateTestKit.Gmail();
        var phi = await factory.CreateUserAsync(RoleKeys.Phi, email, emailConfirmed: false);
        var s = await GateTestKit.LoginAsync(client, phi); // sign-in itself is not blocked

        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/missions"));
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/dashboard"));
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/notifications"));
        Assert.True(await GateTestKit.RequiredFlagAsync(client, s));

        // Refresh (anonymous + CSRF) stays reachable and the new token is still gated (no stale "verified" state).
        var refresh = await client.SendAsync(s.Request(HttpMethod.Post, "/api/v1/auth/refresh", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var body = await refresh.Content.ReadFromJsonAsync<Session.LoginBody>();
        s = new Session { AccessToken = body!.AccessToken, Cookies = Session.ReadCookies(refresh) };
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/missions"));

        await VerifyOwnEmailAsync(client, s, email);
        // The same access token works now: the state is read from the database on every request.
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        Assert.False(await GateTestKit.RequiredFlagAsync(client, s));

        var logout = await client.SendAsync(s.Request(HttpMethod.Post, "/api/v1/auth/logout", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
    }

    [Fact]
    public async Task Verified_accounts_are_not_affected()
    {
        var client = factory.NewClient();
        foreach (var role in new[] { RoleKeys.Phi, RoleKeys.Sphi, RoleKeys.SuperAdmin })
        {
            var s = await GateTestKit.LoginAsync(client, await factory.CreateUserAsync(role, GateTestKit.Gmail(), emailConfirmed: true));
            var url = role == RoleKeys.Phi ? "/api/v1/missions" : "/api/v1/accounts";
            Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, s, HttpMethod.Get, url)).StatusCode);
            Assert.False(await GateTestKit.RequiredFlagAsync(client, s));
        }
    }

    [Fact]
    public async Task Unverified_officers_and_accounts_without_an_address_keep_their_verify_and_correct_paths()
    {
        var client = factory.NewClient();
        foreach (var role in new[] { RoleKeys.Sphi, RoleKeys.SuperAdmin })
        {
            var mail = GateTestKit.Gmail();
            var s = await GateTestKit.LoginAsync(client, await factory.CreateUserAsync(role, mail, emailConfirmed: false));
            await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/accounts"));
            Assert.True(await GateTestKit.RequiredFlagAsync(client, s));
            // The whole path works for both roles, Super Admin included: mail, link, release.
            await VerifyOwnEmailAsync(client, s, mail);
            Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/accounts")).StatusCode);
        }

        // No address at all: the own-address correction stays reachable (it re-proves the password, stays unverified).
        var none = await factory.CreateUserAsync(RoleKeys.Phi);
        var n = await GateTestKit.LoginAsync(client, none);
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, n, HttpMethod.Get, "/api/v1/missions"));
        var correct = await GateTestKit.SendAsync(client, n, HttpMethod.Post, "/api/v1/auth/email", new { currentPassword = none.Password, email = GateTestKit.Gmail() });
        Assert.Equal(HttpStatusCode.OK, correct.StatusCode);
        Assert.Contains("\"emailVerified\":false", await correct.Content.ReadAsStringAsync());
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, n, HttpMethod.Get, "/api/v1/missions"));
    }

    [Fact]
    public async Task First_login_with_a_temporary_password_is_not_deadlocked_and_decision5_allows_a_verified_officer()
    {
        var client = factory.NewClient();
        var sphi = await GateTestKit.LoginAsync(client, await factory.CreateUserAsync(RoleKeys.Sphi, GateTestKit.Gmail(), emailConfirmed: true));
        var phi = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        var reset = await GateTestKit.SendAsync(client, sphi, HttpMethod.Post, $"/api/v1/accounts/{phi.PublicUid}/reset", GateTestKit.ResetBody);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var temporary = (await reset.Content.ReadFromJsonAsync<CreatedBody>())!.TemporaryPassword;

        var (login, temp) = await Session.LoginAsync(client, phi.PublicUid, temporary);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var email = GateTestKit.Gmail();
        var change = await GateTestKit.SendAsync(client, temp!, HttpMethod.Post, "/api/v1/auth/change-password",
            new { currentPassword = temporary, newPassword = "Gate-Fresh-Lantern-Pass-91", email });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        var s = new Session { AccessToken = (await change.Content.ReadFromJsonAsync<Session.LoginBody>())!.AccessToken, Cookies = Session.ReadCookies(change) };

        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/missions"));
        await VerifyOwnEmailAsync(client, s, email);
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/missions")).StatusCode);
    }

    [Fact]
    public async Task Decision5_unverified_officer_cannot_reset_others_until_verifying_and_target_is_untouched()
    {
        var client = factory.NewClient();
        var sphiMail = GateTestKit.Gmail();
        var sphiUser = await factory.CreateUserAsync(RoleKeys.Sphi, sphiMail, emailConfirmed: false);
        var phi = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: true);
        var sphi = await GateTestKit.LoginAsync(client, sphiUser);
        var url = $"/api/v1/accounts/{phi.PublicUid}/reset";

        // Without an exception the gate refuses first.
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, sphi, HttpMethod.Post, url, GateTestKit.ResetBody));

        // With an automatic delivery exception the officer passes the gate, but Decision 5 still refuses the reset.
        await AddVerificationOutboxAsync(sphiUser.Id, EmailOutboxStatuses.Failed, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(-1));
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, sphi, HttpMethod.Get, "/api/v1/accounts")).StatusCode);
        var refused = await GateTestKit.SendAsync(client, sphi, HttpMethod.Post, url, GateTestKit.ResetBody);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var refusedBody = await refused.Content.ReadAsStringAsync();
        Assert.Contains("\"code\":\"FORBIDDEN\"", refusedBody); // not the gate's code: the Decision 5 service check refused it
        Assert.DoesNotContain(GateTestKit.Code, refusedBody);
        Assert.Empty(await EventsAsync(phi.Id, "ACCOUNT_RESET"));
        var denial = Assert.Single(await EventsAsync(phi.Id, "ASSISTED_RESET_REFUSED")); // generic 403, audited server-side
        Assert.Equal(sphiUser.Id, denial.ActorUserId);
        Assert.Contains("officer e-mail not verified; identity verified: PHONE; request ref: IF4-REQ-1", denial.Detail);
        Assert.NotNull((await Session.LoginAsync(client, phi.PublicUid, phi.Password)).Session); // old password still works

        // The officer verifies their own address; the same reset now succeeds and is audited.
        await VerifyOwnEmailAsync(client, sphi, sphiMail);
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, sphi, HttpMethod.Post, url, GateTestKit.ResetBody)).StatusCode);
        var audit = Assert.Single(await EventsAsync(phi.Id, "ACCOUNT_RESET"));
        Assert.Equal(sphiUser.Id, audit.ActorUserId);
        Assert.Contains("identity verified: PHONE; request ref: IF4-REQ-1", audit.Detail);
    }

    [Fact]
    public async Task Decision5_applies_to_super_admin_resetting_an_sphi()
    {
        var client = factory.NewClient();
        var target = await factory.CreateUserAsync(RoleKeys.Sphi, GateTestKit.Gmail(), emailConfirmed: true);
        var unverifiedSa = await factory.CreateUserAsync(RoleKeys.SuperAdmin, GateTestKit.Gmail(), emailConfirmed: false);
        await AddVerificationOutboxAsync(unverifiedSa.Id, EmailOutboxStatuses.Failed, DateTime.UtcNow.AddMinutes(-30), DateTime.UtcNow.AddMinutes(-30));
        var bad = await GateTestKit.LoginAsync(client, unverifiedSa);
        Assert.Equal(HttpStatusCode.Forbidden, (await GateTestKit.SendAsync(client, bad, HttpMethod.Post, $"/api/v1/accounts/{target.PublicUid}/reset", GateTestKit.ResetBody)).StatusCode);

        var good = await GateTestKit.LoginAsync(client, await factory.CreateUserAsync(RoleKeys.SuperAdmin, GateTestKit.Gmail(), emailConfirmed: true));
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, good, HttpMethod.Post, $"/api/v1/accounts/{target.PublicUid}/reset", GateTestKit.ResetBody)).StatusCode);
    }

    [Fact]
    public async Task Decision5_role_and_unit_limits_are_unchanged_for_verified_officers()
    {
        var client = factory.NewClient();
        var sphi = await GateTestKit.LoginAsync(client, await factory.CreateUserAsync(RoleKeys.Sphi, GateTestKit.Gmail(), emailConfirmed: true));
        var otherUnit = await factory.CreateUnitAsync();
        var foreignPhi = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: true, unitCode: otherUnit);
        var otherSphi = await factory.CreateUserAsync(RoleKeys.Sphi, GateTestKit.Gmail(), emailConfirmed: true);
        Assert.Equal(HttpStatusCode.NotFound, (await GateTestKit.SendAsync(client, sphi, HttpMethod.Post, $"/api/v1/accounts/{foreignPhi.PublicUid}/reset", GateTestKit.ResetBody)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GateTestKit.SendAsync(client, sphi, HttpMethod.Post, $"/api/v1/accounts/{otherSphi.PublicUid}/reset", GateTestKit.ResetBody)).StatusCode);
    }

    [Fact]
    public async Task Maintainer_super_admin_recovery_is_unaffected_by_the_gate()
    {
        var sa = await factory.CreateUserAsync(RoleKeys.SuperAdmin, GateTestKit.Gmail(), emailConfirmed: false);
        using var scope = factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        Assert.True(scope.ServiceProvider.GetRequiredService<IEmailVerificationGate>().Active);
        var result = await accounts.RecoverSuperAdminOfflineAsync(sa.PublicUid, "ABI-IF4-TEST-1", "test operator", "isolated test");
        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task Pending_address_cannot_sign_in_or_receive_a_reset_link()
    {
        var client = factory.NewClient();
        var current = GateTestKit.Gmail();
        var pending = GateTestKit.Gmail();
        var user = await factory.CreateUserAsync(RoleKeys.Sphi, current, emailConfirmed: true);
        var s = await GateTestKit.LoginAsync(client, user);
        Assert.Equal(HttpStatusCode.Accepted, (await GateTestKit.SendAsync(client, s, HttpMethod.Post, "/api/v1/auth/email/change",
            new { currentPassword = user.Password, email = pending })).StatusCode);
        await factory.Mail.WaitForAsync(pending, "Confirm");

        Assert.Equal(HttpStatusCode.Unauthorized, (await Session.LoginAsync(client, pending, user.Password)).Response.StatusCode);
        var (byCurrent, fresh) = await Session.LoginAsync(client, current, user.Password); // D48: ends the earlier session
        Assert.Equal(HttpStatusCode.OK, byCurrent.StatusCode);
        s = fresh!;
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/v1/auth/password-reset/request", new { identifier = pending })).StatusCode);
        await Task.Delay(500);
        Assert.DoesNotContain(factory.Mail.Sent, m => m.To == pending && m.Subject.Contains("password reset"));
        // The account stays verified on its current address: the pending one never lifts or causes the gate.
        Assert.False(await GateTestKit.RequiredFlagAsync(client, s));
    }

    [Fact]
    public async Task Automatic_exception_after_a_failed_or_unsent_verification_mail_is_time_limited_and_audited_once()
    {
        var client = factory.NewClient();
        var now = DateTime.UtcNow;

        var failed = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        await AddVerificationOutboxAsync(failed.Id, EmailOutboxStatuses.Failed, now.AddHours(-2), now.AddHours(-2));
        var f = await GateTestKit.LoginAsync(client, failed);
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, f, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, f, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        var e = Assert.Single(await EventsAsync(failed.Id, EmailVerificationGate.AutoExceptionEvent));
        Assert.StartsWith(EmailVerificationGate.ReasonDeliveryFailed, e.Detail);
        Assert.Equal(AuditActorKinds.System, e.ActorKind);

        var unsent = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        await AddVerificationOutboxAsync(unsent.Id, EmailOutboxStatuses.Queued, now.AddMinutes(-20), null);
        var u = await GateTestKit.LoginAsync(client, unsent);
        Assert.Equal(HttpStatusCode.OK, (await GateTestKit.SendAsync(client, u, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        Assert.StartsWith(EmailVerificationGate.ReasonNotSent, Assert.Single(await EventsAsync(unsent.Id, EmailVerificationGate.AutoExceptionEvent)).Detail);

        var recent = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        await AddVerificationOutboxAsync(recent.Id, EmailOutboxStatuses.Queued, now.AddMinutes(-5), null); // still may arrive
        await AddVerificationOutboxAsync(recent.Id, EmailOutboxStatuses.Sent, now.AddHours(-3), now.AddHours(-3)); // delivered: no exception
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, await GateTestKit.LoginAsync(client, recent), HttpMethod.Get, "/api/v1/missions"));

        foreach (var policy in new[] { EmailOutboxStatuses.NotAllowed, EmailOutboxStatuses.Disabled })
        {
            var refused = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
            await AddVerificationOutboxAsync(refused.Id, policy, now.AddHours(-1), now.AddHours(-1)); // policy, not delivery
            await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, await GateTestKit.LoginAsync(client, refused), HttpMethod.Get, "/api/v1/missions"));
        }

        var expired = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        await AddVerificationOutboxAsync(expired.Id, EmailOutboxStatuses.Failed, now.AddHours(-25), now.AddHours(-25));
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, await GateTestKit.LoginAsync(client, expired), HttpMethod.Get, "/api/v1/missions"));
    }

    [Fact]
    public async Task Automatic_exception_is_limited_to_three_windows_in_thirty_days()
    {
        var client = factory.NewClient();
        var now = DateTime.UtcNow;
        var user = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        foreach (var days in new[] { 29, 20, 10 })
            await AddVerificationOutboxAsync(user.Id, EmailOutboxStatuses.Failed, now.AddDays(-days), now.AddDays(-days));
        await AddVerificationOutboxAsync(user.Id, EmailOutboxStatuses.Failed, now.AddHours(-1), now.AddHours(-1)); // fourth
        await GateTestKit.AssertGatedAsync(await GateTestKit.SendAsync(client, await GateTestKit.LoginAsync(client, user), HttpMethod.Get, "/api/v1/missions"));
        Assert.Empty(await EventsAsync(user.Id, EmailVerificationGate.AutoExceptionEvent));
    }

    [Fact]
    public async Task Parallel_requests_write_the_automatic_exception_audit_row_once()
    {
        var client = factory.NewClient();
        var user = await factory.CreateUserAsync(RoleKeys.Phi, GateTestKit.Gmail(), emailConfirmed: false);
        await AddVerificationOutboxAsync(user.Id, EmailOutboxStatuses.Dropped, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(-1));
        var s = await GateTestKit.LoginAsync(client, user);
        var calls = Enumerable.Range(0, 8).Select(_ => GateTestKit.SendAsync(client, s, HttpMethod.Get, "/api/v1/missions"));
        Assert.All(await Task.WhenAll(calls), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Single(await EventsAsync(user.Id, EmailVerificationGate.AutoExceptionEvent));
    }

    private sealed record CreatedBody(string PublicUid, string RoleKey, string TemporaryPassword);
}
