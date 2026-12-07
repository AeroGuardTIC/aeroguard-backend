using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Dashboard;
using AeroGuard.Business.Media;
using AeroGuard.Business.Missions;
using AeroGuard.Business.Review;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;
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
        // One image failed and its retry is still queued: the flight has evidence but is not fully analysed.
        Assert.Equal((0, 1), (a.FlightsByState["Planned"], a.FlightsByState["Uploaded"]));
        Assert.Equal((3, 0, 0), (a.Images, a.Videos, a.ExtractedFrames));
        Assert.Equal((2, 1, 0), (a.AnalysisItemsByLatestAttemptState["Completed"], a.AnalysisItemsByLatestAttemptState["Queued"],
            a.AnalysisItemsByLatestAttemptState["Failed"]));
        Assert.Equal((0, mock), (a.RealDetections, a.MockDetections));
        Assert.DoesNotContain(a.NotAvailable, n => n.StartsWith("detectionsByClass")); // R8: now served, REAL only
        Assert.Empty(a.AiPotentialFindingsByClass); // MOCK boxes never enter the class breakdown (DEC-B6)
        Assert.Equal((mock, (double?)null, 0), (a.CurrentAiFindings, a.ReviewThreshold, a.MissedByAi));
        Assert.DoesNotContain(a.NotAvailable, n => n.StartsWith("humanReview")); // S09 V1 review now exists
        Assert.Equal((mock, mock, 0), (a.ReviewOutcomes.Findings, a.ReviewOutcomes.NotReviewed, a.ReviewOutcomes.Correct));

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
        var (owner, _, mission, _) = await ArrangeFlightAsync(unit); // mission date: a week ahead (no past dates on create)
        string Day(int offset) => mission.MissionDate.AddDays(offset).ToString("yyyy-MM-dd");
        Assert.Equal(1, (await DashboardAsync(owner, $"?from={Day(0)}&to={Day(0)}")).MissionsByState["Active"]);
        Assert.Equal(0, (await DashboardAsync(owner, $"?from={Day(1)}")).MissionsByState["Active"]);
        Assert.Equal(0, (await DashboardAsync(owner, $"?to={Day(-1)}")).FlightsByState["Planned"]);

        var inverted = await SendAsync(owner, HttpMethod.Get, $"/api/v1/dashboard?from={Day(1)}&to={Day(0)}");
        Assert.Equal(HttpStatusCode.BadRequest, inverted.StatusCode);
        Assert.Equal("VALIDATION_FAILED", await CodeAsync(inverted));
    }

    [Fact]
    public async Task Mission_and_same_name_filters_scope_every_panel_and_reanalysis_is_not_double_counted()
    {
        var unit = await Factory.CreateUnitAsync();
        var (ownerA, _, missionA, flightA) = await ArrangeFlightAsync(unit);   // mission names are unique (24 Nov), so a name selects one mission
        var (ownerB, _, missionB, flightB) = await ArrangeFlightAsync(unit);
        await UploadPngAsync(ownerA, flightA.Code, 61);
        await UploadPngAsync(ownerB, flightB.Code, 62);
        var first = await CreateJobAsync(ownerA, flightA.Code, All);
        await DrainAsync(first.Id);
        var perRun = (await DetectionsAsync(ownerA, first.Id)).Count;
        var second = await CreateJobAsync(ownerA, flightA.Code, All); // re-analysis of the same image
        await DrainAsync(second.Id);

        var a = await DashboardAsync(ownerA);
        Assert.Equal((perRun, perRun), (a.MockDetections, a.CurrentAiFindings)); // the newer run replaces the older one
        Assert.Equal(perRun, a.ReviewOutcomes.Findings);

        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: unit));
        var all = await DashboardAsync(sphi);
        Assert.Equal(2, all.SelectedMissions.Count);
        Assert.Equal(2, all.AvailableMissions.Count);

        var one = await DashboardAsync(sphi, $"?missionCode={missionA.Code}");
        Assert.Equal([missionA.Code], one.SelectedMissions.Select(m => m.Code));
        Assert.Equal((1, perRun), (one.Images, one.MockDetections));
        Assert.Equal(2, one.AvailableMissions.Count); // the picker still lists everything in scope
        Assert.All(one.RecentActivity, e => Assert.Equal(missionA.Code, e.MissionCode));
        Assert.Contains(one.RecentActivity, e => e.Action == "AI_JOB_CREATED");
        Assert.DoesNotContain(one.RecentActivity, e => e.Action.StartsWith("AI_ATTEMPT_"));

        var byName = await DashboardAsync(sphi, "?missionName=" + Uri.EscapeDataString("  " + missionA.Name.ToUpperInvariant() + " "));
        Assert.Equal([missionA.Code], byName.SelectedMissions.Select(m => m.Code)); // trimmed, case-insensitive
        Assert.Equal(1, byName.Images);

        // Review outcomes follow the current findings.
        var dets = await DetectionsAsync(ownerA, second.Id);
        var reviewed = await SendAsync(ownerA, HttpMethod.Post, $"/api/v1/detections/{dets[0].Id}/reviews", new { verdict = "CORRECT", expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
        var afterReview = await DashboardAsync(ownerA);
        Assert.Equal((1, perRun - 1), (afterReview.ReviewOutcomes.Correct, afterReview.ReviewOutcomes.NotReviewed));

        // Another PHI's mission code is not a way in: the filter only narrows the caller's own scope.
        Assert.Empty((await DashboardAsync(ownerB, $"?missionCode={missionA.Code}")).SelectedMissions);
        var both = await SendAsync(sphi, HttpMethod.Get, $"/api/v1/dashboard?missionCode={missionA.Code}&missionName=x");
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(sphi, HttpMethod.Get, "/api/v1/dashboard?missionName=" + new string('x', 201))).StatusCode);
    }

    [Fact]
    public async Task R8_current_findings_equal_mission_analytics_with_video_frames_and_partial_reruns()
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync(await Factory.CreateUnitAsync());
        await UploadPngAsync(owner, flight.Code, 141);
        var video = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(seed: 142), "v.mp4")).Content.ReadFromJsonAsync<MediaDto>())!;
        Assert.Equal(ExtractionOutcome.Completed, (await ProcessAsync(video.Id)).Item1);
        var frames = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{video.Id}/frames")).Content.ReadFromJsonAsync<List<FrameDto>>())!;
        Assert.True(frames.Count >= 2);

        var full = await CreateJobAsync(owner, flight.Code, All);          // image + every frame
        await DrainAsync(full.Id);
        var again = await CreateJobAsync(owner, flight.Code, All);         // full re-run replaces every source
        await DrainAsync(again.Id);
        var partial = await CreateJobAsync(owner, flight.Code, new { selectionMode = "SELECTED", frameIds = new[] { frames[0].Id } });
        await DrainAsync(partial.Id);                                      // one frame re-run; the rest stay on the earlier run

        var d = await DashboardAsync(owner);
        var a = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/missions/{mission.Code}/analytics")).Content.ReadFromJsonAsync<MissionAnalyticsDto>())!;
        Assert.True(a.Findings > 0);
        Assert.Equal((a.Findings, a.MockFindings, a.RealFindings), (d.RealDetections + d.MockDetections, d.MockDetections, d.RealDetections));
        Assert.Equal(a.Findings, d.CurrentAiFindings); // no threshold in this factory
        Assert.Empty(d.AiPotentialFindingsByClass);   // MOCK only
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

/// <summary>
/// R8 (DEC-B6, G6): the named AI counters on a REAL-provenance SYNTHETIC scripted double with the D34 test threshold 0.25.
/// 80-px images: class-a 0.90 + class-b 0.10; 90-px: class-b 0.80 + class-a 0.60; 70-px: class-a 0.10 (no finding).
/// </summary>
public class DashboardCounterTests : AnalysisTestBase, IClassFixture<ThresholdAiFactory>
{
    public DashboardCounterTests(ThresholdAiFactory factory) : base(factory)
    {
        factory.Adapter.Provenance = InferenceProvenance.Real;
        factory.Adapter.Behavior = r => Task.FromResult(new InferenceResult(r.ImageWidth switch
        {
            80 => [new InferenceDetection(0, 0, "class-a", 0.90, 1, 1, 9, 9), new InferenceDetection(1, 1, "class-b", 0.10, 20, 20, 29, 29)],
            90 => [new InferenceDetection(0, 1, "class-b", 0.80, 1, 1, 9, 9), new InferenceDetection(1, 0, "class-a", 0.60, 20, 20, 29, 29)],
            _ => [new InferenceDetection(0, 0, "class-a", 0.10, 1, 1, 9, 9)],
        }, null, null));
    }

    [Fact]
    public async Task Counters_follow_their_definitions_and_current_findings_equal_the_per_mission_analytics()
    {
        var unit = await Factory.CreateUnitAsync();
        var (owner1, _, mission1, flight1) = await ArrangeFlightAsync(unit);
        var (owner2, _, mission2, flight2) = await ArrangeFlightAsync(unit);
        await UploadPngAsync(owner1, flight1.Code, 81, 80, 50);
        await UploadPngAsync(owner1, flight1.Code, 82, 70, 50);
        await UploadPngAsync(owner2, flight2.Code, 83, 90, 50);
        var job1 = await CreateJobAsync(owner1, flight1.Code, All);
        await DrainAsync(job1.Id);
        var job2 = await CreateJobAsync(owner2, flight2.Code, All);
        await DrainAsync(job2.Id);

        // Human decisions: the 0.90 finding is CORRECT; the no-box image hides a risk (INCORRECT = missed by AI).
        var top = (await DetectionsAsync(owner1, job1.Id)).Single(d => d.Confidence > 0.5);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner1, HttpMethod.Post, $"/api/v1/detections/{top.Id}/reviews", new { verdict = "CORRECT", expectedVersion = 0 })).StatusCode);
        var noBox = Assert.Single((await (await SendAsync(owner1, HttpMethod.Get, $"/api/v1/ai-jobs/{job1.Id}/source-reviews")).Content.ReadFromJsonAsync<List<SourceReviewsDto>>())!);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner1, HttpMethod.Post, $"/api/v1/analysis-attempts/{noBox.AttemptId}/source-reviews",
            new { verdict = "INCORRECT", comment = "standing water the AI missed", expectedVersion = 0 })).StatusCode);

        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: unit));
        var d = (await (await SendAsync(sphi, HttpMethod.Get, "/api/v1/dashboard")).Content.ReadFromJsonAsync<DashboardDto>())!;
        Assert.Equal((5, 0.25, 3, 0), (d.CurrentAiFindings, d.ReviewThreshold, d.RealDetections, d.MockDetections));
        Assert.Equal((1, 0, 1), (d.ReviewOutcomes.Correct, d.ReviewOutcomes.WrongClass, d.MissedByAi));
        Assert.Equal(new Dictionary<string, int> { ["class-a"] = 2, ["class-b"] = 1 }, d.AiPotentialFindingsByClass);

        // G6 / I-9 R8: the dashboard's current AI findings equal the sum of the per-mission analytics in the same scope.
        var perMission = new List<MissionAnalyticsDto>();
        foreach (var code in new[] { mission1.Code, mission2.Code })
            perMission.Add((await (await SendAsync(sphi, HttpMethod.Get, $"/api/v1/missions/{code}/analytics")).Content.ReadFromJsonAsync<MissionAnalyticsDto>())!);
        Assert.Equal(d.RealDetections + d.MockDetections, perMission.Sum(m => m.Findings));
        Assert.Equal(d.RealDetections, perMission.Sum(m => m.RealFindings));
        Assert.Equal(d.AiPotentialFindingsByClass, perMission.SelectMany(m => m.ByClass).GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value)));

        // A PHI sees only own missions.
        var mine = (await (await SendAsync(owner2, HttpMethod.Get, "/api/v1/dashboard")).Content.ReadFromJsonAsync<DashboardDto>())!;
        Assert.Equal((2, 2, 0), (mine.CurrentAiFindings, mine.RealDetections, mine.MissedByAi));
        Assert.Equal(new Dictionary<string, int> { ["class-a"] = 1, ["class-b"] = 1 }, mine.AiPotentialFindingsByClass);
    }
}
