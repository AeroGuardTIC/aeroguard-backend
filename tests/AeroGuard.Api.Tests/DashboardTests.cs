using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Dashboard;
using AeroGuard.Models.Constants;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>D65 dashboard. Each test uses a fresh synthetic unit so counts are exact in the shared (isolated) test database.</summary>
public class DashboardTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    private async Task<DashboardDto> DashboardAsync(Session s, string query = "") =>
        (await (await SendAsync(s, HttpMethod.Get, "/api/v1/dashboard" + query)).Content.ReadFromJsonAsync<DashboardDto>())!;

    [Fact]
    public async Task Counts_are_scoped_split_by_axis_and_never_count_MOCK_as_real()
    {
        var unit = await Factory.CreateUnitAsync();
        var (ownerA, _, _, flightA) = await ArrangeFlightAsync(unit);
        var (ownerB, _, _, _) = await ArrangeFlightAsync(unit);
        await UploadPngAsync(ownerA, flightA.Code, 1);
        await UploadPngAsync(ownerA, flightA.Code, 2);
        await UploadAsync(ownerA, flightA.Code, SyntheticMedia.JpegStructure(3), "nosof.jpg"); // will fail decoding
        var job = await CreateJobAsync(ownerA, flightA.Code, All);
        await DrainAsync(job.Id);
        var mock = (await DetectionsAsync(ownerA, job.Id)).Count;
        Assert.True(mock > 0);

        // Manual retry of the failed item: the latest attempt replaces the old outcome, it is not added to it.
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(ownerA, HttpMethod.Post, $"/api/v1/ai-jobs/{job.Id}/retry-failed")).StatusCode);

        var a = await DashboardAsync(ownerA);
        Assert.Equal(("PHI_OWN", unit), (a.Scope, a.UnitCode));
        Assert.Equal(1, a.MissionsByState["Active"]);
        Assert.Equal(1, a.FlightsByState["Planned"]); // AI never moves the D13 flight state
        Assert.Equal((3, 0, 0), (a.Images, a.Videos, a.ExtractedFrames));
        Assert.Equal((2, 1, 0), (a.AnalysisItemsByLatestAttemptState["Completed"], a.AnalysisItemsByLatestAttemptState["Queued"],
            a.AnalysisItemsByLatestAttemptState["Failed"]));
        Assert.Equal((0, mock), (a.RealDetections, a.MockDetections));
        Assert.Contains(a.NotAvailable, n => n.StartsWith("humanReview"));

        var b = await DashboardAsync(ownerB); // another PHI of the same unit sees only own missions
        Assert.Equal((1, 0, 0), (b.MissionsByState["Active"], b.Images, b.MockDetections));

        var sphi = await DashboardAsync(await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: unit)));
        Assert.Equal(("SPHI_UNIT", 2, 3, mock), (sphi.Scope, sphi.MissionsByState["Active"], sphi.Images, sphi.MockDetections));

        var foreign = await DashboardAsync(await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: await Factory.CreateUnitAsync())));
        Assert.Equal((0, 0, 0), (foreign.MissionsByState.Values.Sum(), foreign.Images, foreign.MockDetections));
        Assert.All(foreign.AnalysisItemsByLatestAttemptState.Values, v => Assert.Equal(0, v));
    }

    [Fact]
    public async Task Date_filter_applies_to_mission_date_and_rejects_inverted_ranges()
    {
        var unit = await Factory.CreateUnitAsync();
        var (owner, _, _, _) = await ArrangeFlightAsync(unit); // mission date 2026-11-12
        Assert.Equal(1, (await DashboardAsync(owner, "?from=2026-11-12&to=2026-11-12")).MissionsByState["Active"]);
        Assert.Equal(0, (await DashboardAsync(owner, "?from=2026-11-13")).MissionsByState["Active"]);
        Assert.Equal(0, (await DashboardAsync(owner, "?to=2026-11-11")).FlightsByState["Planned"]);

        var inverted = await SendAsync(owner, HttpMethod.Get, "/api/v1/dashboard?from=2026-11-13&to=2026-11-12");
        Assert.Equal(HttpStatusCode.BadRequest, inverted.StatusCode);
        Assert.Equal("VALIDATION_FAILED", await CodeAsync(inverted));
    }

    [Fact]
    public async Task Super_admin_and_anonymous_get_no_operational_counts()
    {
        var admin = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));
        var forbidden = await SendAsync(admin, HttpMethod.Get, "/api/v1/dashboard");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.DoesNotContain("Missions", await forbidden.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync("/api/v1/dashboard")).StatusCode);
    }
}
