using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Accounts;
using AeroGuard.Models.Constants;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>S05/S06 B1A account administration: directory, status, reset (D21/D22), SA account audit, own password change.</summary>
public class AccountAdminTests(AeroGuardApiFactory factory) : MediaTestBase(factory), IClassFixture<AeroGuardApiFactory>
{
    private async Task<List<AccountRowDto>> DirectoryAsync(Session s) =>
        (await (await SendAsync(s, HttpMethod.Get, "/api/v1/accounts")).Content.ReadFromJsonAsync<List<AccountRowDto>>())!;

    private Task<HttpResponseMessage> StatusAsync(Session s, string uid, string status, string reason = "Security concern reported") =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/accounts/{uid}/status", new { status, reason });

    [Fact]
    public async Task Directory_is_SA_wide_SPHI_unit_PHIs_only_and_closed_to_PHIs()
    {
        await Factory.EnsureSeededAsync();
        var otherUnit = await Factory.CreateUnitAsync();
        var sa = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));
        var sphiUser = await Factory.CreateUserAsync(RoleKeys.Sphi);
        var sphi = await LoginAsync(sphiUser);
        var phi = await Factory.CreateUserAsync(RoleKeys.Phi);
        var foreignPhi = await Factory.CreateUserAsync(RoleKeys.Phi, unitCode: otherUnit);

        var all = await DirectoryAsync(sa);
        Assert.Contains(all, r => r.Uid == foreignPhi.PublicUid);
        Assert.Contains(all, r => r.Uid == sphiUser.PublicUid && r.RoleKey == RoleKeys.Sphi);

        var mine = await DirectoryAsync(sphi);
        Assert.Contains(mine, r => r.Uid == phi.PublicUid);
        Assert.DoesNotContain(mine, r => r.Uid == foreignPhi.PublicUid);
        Assert.All(mine, r => Assert.Equal(RoleKeys.Phi, r.RoleKey));

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(await LoginAsync(phi), HttpMethod.Get, "/api/v1/accounts")).StatusCode);
    }

    [Fact]
    public async Task Disabling_ends_sessions_at_once_SPHI_disable_is_held_and_scope_is_enforced()
    {
        await Factory.EnsureSeededAsync();
        var sa = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));
        var phiUser = await Factory.CreateUserAsync(RoleKeys.Phi);
        var phi = await LoginAsync(phiUser);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(phi, HttpMethod.Get, "/api/v1/missions")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await StatusAsync(sa, phiUser.PublicUid, "DISABLED", reason: "")).StatusCode);
        var disabled = await StatusAsync(sa, phiUser.PublicUid, "DISABLED");
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal("DISABLED", (await disabled.Content.ReadFromJsonAsync<AccountRowDto>())!.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(phi, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        var (denied, _) = await Session.LoginAsync(Client, phiUser.PublicUid, phiUser.Password);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(sa, phiUser.PublicUid, "ACTIVE", "Access restored after review")).StatusCode);
        Assert.NotNull((await Session.LoginAsync(Client, phiUser.PublicUid, phiUser.Password)).Session);

        // D22: the last active SPHI of a unit with active PHIs cannot be disabled; SA never manages another SA (S06 §06.2).
        var sphiUser = await Factory.CreateUserAsync(RoleKeys.Sphi);
        var heldUnit = await Factory.CreateUnitAsync();
        var lastSphi = await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: heldUnit);
        await Factory.CreateUserAsync(RoleKeys.Phi, unitCode: heldUnit);
        var held = await StatusAsync(sa, lastSphi.PublicUid, "DISABLED");
        Assert.Equal(HttpStatusCode.Conflict, held.StatusCode);
        Assert.Equal("INVALID_STATE", await CodeAsync(held));
        var otherSa = await Factory.CreateUserAsync(RoleKeys.SuperAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await StatusAsync(sa, otherSa.PublicUid, "DISABLED")).StatusCode);

        // An SPHI manages only the PHIs of its own unit; another unit's PHI is invisible (404).
        var sphi = await LoginAsync(sphiUser);
        var foreign = await Factory.CreateUserAsync(RoleKeys.Phi, unitCode: await Factory.CreateUnitAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await StatusAsync(sphi, foreign.PublicUid, "DISABLED")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(sphi, phiUser.PublicUid, "DISABLED")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await StatusAsync(sphi, sphiUser.PublicUid, "ACTIVE")).StatusCode); // not a PHI
    }

    [Fact]
    public async Task Reset_issues_a_one_time_temporary_password_and_the_old_one_stops_working()
    {
        await Factory.EnsureSeededAsync();
        // Decision 5: officers executing assisted resets must have verified their own email.
        var sphiUser = await Factory.CreateUserAsync(RoleKeys.Sphi, $"reset.officer.{Guid.NewGuid():N}@gmail.com", emailConfirmed: true);
        var sphiUid = sphiUser.PublicUid;
        var sphi = await LoginAsync(sphiUser);
        var phiUser = await Factory.CreateUserAsync(RoleKeys.Phi);
        var phi = await LoginAsync(phiUser);

        // Decision 3 / F-plan #3: no identity check recorded -> refused, and nothing changes.
        var url = $"/api/v1/accounts/{phiUser.PublicUid}/reset";
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(sphi, HttpMethod.Post, url)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(sphi, HttpMethod.Post, url, new { verificationMethod = "EMAIL", reference = "REQ-1" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(sphi, HttpMethod.Post, url, new { verificationMethod = "PHONE", reference = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(sphi, HttpMethod.Post, url, new { verificationMethod = "PHONE", reference = "REQ<script>" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(phi, HttpMethod.Get, "/api/v1/missions")).StatusCode); // still signed in

        var reset = await SendAsync(sphi, HttpMethod.Post, url, new { verificationMethod = "phone", reference = "MOH-REQ/2026-12-09#7" });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Contains("no-store", reset.Headers.CacheControl!.ToString());
        var temporary = (await reset.Content.ReadFromJsonAsync<CreatedAccountBody>())!.TemporaryPassword;

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(phi, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        Assert.Null((await Session.LoginAsync(Client, phiUser.PublicUid, phiUser.Password)).Session);
        var (ok, session) = await Session.LoginAsync(Client, phiUser.PublicUid, temporary);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains("\"mustChangePassword\":true", await ok.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(session!, HttpMethod.Get, "/api/v1/missions")).StatusCode); // popup first

        var sa = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));
        var audit = (await (await SendAsync(sa, HttpMethod.Get, "/api/v1/account-audit")).Content.ReadFromJsonAsync<List<AccountAuditDto>>())!;
        var row = Assert.Single(audit, a => a.TargetUid == phiUser.PublicUid && a.EventType == "ACCOUNT_RESET");
        Assert.DoesNotContain(temporary, row.Detail ?? "");
        Assert.Contains("identity verified: PHONE; request ref: MOH-REQ/2026-12-09#7", row.Detail);
        Assert.Equal(sphiUid, row.ActorUid);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(sphi, HttpMethod.Get, "/api/v1/account-audit")).StatusCode);

        // Not unrestricted: an SPHI cannot reset another SPHI or a Super Admin, even with a recorded identity check.
        var body = new { verificationMethod = "IN_PERSON", reference = "REQ-2" };
        var otherSphi = await Factory.CreateUserAsync(RoleKeys.Sphi);
        var anyAdmin = await Factory.CreateUserAsync(RoleKeys.SuperAdmin);
        Assert.NotEqual(HttpStatusCode.OK, (await SendAsync(sphi, HttpMethod.Post, $"/api/v1/accounts/{otherSphi.PublicUid}/reset", body)).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await SendAsync(sphi, HttpMethod.Post, $"/api/v1/accounts/{anyAdmin.PublicUid}/reset", body)).StatusCode);
    }

    [Fact]
    public async Task A_normal_account_changes_its_own_password_on_the_profile_page()
    {
        await Factory.EnsureSeededAsync();
        var user = await Factory.CreateUserAsync(RoleKeys.Phi);
        var s = await LoginAsync(user);
        var wrong = await SendAsync(s, HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = "not-the-password-x", newPassword = "A fresh long passphrase 42!" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var weak = await SendAsync(s, HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = user.Password, newPassword = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        var changed = await SendAsync(s, HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = user.Password, newPassword = "A fresh long passphrase 42!" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Null((await Session.LoginAsync(Client, user.PublicUid, user.Password)).Session);
        Assert.NotNull((await Session.LoginAsync(Client, user.PublicUid, "A fresh long passphrase 42!")).Session);
    }

    [Fact]
    public async Task Org_units_are_SA_only_code_and_name_only_and_an_unknown_code_still_fails()
    {
        await Factory.EnsureSeededAsync();
        var unit = await Factory.CreateUnitAsync();
        var sa = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));

        var res = await SendAsync(sa, HttpMethod.Get, "/api/v1/org-units");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var units = (await res.Content.ReadFromJsonAsync<List<OrgUnitDto>>())!;
        Assert.Contains(units, u => u.Code == unit);
        Assert.Contains(units, u => u.Code == AeroGuardApiFactory.Unit);
        using (var doc = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
            Assert.All(doc.RootElement.EnumerateArray(), e => Assert.Equal(new[] { "code", "name" }, e.EnumerateObject().Select(p => p.Name).Order()));

        // D22: an SPHI reads the units too (target of a PHI transfer); a PHI never does.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi)), HttpMethod.Get, "/api/v1/org-units")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi)), HttpMethod.Get, "/api/v1/org-units")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync("/api/v1/org-units")).StatusCode);

        // Listing changes nothing on creation: an unknown code is still a 400.
        var bad = await SendAsync(sa, HttpMethod.Post, "/api/v1/accounts/sphi",
            new { fullName = "Unit Probe", email = $"probe.{Guid.NewGuid():N}@aeroguard.test", organizationUnitCode = "NO-SUCH-UNIT" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    private sealed record CreatedAccountBody(string PublicUid, string RoleKey, string TemporaryPassword);
}
