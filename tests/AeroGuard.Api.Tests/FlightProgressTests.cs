using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Missions;
using AeroGuard.Business.Review;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;
using Microsoft.Extensions.DependencyInjection;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>OPS-G19 (Thikal 2026-11-21): flight states are system-derived from evidence; Completed stays manual.</summary>
public class FlightProgressTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    private async Task<string> StateAsync(Session s, string flightCode) =>
        (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/flights/{flightCode}")).Content.ReadFromJsonAsync<FlightDto>())!.State;

    private Task<HttpResponseMessage> ReviewAsync(Session s, long detectionId, string verdict, int expected) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/detections/{detectionId}/reviews", new { verdict, expectedVersion = expected });

    [Fact]
    public async Task Flight_state_follows_upload_analysis_and_review_and_completion_stays_manual()
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync();
        Assert.Equal("Planned", await StateAsync(owner, flight.Code));

        await UploadPngAsync(owner, flight.Code, 91, 80, 60);
        Assert.Equal("Uploaded", await StateAsync(owner, flight.Code));

        var job = await CreateJobAsync(owner, flight.Code, All);
        Assert.Equal("Uploaded", await StateAsync(owner, flight.Code)); // queued is not analysed
        await DrainAsync(job.Id);
        Assert.Equal("Analyzed", await StateAsync(owner, flight.Code));

        var detections = await DetectionsAsync(owner, job.Id);
        Assert.NotEmpty(detections);
        foreach (var d in detections.Skip(1))
            Assert.Equal(HttpStatusCode.OK, (await ReviewAsync(owner, d.Id, "CORRECT", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReviewAsync(owner, detections[0].Id, "UNSURE", 0)).StatusCode);
        Assert.Equal("Analyzed", await StateAsync(owner, flight.Code)); // UNSURE is not a resolved review
        Assert.Equal(HttpStatusCode.OK, (await ReviewAsync(owner, detections[0].Id, "CORRECT", 1)).StatusCode);
        Assert.Equal("Reviewed", await StateAsync(owner, flight.Code));

        // Post-Reviewed uploads are refused (OPS-G19 default deny, Thikal's choice).
        var late = await UploadAsync(owner, flight.Code, SyntheticMedia.Png(92), "late.png");
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);

        // Completed is never automatic: the owner completes the flight, then the mission.
        var current = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}")).Content.ReadFromJsonAsync<FlightDto>())!;
        var done = await SendAsync(owner, HttpMethod.Post, $"/api/v1/flights/{flight.Code}/transitions",
            new { targetState = "Completed", expectedVersion = current.Version });
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        var m = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/missions/{mission.Code}")).Content.ReadFromJsonAsync<MissionDto>())!;
        var completed = await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/transitions",
            new { targetState = "Completed", expectedVersion = m.Version });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);

        var derived = WithDb(db => db.OperationalAuditEvents.Where(e => e.FlightId == FlightId(flight) && e.Action == "FLIGHT_STATE_DERIVED")
            .OrderBy(e => e.Id).Select(e => e.Detail).ToList());
        Assert.Equal(["Planned->Uploaded", "Uploaded->Analyzed", "Analyzed->Reviewed"], derived);
    }

    [Fact]
    public async Task An_open_dispute_moves_a_reviewed_flight_back_until_an_SPHI_resolves_it()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 93, 80, 60);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        var detections = await DetectionsAsync(owner, job.Id);
        foreach (var d in detections)
            await ReviewAsync(owner, d.Id, "CORRECT", 0);
        Assert.Equal("Reviewed", await StateAsync(owner, flight.Code));

        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        var conflict = (await (await ReviewAsync(sphi, detections[0].Id, "FALSE_POSITIVE", 0)).Content.ReadFromJsonAsync<DetectionReviewsDto>())!;
        Assert.Equal("Open", conflict.Dispute!.State);
        Assert.Equal("Analyzed", await StateAsync(owner, flight.Code));

        // A stale stored Reviewed (e.g. a recalculation that failed) cannot be completed while the dispute is open.
        await Factory.SetFlightStateAsync(flight.Code, FlightState.Reviewed);
        var stale = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}")).Content.ReadFromJsonAsync<FlightDto>())!;
        var refused = await SendAsync(owner, HttpMethod.Post, $"/api/v1/flights/{flight.Code}/transitions",
            new { targetState = "Completed", expectedVersion = stale.Version });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("INVALID_STATE", await CodeAsync(refused));

        var sphi2 = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        var dispute = (await (await SendAsync(sphi2, HttpMethod.Get, $"/api/v1/review-disputes/{conflict.Dispute.Id}")).Content.ReadFromJsonAsync<DisputeDto>())!;
        var resolved = await SendAsync(sphi2, HttpMethod.Post, $"/api/v1/review-disputes/{dispute.Id}/resolution",
            new { effectiveVerdict = "FALSE_POSITIVE", reason = "Shadow, no water", expectedVersion = dispute.Version });
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        Assert.Equal("Reviewed", await StateAsync(owner, flight.Code));
    }

    [Fact]
    public async Task A_failed_analysis_never_advances_the_flight()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 94);
        await UploadAsync(owner, flight.Code, SyntheticMedia.JpegStructure(5), "nosof.jpg"); // accepted, but cannot be decoded
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        Assert.Equal("Partial", (await GetJobAsync(owner, job.Id)).State);
        Assert.Equal("Uploaded", await StateAsync(owner, flight.Code));
    }

    [Fact]
    public async Task Backfill_brings_flights_with_older_evidence_up_to_date()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 95);
        await Factory.SetFlightStateAsync(flight.Code, FlightState.Planned); // as stored before states were derived

        using (var scope = Factory.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<FlightProgress>().BackfillAsync() >= 1);
        Assert.Equal("Uploaded", await StateAsync(owner, flight.Code));
    }
}

public class ReviewCoverageRulesTests
{
    [Theory]
    [InlineData(new[] { DetectionVerdict.Correct }, null, null, DetectionVerdict.Correct)]
    [InlineData(new[] { DetectionVerdict.Correct, DetectionVerdict.Correct }, null, null, DetectionVerdict.Correct)]
    [InlineData(new[] { DetectionVerdict.Unsure }, null, null, null)]
    [InlineData(new[] { DetectionVerdict.Correct, DetectionVerdict.Unsure }, null, null, null)]
    [InlineData(new DetectionVerdict[0], null, null, null)]
    [InlineData(new[] { DetectionVerdict.Correct, DetectionVerdict.FalsePositive }, ReviewDisputeState.Open, null, null)]
    [InlineData(new[] { DetectionVerdict.Correct, DetectionVerdict.FalsePositive }, ReviewDisputeState.Resolved, DetectionVerdict.FalsePositive, DetectionVerdict.FalsePositive)]
    public void Effective_verdict(DetectionVerdict[] verdicts, ReviewDisputeState? dispute, DetectionVerdict? resolved, DetectionVerdict? expected) =>
        Assert.Equal(expected, ReviewCoverage.Effective(verdicts, dispute, resolved));

    [Theory]
    [InlineData(FlightState.Planned, false, false, false, FlightState.Planned)]
    [InlineData(FlightState.Planned, true, false, false, FlightState.Uploaded)]
    [InlineData(FlightState.Uploaded, true, true, false, FlightState.Analyzed)]
    [InlineData(FlightState.Analyzed, true, true, true, FlightState.Reviewed)]
    [InlineData(FlightState.Reviewed, true, true, false, FlightState.Analyzed)]
    [InlineData(FlightState.Completed, true, false, false, FlightState.Completed)]
    public void Derived_flight_state(FlightState current, bool media, bool analysed, bool reviewed, FlightState expected) =>
        Assert.Equal(expected, ReviewCoverage.DeriveFlightState(current, media, analysed, reviewed));
}
