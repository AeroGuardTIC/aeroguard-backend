using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Accounts;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests;

/// <summary>Permanent UserID, provisioning, promotion and concurrency against real SQL Server.</summary>
public class AccountAndIdentityTests(AeroGuardApiFactory factory) : IClassFixture<AeroGuardApiFactory>
{
    private record Created(string PublicUid, string RoleKey, string TemporaryPassword);

    [Fact]
    public async Task Sa_provisions_sphi_who_provisions_phi_with_one_shared_public_uid_sequence()
    {
        await factory.EnsureSeededAsync();
        var sa = await factory.CreateUserAsync(RoleKeys.SuperAdmin);
        var client = factory.NewClient();
        var (_, saSession) = await Session.LoginAsync(client, sa.PublicUid, sa.Password);

        var email = $"sphi.{Guid.NewGuid():N}@aeroguard.test";
        var sphiResponse = await client.SendAsync(saSession!.Request(HttpMethod.Post, "/api/v1/accounts/sphi",
            new { fullName = "Synthetic SPHI", email, organizationUnitCode = AeroGuardApiFactory.Unit }));
        Assert.Equal(HttpStatusCode.Created, sphiResponse.StatusCode);
        Assert.Equal("no-store", sphiResponse.Headers.CacheControl?.ToString());
        var sphi = (await sphiResponse.Content.ReadFromJsonAsync<Created>())!;
        Assert.True(PublicUid.IsValid(sphi.PublicUid));
        Assert.Equal(RoleKeys.Sphi, sphi.RoleKey);

        // A temporary password opens a restricted session: everything except change-password is refused.
        var pending = await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier = sphi.PublicUid, password = sphi.TemporaryPassword });
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        var pendingBody = (await pending.Content.ReadFromJsonAsync<Session.LoginBody>())!;
        Assert.True(pendingBody.User.MustChangePassword);
        Session? pendingSession = new() { AccessToken = pendingBody.AccessToken, Cookies = Session.ReadCookies(pending) };

        // Refresh (anonymous route) keeps working and re-issues the restricted token, so a reload keeps the popup.
        var refreshed = await client.SendAsync(pendingSession!.Request(HttpMethod.Post, "/api/v1/auth/refresh", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var refreshedBody = (await refreshed.Content.ReadFromJsonAsync<Session.LoginBody>())!;
        Assert.True(refreshedBody.User.MustChangePassword);
        var afterRefresh = new Session { AccessToken = refreshedBody.AccessToken, Cookies = Session.ReadCookies(refreshed) };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(afterRefresh.Request(HttpMethod.Get, "/api/v1/missions"))).StatusCode);
        pendingSession = afterRefresh;
        foreach (var url in new[] { "/api/v1/missions", "/api/v1/dashboard", "/api/v1/auth/me", $"/api/v1/accounts/{sphi.PublicUid}" })
        {
            var blocked = await client.SendAsync(pendingSession!.Request(HttpMethod.Get, url));
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
            Assert.Contains("PASSWORD_CHANGE_REQUIRED", await blocked.Content.ReadAsStringAsync());
        }

        Assert.Equal(email, pendingBody.User.Email); // prefills the popup's Gmail field

        const string sphiPassword = "sphi-long-passphrase-for-tests-01";
        var sphiGmail = $"sphi.{Guid.NewGuid():N}@gmail.com";
        Task<HttpResponseMessage> Change(string current, string next, string? gmail) => client.SendAsync(
            pendingSession!.Request(HttpMethod.Post, "/api/v1/auth/change-password", new { currentPassword = current, newPassword = next, email = gmail }));
        Assert.Equal(HttpStatusCode.BadRequest, (await Change(sphi.TemporaryPassword, sphiPassword, null)).StatusCode);   // Gmail required
        Assert.Equal(HttpStatusCode.BadRequest, (await Change(sphi.TemporaryPassword, sphiPassword, email)).StatusCode);  // not a Gmail address
        Assert.Equal(HttpStatusCode.BadRequest, (await Change(sphi.TemporaryPassword, "aaaaaaaaaaaaaab", sphiGmail)).StatusCode); // D56: repetitive
        Assert.Equal(HttpStatusCode.BadRequest, (await Change("not-the-temporary-password", sphiPassword, sphiGmail)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Change(sphi.TemporaryPassword, sphi.TemporaryPassword, sphiGmail)).StatusCode); // must differ
        Assert.Equal(HttpStatusCode.OK, (await Change(sphi.TemporaryPassword, sphiPassword, sphiGmail)).StatusCode);

        // The restricted token died with the old security stamp, and the temporary password no longer signs in.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(pendingSession!.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Session.LoginAsync(client, sphi.PublicUid, sphi.TemporaryPassword)).Response.StatusCode);

        // The Gmail is saved but unverified, so it is not yet a sign-in identifier; the UserID is.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Session.LoginAsync(client, sphiGmail, sphiPassword)).Response.StatusCode);
        var (_, sphiSession) = await Session.LoginAsync(client, sphi.PublicUid, sphiPassword);
        Assert.NotNull(sphiSession);
        var me = await (await client.SendAsync(sphiSession!.Request(HttpMethod.Get, "/api/v1/auth/me"))).Content.ReadFromJsonAsync<Session.ProfileBody>();
        Assert.Equal(sphiGmail, me!.Email);
        Assert.False(me.MustChangePassword);

        var phiResponse = await client.SendAsync(sphiSession!.Request(HttpMethod.Post, "/api/v1/accounts/phi", new { fullName = "Synthetic PHI" }));
        Assert.Equal(HttpStatusCode.Created, phiResponse.StatusCode);
        var phi = (await phiResponse.Content.ReadFromJsonAsync<Created>())!;
        Assert.True(PublicUid.IsValid(phi.PublicUid));
        Assert.True(Number(phi.PublicUid) > Number(sphi.PublicUid)); // same shared sequence for every role

        // SPHI sees its supervised PHI; SA endpoints stay closed to SPHI.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(sphiSession.Request(HttpMethod.Get, $"/api/v1/accounts/{phi.PublicUid}"))).StatusCode);
        var denied = await client.SendAsync(sphiSession.Request(HttpMethod.Post, "/api/v1/accounts/sphi",
            new { fullName = "X", email = $"x.{Guid.NewGuid():N}@aeroguard.test", organizationUnitCode = AeroGuardApiFactory.Unit }));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // Sign out also works from a restricted session (logout is anonymous), and ends it.
        var (_, phiPending) = await Session.LoginAsync(client, phi.PublicUid, phi.TemporaryPassword);
        Assert.NotNull(phiPending);
        var taken = await client.SendAsync(phiPending!.Request(HttpMethod.Post, "/api/v1/auth/change-password",
            new { currentPassword = phi.TemporaryPassword, newPassword = "phi-long-passphrase-for-tests-01", email = sphiGmail.ToUpperInvariant() }));
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode); // another account's Gmail, any case; nothing changed
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(phiPending.Request(HttpMethod.Get, "/api/v1/missions"))).StatusCode);
        var logout = await client.SendAsync(phiPending!.Request(HttpMethod.Post, "/api/v1/auth/logout", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(phiPending.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);
    }

    [Fact]
    public async Task Phi_cannot_provision_accounts_and_cannot_see_other_accounts()
    {
        await factory.EnsureSeededAsync();
        var phi = await factory.CreateUserAsync(RoleKeys.Phi);
        var other = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, phi.PublicUid, phi.Password);

        var create = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/accounts/phi", new { fullName = "Nope" }));
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);

        var peek = await client.SendAsync(session.Request(HttpMethod.Get, $"/api/v1/accounts/{other.PublicUid}"));
        Assert.Equal(HttpStatusCode.NotFound, peek.StatusCode); // invisible = 404, no existence leak
    }

    [Fact]
    public async Task Promotion_keeps_guid_and_public_uid_records_history_and_revokes_sessions()
    {
        await factory.EnsureSeededAsync();
        var sa = await factory.CreateUserAsync(RoleKeys.SuperAdmin);
        var phi = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();
        var (_, phiSession) = await Session.LoginAsync(client, phi.PublicUid, phi.Password);
        var (_, saSession) = await Session.LoginAsync(client, sa.PublicUid, sa.Password);

        var promote = await client.SendAsync(saSession!.Request(HttpMethod.Post, $"/api/v1/accounts/{phi.PublicUid}/promote-to-sphi",
            new { reason = "Synthetic promotion test" }));
        Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        var summary = (await promote.Content.ReadFromJsonAsync<AccountSummary>())!;
        Assert.Equal(phi.PublicUid, summary.PublicUid);
        Assert.Equal(RoleKeys.Sphi, summary.RoleKey);

        // Old PHI session no longer works (no stale PHI permissions survive promotion).
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(phiSession!.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);

        var (_, after) = await Session.LoginAsync(client, phi.PublicUid, phi.Password);
        var profile = await (await client.SendAsync(after!.Request(HttpMethod.Get, "/api/v1/auth/me"))).Content.ReadFromJsonAsync<Session.ProfileBody>();
        Assert.Equal(phi.PublicUid, profile!.PublicUid);
        Assert.Equal(RoleKeys.Sphi, profile.RoleKey);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var stored = await db.Users.SingleAsync(u => u.PublicUid == phi.PublicUid);
        Assert.Equal(phi.Id, stored.Id);
        var history = await db.RoleChangeRecords.Where(r => r.UserId == phi.Id).ToListAsync();
        Assert.Single(history);
        Assert.Equal((RoleKeys.Phi, RoleKeys.Sphi, sa.Id), (history[0].FromRoleKey, history[0].ToRoleKey, history[0].ChangedByUserId));
    }

    [Fact]
    public async Task Concurrent_promotion_of_the_same_user_has_exactly_one_winner()
    {
        await factory.EnsureSeededAsync();
        var sa = await factory.CreateUserAsync(RoleKeys.SuperAdmin);
        var phi = await factory.CreateUserAsync(RoleKeys.Phi);

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            using var scope = factory.Services.CreateScope();
            var accounts = scope.ServiceProvider.GetRequiredService<IAccountService>();
            return await accounts.PromoteToSphiAsync(sa.Id, new PromoteCommand(phi.PublicUid, "Concurrent promotion test"));
        }));

        Assert.Single(results, r => r.Succeeded);
        Assert.Single(results, r => !r.Succeeded);

        using var verify = factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        Assert.Equal(1, await db.RoleChangeRecords.CountAsync(r => r.UserId == phi.Id));
    }

    [Fact]
    public async Task Concurrent_account_creation_allocates_unique_public_uids()
    {
        await factory.EnsureSeededAsync();
        var sphi = await factory.CreateUserAsync(RoleKeys.Sphi);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            using var scope = factory.Services.CreateScope();
            var accounts = scope.ServiceProvider.GetRequiredService<IAccountService>();
            return await accounts.CreatePhiAsync(sphi.Id, new CreatePhiCommand($"Parallel PHI {i}", null));
        }));

        Assert.All(results, r => Assert.True(r.Succeeded, r.Detail));
        var uids = results.Select(r => r.Value!.PublicUid).ToList();
        Assert.All(uids, u => Assert.True(PublicUid.IsValid(u)));
        Assert.Equal(20, uids.Distinct().Count());
    }

    [Fact]
    public async Task Database_rejects_public_uid_change_and_audit_deletion()
    {
        await factory.EnsureSeededAsync();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();

        var uidChange = await Assert.ThrowsAnyAsync<Exception>(() =>
            db.Database.ExecuteSqlAsync($"UPDATE dbo.AspNetUsers SET PublicUid = 'AG-000000' WHERE Id = {user.Id}"));
        Assert.Contains("immutable", uidChange.Message, StringComparison.OrdinalIgnoreCase);

        var auditDelete = await Assert.ThrowsAnyAsync<Exception>(() =>
            db.Database.ExecuteSqlAsync($"DELETE FROM dbo.AccountSecurityEvents WHERE UserId = {user.Id}"));
        Assert.Contains("append-only", auditDelete.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(user.PublicUid, await db.Users.Where(u => u.Id == user.Id).Select(u => u.PublicUid).SingleAsync());
    }

    private static long Number(string publicUid) => long.Parse(publicUid[3..]);
}
