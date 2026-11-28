using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Missions;
using AeroGuard.Business.Reports;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>
/// S06 mission sharing (Viewer reads, Editor edits evidence, neither manages), CR-AUDIT-01 activity, D66 analytics and
/// D49 notifications, all against real SQL Server with MOCK detections.
/// </summary>
public class SharingTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    private sealed record Arranged(Session Owner, MissionDto Mission, FlightDto Flight, Guid JobId, long DetectionId, Guid MediaId, TestUser Guest, Session GuestSession);

    /// <summary>Owner mission with an analysed image, and a second PHI of the same unit (not shared yet).</summary>
    private async Task<Arranged> ArrangeAsync(string? unit = null)
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync(unit);
        var media = await UploadPngAsync(owner, flight.Code, 121, 80, 60);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        var detections = await DetectionsAsync(owner, job.Id);
        var guest = await Factory.CreateUserAsync(RoleKeys.Phi, unitCode: unit ?? AeroGuardApiFactory.Unit);
        return new Arranged(owner, mission, flight, job.Id, detections[0].Id, media.Id, guest, await LoginAsync(guest));
    }

    private Task<HttpResponseMessage> ShareAsync(Session s, string mission, string uid, string grant) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{mission}/shares", new { uid, grant });

    private async Task<MissionDto?> MissionAsync(Session s, string code)
    {
        var r = await SendAsync(s, HttpMethod.Get, $"/api/v1/missions/{code}");
        return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<MissionDto>() : null;
    }

    [Fact]
    public async Task A_Viewer_reads_everything_and_changes_nothing()
    {
        var a = await ArrangeAsync();
        Assert.Null(await MissionAsync(a.GuestSession, a.Mission.Code)); // not shared yet: invisible
        Assert.Equal(HttpStatusCode.OK, (await ShareAsync(a.Owner, a.Mission.Code, a.Guest.PublicUid, "VIEWER")).StatusCode);

        var seen = await MissionAsync(a.GuestSession, a.Mission.Code);
        Assert.Equal(("VIEWER", false), (seen!.Access, seen.IsOwner));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(a.GuestSession, HttpMethod.Get, $"/api/v1/media/{a.MediaId}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(a.GuestSession, HttpMethod.Get, $"/api/v1/missions/{a.Mission.Code}/analytics")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(a.GuestSession, HttpMethod.Get, $"/api/v1/missions/{a.Mission.Code}/activity")).StatusCode);

        var g = a.GuestSession;
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(g, a.Flight.Code, SyntheticMedia.Png(122), "v.png")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RunAiAsync(g, a.Flight.Code, All)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(g, HttpMethod.Post, $"/api/v1/detections/{a.DetectionId}/reviews", new { verdict = "CORRECT", expectedVersion = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(g, HttpMethod.Post, $"/api/v1/missions/{a.Mission.Code}/flights", new { notes = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(g, HttpMethod.Post, $"/api/v1/missions/{a.Mission.Code}/reports", new { kind = "DRAFT" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ShareAsync(g, a.Mission.Code, a.Guest.PublicUid, "EDITOR")).StatusCode);
        var readiness = (await (await SendAsync(g, HttpMethod.Get, $"/api/v1/missions/{a.Mission.Code}/reports/readiness")).Content.ReadFromJsonAsync<ReportReadinessDto>())!;
        Assert.False(readiness.CanGenerateDraft); // the source may be ready, the actor is not allowed
    }

    [Fact]
    public async Task An_Editor_edits_evidence_but_never_manages_and_a_revoke_hides_everything()
    {
        var a = await ArrangeAsync();
        Assert.Equal(HttpStatusCode.OK, (await ShareAsync(a.Owner, a.Mission.Code, a.Guest.PublicUid, "VIEWER")).StatusCode);
        var upgraded = await ShareAsync(a.Owner, a.Mission.Code, a.Guest.PublicUid, "EDITOR");
        Assert.Equal(HttpStatusCode.OK, upgraded.StatusCode);
        var members = (await (await SendAsync(a.Owner, HttpMethod.Get, $"/api/v1/missions/{a.Mission.Code}/shares")).Content.ReadFromJsonAsync<List<ShareRowDto>>())!;
        Assert.Equal(["OWNER", "EDITOR"], members.Select(m => m.Grant));

        var g = a.GuestSession;
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(g, a.Flight.Code, SyntheticMedia.Png(123), "e.png")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(g, HttpMethod.Post, $"/api/v1/detections/{a.DetectionId}/reviews", new { verdict = "CORRECT", expectedVersion = 0 })).StatusCode);
        var m = (await MissionAsync(g, a.Mission.Code))!;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(g, HttpMethod.Patch, $"/api/v1/missions/{m.Code}",
            new { name = AeroGuardApiFactory.UniqueName("Edited by editor"), locationName = m.LocationName, missionDate = m.MissionDate, expectedVersion = m.Version })).StatusCode);
        // Never: state changes, reports, sharing (S06 §06.3/06.6, D15).
        m = (await MissionAsync(g, a.Mission.Code))!;
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(g, HttpMethod.Post, $"/api/v1/missions/{m.Code}/transitions",
            new { targetState = "Completed", expectedVersion = m.Version })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(g, HttpMethod.Post, $"/api/v1/missions/{m.Code}/reports", new { kind = "DRAFT" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(g, HttpMethod.Get, $"/api/v1/missions/{m.Code}/share-candidates")).StatusCode);

        var report = (await (await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/missions/{m.Code}/reports", new { kind = "DRAFT" })).Content.ReadFromJsonAsync<ReportDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(g, HttpMethod.Get, $"/api/v1/reports/{report.Id}/pdf")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(a.Owner, HttpMethod.Delete, $"/api/v1/missions/{m.Code}/shares/{a.Guest.PublicUid}")).StatusCode);
        Assert.Null(await MissionAsync(g, m.Code));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(g, HttpMethod.Get, $"/api/v1/media/{a.MediaId}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(g, HttpMethod.Get, $"/api/v1/reports/{report.Id}/pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(g, HttpMethod.Get, $"/api/v1/missions/{m.Code}/activity")).StatusCode);

        // The grant notification is hidden after the revoke; the revoke notice (no mission link) stays.
        var inbox = (await (await SendAsync(g, HttpMethod.Get, "/api/v1/notifications")).Content.ReadFromJsonAsync<List<NotificationDto>>())!;
        Assert.Equal(["Your access to mission " + m.Code + " was removed."], inbox.Where(n => n.Text.Contains(m.Code)).Select(n => n.Text));
    }

    [Fact]
    public async Task Only_active_PHIs_of_the_same_unit_can_be_shared_with()
    {
        var a = await ArrangeAsync();
        var foreign = await Factory.CreateUserAsync(RoleKeys.Phi, unitCode: await Factory.CreateUnitAsync());
        var sphi = await Factory.CreateUserAsync(RoleKeys.Sphi);
        Assert.Equal(HttpStatusCode.BadRequest, (await ShareAsync(a.Owner, a.Mission.Code, foreign.PublicUid, "VIEWER")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ShareAsync(a.Owner, a.Mission.Code, sphi.PublicUid, "VIEWER")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ShareAsync(a.Owner, a.Mission.Code, a.Guest.PublicUid, "OWNER")).StatusCode);
        var candidates = (await (await SendAsync(a.Owner, HttpMethod.Get, $"/api/v1/missions/{a.Mission.Code}/share-candidates")).Content.ReadFromJsonAsync<List<ShareCandidateDto>>())!;
        Assert.Contains(candidates, c => c.Uid == a.Guest.PublicUid);
        Assert.DoesNotContain(candidates, c => c.Uid == foreign.PublicUid);

        // A supervising SPHI may share too (S06 "A supervised").
        Assert.Equal(HttpStatusCode.OK, (await ShareAsync(await LoginAsync(sphi), a.Mission.Code, a.Guest.PublicUid, "VIEWER")).StatusCode);
        var dup = await ShareAsync(a.Owner, a.Mission.Code, a.Guest.PublicUid, "VIEWER");
        Assert.Equal("INVALID_STATE", await CodeAsync(dup));
    }

    /// <summary>Guard: every write endpoint of the API refuses a Viewer, so a future route cannot slip past the access check.</summary>
    [Fact]
    public async Task Every_write_endpoint_refuses_a_Viewer()
    {
        var a = await ArrangeAsync();
        await ShareAsync(a.Owner, a.Mission.Code, a.Guest.PublicUid, "VIEWER");
        var report = (await (await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/missions/{a.Mission.Code}/reports", new { kind = "DRAFT" })).Content.ReadFromJsonAsync<ReportDto>())!;
        var values = new Dictionary<string, string>
        {
            ["missions"] = a.Mission.Code, ["flights"] = a.Flight.Code, ["media"] = a.MediaId.ToString(), ["ai-jobs"] = a.JobId.ToString(),
            ["detections"] = a.DetectionId.ToString(), ["reports"] = report.Id.ToString(), ["review-disputes"] = Guid.NewGuid().ToString(),
            ["notifications"] = Guid.NewGuid().ToString(), ["accounts"] = a.Guest.PublicUid,
        };
        var writes = Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => (Method: m, Route: e.RoutePattern.RawText!)))
            // playback-url is a POST that only issues a short-lived READ token, which a Viewer may hold.
            .Where(x => x.Method is "POST" or "PATCH" or "PUT" or "DELETE" && !x.Route.Contains("auth/") && !x.Route.EndsWith("playback-url"))
            .Distinct().ToList();
        Assert.True(writes.Count >= 15, $"only {writes.Count} write endpoints found");

        foreach (var (method, route) in writes)
        {
            var path = "/" + route.TrimStart('/');
            var resource = path.Split('/', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2) ?? "";
            path = System.Text.RegularExpressions.Regex.Replace(path, @"\{[^}]+\}", _ => values.GetValueOrDefault(resource, "x"));
            var response = await SendAsync(a.GuestSession, new HttpMethod(method), path, new { });
            Assert.False(response.IsSuccessStatusCode, $"{method} {path} succeeded for a Viewer ({(int)response.StatusCode})");
        }
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(a.GuestSession, HttpMethod.Get, $"/api/v1/missions/{a.Mission.Code}")).StatusCode); // still a reader
    }

    [Fact]
    public async Task Activity_is_readable_by_current_mission_readers_only_and_is_redacted()
    {
        var a = await ArrangeAsync();
        await ShareAsync(a.Owner, a.Mission.Code, a.Guest.PublicUid, "VIEWER");
        var url = $"/api/v1/missions/{a.Mission.Code}/activity";
        var rows = (await (await SendAsync(a.Owner, HttpMethod.Get, url)).Content.ReadFromJsonAsync<List<MissionActivityDto>>())!;
        Assert.Contains(rows, r => r.Action == "MEDIA_UPLOADED" && r.FlightCode == a.Flight.Code && r.Summary is null); // no hash/size detail
        Assert.Contains(rows, r => r.Action == "MISSION_STATE_CHANGED" && r.Summary == "Draft->Active");
        Assert.DoesNotContain(rows, r => r.Action.StartsWith("AI_ATTEMPT_"));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(a.GuestSession, HttpMethod.Get, url)).StatusCode);                              // Viewer
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi)), HttpMethod.Get, url)).StatusCode); // SPHI
        var unrelated = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(unrelated, HttpMethod.Get, url)).StatusCode);
        var otherUnit = await Factory.CreateUnitAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: otherUnit)), HttpMethod.Get, url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin)), HttpMethod.Get, url)).StatusCode);
    }

    [Fact]
    public async Task Analytics_counts_current_findings_and_a_dispute_notifies_the_units_SPHIs()
    {
        var a = await ArrangeAsync();
        var sphiUser = await Factory.CreateUserAsync(RoleKeys.Sphi);
        var sphi = await LoginAsync(sphiUser);
        await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/detections/{a.DetectionId}/reviews", new { verdict = "CORRECT", expectedVersion = 0 });
        var other = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        await SendAsync(other, HttpMethod.Post, $"/api/v1/detections/{a.DetectionId}/reviews", new { verdict = "FALSE_POSITIVE", expectedVersion = 0 });

        var stats = (await (await SendAsync(a.Owner, HttpMethod.Get, $"/api/v1/missions/{a.Mission.Code}/analytics")).Content.ReadFromJsonAsync<MissionAnalyticsDto>())!;
        Assert.Equal(1, stats.Disputed);
        Assert.Equal(stats.Findings, stats.Reviewed + stats.Pending + stats.Disputed);
        Assert.Equal(stats.Findings, stats.MockFindings);
        Assert.Equal(stats.Findings, stats.ByFlight[a.Flight.Code]);

        var inbox = (await (await SendAsync(sphi, HttpMethod.Get, "/api/v1/notifications")).Content.ReadFromJsonAsync<List<NotificationDto>>())!;
        var note = Assert.Single(inbox, n => n.MissionCode == a.Mission.Code && n.Category == "REVIEW");
        Assert.Equal("/sphi/work-center", note.Link);
        Assert.False(note.Read);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/notifications/{note.Id}/read")).StatusCode); // not the owner's
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(sphi, HttpMethod.Post, $"/api/v1/notifications/{note.Id}/read")).StatusCode);
        Assert.True((await (await SendAsync(sphi, HttpMethod.Get, "/api/v1/notifications")).Content.ReadFromJsonAsync<List<NotificationDto>>())!.Single(n => n.Id == note.Id).Read);
        // The SPHI who opened the dispute is not notified about their own action.
        var mine = (await (await SendAsync(other, HttpMethod.Get, "/api/v1/notifications")).Content.ReadFromJsonAsync<List<NotificationDto>>())!;
        Assert.DoesNotContain(mine, n => n.MissionCode == a.Mission.Code && n.Category == "REVIEW");
    }
}
