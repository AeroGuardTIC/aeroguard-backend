using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Accounts;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests;

/// <summary>
/// D22 / D16 / D24 / D59, acceptance A10: a PHI transferred to another unit loses old-group content access at once; its old
/// missions, AI jobs and detections stay with the old group (creator unchanged) and the old SPHI keeps supervising them.
/// </summary>
public class PhiTransferTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    private Task<HttpResponseMessage> TransferAsync(Session s, string uid, string? unitCode, string? reason = "Office reassignment") =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/accounts/{uid}/transfer", new { unitCode, reason });

    [Fact]
    public async Task Transferred_phi_loses_old_group_access_while_old_work_stays_with_the_old_group()
    {
        var oldUnit = await Factory.CreateUnitAsync();
        var newUnit = await Factory.CreateUnitAsync();
        var emptyUnit = await Factory.CreateUnitAsync();
        var oldSphiUser = await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: oldUnit);
        var newSphiUser = await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: newUnit);
        var (owner, ownerUser, mission, flight) = await ArrangeFlightAsync(oldUnit);
        await UploadPngAsync(owner, flight.Code, 121, 80, 60);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        var detections = await DetectionsAsync(owner, job.Id);
        Assert.NotEmpty(detections);

        // A colleague's mission shared with the PHI (old unit).
        var (colleagueSession, colleague, shared, _) = await ArrangeFlightAsync(oldUnit);
        Assert.True((await SendAsync(colleagueSession, HttpMethod.Post, $"/api/v1/missions/{shared.Code}/shares",
            new { uid = ownerUser.PublicUid, grant = "VIEWER" })).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Get, $"/api/v1/missions/{shared.Code}")).StatusCode);

        var oldSphi = await LoginAsync(oldSphiUser);
        var newSphi = await LoginAsync(newSphiUser);
        var sa = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));

        // Only a supervising SPHI of the PHI's current unit; Super Admin cannot override (D24); inputs are checked.
        Assert.Equal(HttpStatusCode.Forbidden, (await TransferAsync(sa, ownerUser.PublicUid, newUnit)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await TransferAsync(colleagueSession, ownerUser.PublicUid, newUnit)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await TransferAsync(newSphi, ownerUser.PublicUid, newUnit)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await TransferAsync(oldSphi, ownerUser.PublicUid, newUnit, reason: "")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await TransferAsync(oldSphi, ownerUser.PublicUid, oldUnit)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await TransferAsync(oldSphi, ownerUser.PublicUid, emptyUnit)).StatusCode); // no SPHI there

        // D22: the old unit's only SPHI cannot be disabled while it still has active PHIs.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(sa, HttpMethod.Post, $"/api/v1/accounts/{oldSphiUser.PublicUid}/status",
            new { status = "DISABLED", reason = "Role or office change" })).StatusCode);

        var moved = await TransferAsync(oldSphi, ownerUser.PublicUid, newUnit);
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(newUnit, (await moved.Content.ReadFromJsonAsync<AccountRowDto>())!.Unit);

        // Sessions ended; after signing in again the PHI sees nothing of the old group (own or shared).
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(owner, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        var again = await LoginAsync(ownerUser);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(again, HttpMethod.Get, $"/api/v1/missions/{mission.Code}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(again, HttpMethod.Get, $"/api/v1/missions/{shared.Code}")).StatusCode);
        var list = await (await SendAsync(again, HttpMethod.Get, "/api/v1/missions")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(mission.Code, list);
        Assert.DoesNotContain(shared.Code, list);

        // D16/D59: old work stays with the old group, creator unchanged, still supervised by the old SPHI.
        var kept = await (await SendAsync(oldSphi, HttpMethod.Get, $"/api/v1/missions/{mission.Code}")).Content.ReadFromJsonAsync<MissionDto>();
        Assert.Equal((oldUnit, ownerUser.PublicUid), (kept!.OrganizationUnitCode, kept.CreatedByPublicUid));
        Assert.Equal(detections.Count, (await DetectionsAsync(oldSphi, job.Id)).Count);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(newSphi, HttpMethod.Get, $"/api/v1/missions/{mission.Code}")).StatusCode);

        // Directory scope follows the PHI; the old-unit grant is revoked, the move is audited.
        Assert.Contains(ownerUser.PublicUid, await (await SendAsync(newSphi, HttpMethod.Get, "/api/v1/accounts")).Content.ReadAsStringAsync());
        Assert.DoesNotContain(ownerUser.PublicUid, await (await SendAsync(oldSphi, HttpMethod.Get, "/api/v1/accounts")).Content.ReadAsStringAsync());
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            Assert.False(await db.MissionShares.AnyAsync(s => s.UserId == ownerUser.Id && s.RevokedAtUtc == null));
            var e = await db.AccountSecurityEvents.SingleAsync(x => x.UserId == ownerUser.Id && x.EventType == "PHI_TRANSFERRED");
            Assert.Equal(oldSphiUser.Id, e.ActorUserId);
            Assert.StartsWith($"{oldUnit} -> {newUnit}; grants revoked: 1; reason: Office reassignment", e.Detail);
            var change = await db.AuditFieldChanges.SingleAsync(c => c.AccountSecurityEventId == e.Id);
            Assert.Equal(("OrganizationUnit", oldUnit, newUnit, "SAFE"), (change.FieldName, change.OldValue, change.NewValue, change.ValuePolicy));
        }

        // Once its PHIs are gone the old unit's last SPHI can be disabled (D22).
        Assert.Equal(HttpStatusCode.OK, (await TransferAsync(oldSphi, colleague.PublicUid, newUnit)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(sa, HttpMethod.Post, $"/api/v1/accounts/{oldSphiUser.PublicUid}/status",
            new { status = "DISABLED", reason = "Role or office change" })).StatusCode);
    }
}
