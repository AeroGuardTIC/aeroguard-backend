using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Accounts;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests;

/// <summary>
/// M16 / M-FP (R10, ref AG-TL-R10-MIG16-20261210-01): F4 pending address + verified-address change, F-plan #8 officer
/// correction, F10 attribution and field changes, F3 metadata-only e-mail ledger.
/// </summary>
public class AccountAuditOutboxTests(RecoveryApiFactory factory) : IClassFixture<RecoveryApiFactory>
{
    private static string Gmail() => $"ag.m16.{Guid.NewGuid():N}"[..22] + "@gmail.com";

    private static (string Uid, string Token) ParseLink(string body, string page)
    {
        var match = Regex.Match(body, $@"https://aeroguard\.test/{page}#uid=([^&\s]+)&token=(\S+)");
        Assert.True(match.Success, $"{page} link with the token in the URL fragment");
        return (Uri.UnescapeDataString(match.Groups[1].Value), Uri.UnescapeDataString(match.Groups[2].Value));
    }

    private async Task<List<AccountSecurityEvent>> EventsAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        return await db.AccountSecurityEvents.AsNoTracking().Include(e => e.FieldChanges)
            .Where(e => e.UserId == userId).OrderBy(e => e.Id).ToListAsync();
    }

    private async Task<List<EmailOutboxEntry>> LedgerAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        return await db.EmailOutboxEntries.AsNoTracking().Where(e => e.UserId == userId).OrderBy(e => e.Id).ToListAsync();
    }

    /// <summary>No audit or ledger row may carry a full address or a token, whatever the policy.</summary>
    private static void AssertNoSecrets(IEnumerable<AccountSecurityEvent> events, params string[] forbidden)
    {
        foreach (var e in events)
        {
            var texts = new[] { e.Detail, e.ProcessName, e.MaintainerRef, e.ApprovalRef }
                .Concat(e.FieldChanges.SelectMany(c => new[] { c.OldValue, c.NewValue }));
            foreach (var text in texts.Where(t => t is not null))
                foreach (var f in forbidden)
                    Assert.DoesNotContain(f, text!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Verified_address_change_stays_pending_until_its_own_link_and_then_ends_every_session()
    {
        var oldAddress = Gmail();
        var newAddress = Gmail();
        var sphi = await factory.CreateUserAsync(RoleKeys.Sphi, oldAddress, emailConfirmed: true);
        var other = await factory.CreateUserAsync(RoleKeys.Sphi, Gmail(), emailConfirmed: true);
        var taken = Gmail();
        await factory.CreateUserAsync(RoleKeys.Phi, taken, emailConfirmed: false);

        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, oldAddress, sphi.Password);
        Assert.NotNull(session);
        Task<HttpResponseMessage> Change(Session s, string password, string address) =>
            client.SendAsync(s.Request(HttpMethod.Post, "/api/v1/auth/email/change", new { currentPassword = password, email = address }));

        Assert.Equal(HttpStatusCode.BadRequest, (await Change(session!, "Wrong-Password-123x", newAddress)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Change(session!, sphi.Password, "someone@example.com")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Change(session!, sphi.Password, oldAddress)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Change(session!, sphi.Password, taken)).StatusCode);

        var requested = await Change(session!, sphi.Password, newAddress);
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var profile = await requested.Content.ReadAsStringAsync();
        Assert.Contains($"\"email\":\"{oldAddress}\"", profile);
        Assert.Contains("\"emailVerified\":true", profile);
        Assert.Contains($"\"pendingEmail\":\"{newAddress}\"", profile);

        var confirmMail = await factory.Mail.WaitForAsync(newAddress, "Confirm your new");
        var notice = await factory.Mail.WaitForAsync(oldAddress, "change requested");
        Assert.DoesNotContain(newAddress, notice.TextBody); // the old mailbox sees only the masked new address
        var (uid, token) = ParseLink(confirmMail.TextBody, "confirm-email-change");
        Assert.Equal(sphi.PublicUid, uid);

        // The pending address is never a sign-in, reset or recovery identity, and nobody else can claim it meanwhile.
        Assert.Null((await Session.LoginAsync(factory.NewClient(), newAddress, sphi.Password)).Session);
        await factory.NewClient().PostAsJsonAsync("/api/v1/auth/password-reset/request", new { identifier = newAddress });
        var (_, otherSession) = await Session.LoginAsync(factory.NewClient(), other.PublicUid, other.Password);
        Assert.Equal(HttpStatusCode.Conflict, (await Change(otherSession!, other.Password, newAddress)).StatusCode);
        Assert.NotNull((await Session.LoginAsync(factory.NewClient(), oldAddress, sphi.Password)).Session);
        (_, session) = await Session.LoginAsync(client, sphi.PublicUid, sphi.Password); // D48: the line above replaced it

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm",
            new { publicUid = uid, token = token + "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm",
            new { publicUid = other.PublicUid, token })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm",
            new { publicUid = uid, token })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(session!.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/email/change/confirm",
            new { publicUid = uid, token })).StatusCode); // single use

        Assert.Null((await Session.LoginAsync(factory.NewClient(), oldAddress, sphi.Password)).Session);
        var (_, fresh) = await Session.LoginAsync(client, newAddress, sphi.Password);
        Assert.NotNull(fresh);
        var me = await (await client.SendAsync(fresh!.Request(HttpMethod.Get, "/api/v1/auth/me"))).Content.ReadAsStringAsync();
        Assert.Contains($"\"email\":\"{newAddress}\"", me);
        Assert.Contains("\"emailVerified\":true", me);
        Assert.Contains("\"pendingEmail\":null", me);

        // F10: attribution and masked field changes; F3: metadata-only ledger rows for both mails, delivered.
        var events = await EventsAsync(sphi.Id);
        var queued = events.Single(e => e.EventType == "EMAIL_CHANGE_VERIFICATION_QUEUED");
        Assert.Equal(AuditActorKinds.User, queued.ActorKind);
        Assert.Equal((Guid?)sphi.Id, queued.InitiatedByUserId);
        var pendingChange = Assert.Single(queued.FieldChanges);
        Assert.Equal(("PendingEmail", AuditValuePolicies.Masked, AuditValues.MaskEmail(newAddress)),
            (pendingChange.FieldName, pendingChange.ValuePolicy, pendingChange.NewValue));
        var confirmed = events.Single(e => e.EventType == "EMAIL_CHANGE_CONFIRMED");
        Assert.Equal(AuditActorKinds.Anonymous, confirmed.ActorKind);
        var emailChange = confirmed.FieldChanges.Single(c => c.FieldName == "Email");
        Assert.Equal((AuditValues.MaskEmail(oldAddress), AuditValues.MaskEmail(newAddress)), (emailChange.OldValue, emailChange.NewValue));
        Assert.Contains(events, e => e.EventType == "EMAIL_CHANGE_FAILED" && e.ActorKind == AuditActorKinds.User); // wrong password
        AssertNoSecrets(events, oldAddress, newAddress, token, Uri.EscapeDataString(token));

        for (var i = 0; i < 100 && (await LedgerAsync(sphi.Id)).Any(e => e.Status == EmailOutboxStatuses.Queued); i++)
            await Task.Delay(50);
        var ledger = await LedgerAsync(sphi.Id);
        // D-1: the old-address notice is queued (and dispatched) before the confirmation mail.
        Assert.Equal(new[] { EmailOutboxKinds.EmailChangeNotice, EmailOutboxKinds.EmailChangeVerification }, ledger.Select(e => e.Kind));
        Assert.Equal(1, factory.Mail.CountTo(newAddress)); // the pending address never got a reset mail
        Assert.All(ledger, e => Assert.Equal((EmailOutboxStatuses.Sent, "SENT", 1), (e.Status, e.OutcomeCode, e.Attempts)));
    }

    [Fact]
    public async Task Unverified_account_cannot_use_the_change_flow()
    {
        var user = await factory.CreateUserAsync(RoleKeys.Phi, Gmail(), emailConfirmed: false);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        var response = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email/change",
            new { currentPassword = user.Password, email = Gmail() }));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.NewClient().PostAsJsonAsync("/api/v1/auth/email/change",
            new { currentPassword = "x", email = Gmail() })).StatusCode);
    }

    [Fact]
    public async Task Officer_corrects_an_unverified_address_with_a_recorded_identity_check_and_never_verifies_it()
    {
        var typo = Gmail();
        var corrected = Gmail();
        var sphi = await factory.CreateUserAsync(RoleKeys.Sphi);
        var phi = await factory.CreateUserAsync(RoleKeys.Phi, typo, emailConfirmed: false);
        var verifiedPhi = await factory.CreateUserAsync(RoleKeys.Phi, Gmail(), emailConfirmed: true);
        var client = factory.NewClient();
        var (_, officer) = await Session.LoginAsync(client, sphi.PublicUid, sphi.Password);
        Task<HttpResponseMessage> Correct(string uid, object body) =>
            client.SendAsync(officer!.Request(HttpMethod.Post, $"/api/v1/accounts/{uid}/email", body));

        Assert.Equal(HttpStatusCode.BadRequest, (await Correct(phi.PublicUid, new { email = corrected })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Correct(phi.PublicUid,
            new { email = "x@example.com", verificationMethod = "PHONE", reference = "REQ-M16-1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Correct(verifiedPhi.PublicUid,
            new { email = corrected, verificationMethod = "PHONE", reference = "REQ-M16-1" })).StatusCode);

        var ok = await Correct(phi.PublicUid, new { email = corrected, verificationMethod = "IN_PERSON", reference = "REQ-M16-2" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains(corrected, await ok.Content.ReadAsStringAsync());

        var (_, phiSession) = await Session.LoginAsync(client, phi.PublicUid, phi.Password);
        var me = await (await client.SendAsync(phiSession!.Request(HttpMethod.Get, "/api/v1/auth/me"))).Content.ReadAsStringAsync();
        Assert.Contains($"\"email\":\"{corrected}\"", me);
        Assert.Contains("\"emailVerified\":false", me);

        // An SPHI cannot reach an account outside its own PHIs.
        var admin = await factory.CreateUserAsync(RoleKeys.SuperAdmin);
        Assert.NotEqual(HttpStatusCode.OK, (await Correct(admin.PublicUid,
            new { email = Gmail(), verificationMethod = "PHONE", reference = "REQ-M16-3" })).StatusCode);

        var row = (await EventsAsync(phi.Id)).Single(e => e.EventType == "EMAIL_CORRECTED_BY_OFFICER");
        Assert.Equal((AuditActorKinds.User, (Guid?)sphi.Id, (Guid?)sphi.Id), (row.ActorKind, row.ActorUserId, row.InitiatedByUserId));
        Assert.Contains("identity verified: IN_PERSON; request ref: REQ-M16-2", row.Detail);
        var change = Assert.Single(row.FieldChanges);
        Assert.Equal(("Email", AuditValues.MaskEmail(typo), AuditValues.MaskEmail(corrected)), (change.FieldName, change.OldValue, change.NewValue));
        AssertNoSecrets([row], typo, corrected);

        // Super Admin audit view carries attribution and field changes.
        var (_, sa) = await Session.LoginAsync(client, admin.PublicUid, admin.Password);
        var audit = (await (await client.SendAsync(sa!.Request(HttpMethod.Get, "/api/v1/account-audit")))
            .Content.ReadFromJsonAsync<List<AccountAuditDto>>())!;
        var dto = audit.First(a => a.EventType == "EMAIL_CORRECTED_BY_OFFICER" && a.TargetUid == phi.PublicUid);
        Assert.Equal((AuditActorKinds.User, sphi.PublicUid), (dto.ActorKind, dto.InitiatedByUid));
        Assert.Equal(AuditValues.MaskEmail(corrected), Assert.Single(dto.Changes!).NewValue);
    }

    [Fact]
    public async Task Attribution_marks_anonymous_self_service_officer_and_maintainer_actions()
    {
        var phi = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();
        Assert.Null((await Session.LoginAsync(client, phi.PublicUid, "Wrong-Password-123x")).Session);
        var (_, session) = await Session.LoginAsync(client, phi.PublicUid, phi.Password);
        var changed = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/password",
            new { currentPassword = phi.Password, newPassword = "Fresh-Lantern-Pass-77x" }));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

        var admin = await factory.CreateUserAsync(RoleKeys.SuperAdmin);
        using (var scope = factory.Services.CreateScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
            var recovered = await accounts.RecoverSuperAdminOfflineAsync(admin.PublicUid, "TEST-M16-APPROVAL", "Test Operator", "m16 attribution test");
            Assert.True(recovered.Succeeded);
        }

        var phiEvents = await EventsAsync(phi.Id);
        Assert.Equal(AuditActorKinds.Anonymous, phiEvents.First(e => e.EventType == "LOGIN_FAILED").ActorKind);
        var selfChange = phiEvents.Single(e => e.EventType == "PASSWORD_CHANGED");
        Assert.Equal((AuditActorKinds.User, (Guid?)phi.Id), (selfChange.ActorKind, selfChange.InitiatedByUserId));
        AssertNoSecrets(phiEvents, phi.Password, "Fresh-Lantern-Pass-77x");

        var f9 = (await EventsAsync(admin.Id)).Single(e => e.EventType == "SUPERADMIN_OFFLINE_RECOVERY");
        Assert.Equal((AuditActorKinds.Maintainer, "Test Operator", "TEST-M16-APPROVAL", "console --recover-superadmin"),
            (f9.ActorKind, f9.MaintainerRef, f9.ApprovalRef, f9.ProcessName));
        Assert.Null(f9.ActorUserId);
        Assert.Contains(f9.FieldChanges, c => c is { FieldName: "MustChangePassword", OldValue: "false", NewValue: "true" });
    }

    [Fact]
    public async Task Field_changes_are_append_only_and_the_ledger_is_never_deleted()
    {
        var user = await factory.CreateUserAsync(RoleKeys.Phi, Gmail(), emailConfirmed: false);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/email/verification"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(session.Request(HttpMethod.Post, "/api/v1/auth/email",
            new { currentPassword = user.Password, email = Gmail() }))).StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var changeId = await db.AuditFieldChanges.Where(c => db.AccountSecurityEvents.Any(e => e.Id == c.AccountSecurityEventId && e.UserId == user.Id))
            .Select(c => c.Id).FirstAsync();
        var entryId = await db.EmailOutboxEntries.Where(e => e.UserId == user.Id).Select(e => e.Id).FirstAsync();

        var update = await Assert.ThrowsAsync<SqlException>(() =>
            db.AuditFieldChanges.Where(c => c.Id == changeId).ExecuteUpdateAsync(s => s.SetProperty(c => c.NewValue, "tampered")));
        Assert.Equal(51063, update.Number);
        var delete = await Assert.ThrowsAsync<SqlException>(() => db.EmailOutboxEntries.Where(e => e.Id == entryId).ExecuteDeleteAsync());
        Assert.Equal(51064, delete.Number);
    }
}
