using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Review;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>S09 V1: detection reviews (per-reviewer chains) and SPHI disputes, against real SQL Server, MOCK detections.</summary>
public class ReviewTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    private sealed record Arranged(Session Owner, Session Sphi, Session Sphi2, Business.Missions.FlightDto Flight, Guid JobId, long DetectionId);

    private async Task<Arranged> ArrangeAsync()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 41, 80, 60);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        var detections = await DetectionsAsync(owner, job.Id);
        Assert.NotEmpty(detections);
        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        var sphi2 = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        return new Arranged(owner, sphi, sphi2, flight, job.Id, detections[0].Id);
    }

    private Task<HttpResponseMessage> ReviewAsync(Session s, long detectionId, string verdict, int expected, string? comment = null) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/detections/{detectionId}/reviews", new { verdict, comment, expectedVersion = expected });

    private static async Task<DetectionReviewsDto> Body(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<DetectionReviewsDto>())!;
    }

    [Fact]
    public async Task A_reviewer_appends_own_versions_and_a_stale_expected_version_is_refused()
    {
        var a = await ArrangeAsync();
        var v1 = await Body(await ReviewAsync(a.Owner, a.DetectionId, "CORRECT", 0));
        Assert.Equal(1, v1.MyCurrentVersion);

        var stale = await ReviewAsync(a.Owner, a.DetectionId, "FALSE_POSITIVE", 0);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("VERSION_CONFLICT", await CodeAsync(stale));

        var v2 = await Body(await ReviewAsync(a.Owner, a.DetectionId, "FALSE_POSITIVE", 1, "only a shadow"));
        Assert.Equal(2, v2.MyCurrentVersion);
        Assert.Equal([("CORRECT", false), ("FALSE_POSITIVE", true)], v2.Versions.Select(v => (v.Verdict, v.IsCurrent)));
        Assert.All(v2.Versions, v => Assert.True(v.IsMine));
        Assert.Null(v2.Dispute); // one reviewer changing their mind is not a dispute

        var list = (await (await SendAsync(a.Owner, HttpMethod.Get, $"/api/v1/ai-jobs/{a.JobId}/reviews")).Content.ReadFromJsonAsync<List<DetectionReviewsDto>>())!;
        Assert.Equal(2, list.Single(d => d.DetectionId == a.DetectionId).Versions.Count);
    }

    [Fact]
    public async Task Correct_vs_false_positive_opens_a_dispute_that_only_a_non_involved_SPHI_resolves()
    {
        var a = await ArrangeAsync();
        await Body(await ReviewAsync(a.Owner, a.DetectionId, "CORRECT", 0));
        var afterSphi = await Body(await ReviewAsync(a.Sphi, a.DetectionId, "FALSE_POSITIVE", 0));
        Assert.Equal("Open", afterSphi.Dispute!.State);
        Assert.Equal(1, afterSphi.MyCurrentVersion); // the SPHI's chain is independent of the owner's

        var queue = (await (await SendAsync(a.Sphi2, HttpMethod.Get, "/api/v1/review-disputes?state=Open")).Content.ReadFromJsonAsync<List<DisputeDto>>())!;
        var dispute = Assert.Single(queue, d => d.DetectionId == a.DetectionId);
        Assert.Equal(["CORRECT", "FALSE_POSITIVE"], dispute.CurrentVerdicts.Select(v => v.Verdict).Order());
        Assert.Equal("MOCK", dispute.Provenance);
        Assert.Null(dispute.VideoMediaId); // a still image: the UI links to the flight's AI analysis instead
        Assert.False(dispute.CallerReviewed);

        var body = new { effectiveVerdict = "CORRECT", reason = "Water visible in the frame", expectedVersion = dispute.Version };
        var owner = await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/review-disputes/{dispute.Id}/resolution", body);
        Assert.Equal(HttpStatusCode.Forbidden, owner.StatusCode);
        var involved = await SendAsync(a.Sphi, HttpMethod.Post, $"/api/v1/review-disputes/{dispute.Id}/resolution", body);
        Assert.Equal(HttpStatusCode.Forbidden, involved.StatusCode); // 403 bodies carry no detail; the UI explains via CallerReviewed
        var seenByInvolved = (await (await SendAsync(a.Sphi, HttpMethod.Get, $"/api/v1/review-disputes/{dispute.Id}")).Content.ReadFromJsonAsync<DisputeDto>())!;
        Assert.True(seenByInvolved.CallerReviewed);
        var unsure = await SendAsync(a.Sphi2, HttpMethod.Post, $"/api/v1/review-disputes/{dispute.Id}/resolution", body with { effectiveVerdict = "UNSURE" });
        Assert.Equal(HttpStatusCode.BadRequest, unsure.StatusCode);

        var resolved = await SendAsync(a.Sphi2, HttpMethod.Post, $"/api/v1/review-disputes/{dispute.Id}/resolution", body);
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        var done = (await resolved.Content.ReadFromJsonAsync<DisputeDto>())!;
        Assert.Equal(("Resolved", "CORRECT"), (done.State, done.EffectiveVerdict));
        Assert.Equal(["Opened", "Resolved"], done.History.Select(h => h.Action));
        Assert.Equal("Water visible in the frame", done.History[^1].Reason);
        // The PHI verdicts are untouched by the resolution.
        Assert.Equal(["CORRECT", "FALSE_POSITIVE"], done.CurrentVerdicts.Select(v => v.Verdict).Order());

        var again = await SendAsync(a.Sphi2, HttpMethod.Post, $"/api/v1/review-disputes/{dispute.Id}/resolution", body with { expectedVersion = done.Version });
        Assert.Equal("INVALID_STATE", await CodeAsync(again));
        var stale = await SendAsync(a.Sphi2, HttpMethod.Post, $"/api/v1/review-disputes/{dispute.Id}/resolution", body);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // A new verdict that still conflicts (owner CORRECT vs SPHI WRONG_CLASS) reopens the resolved case.
        var reopened = await Body(await ReviewAsync(a.Sphi, a.DetectionId, "WRONG_CLASS", 1, "looks like a bucket"));
        Assert.Equal(("Open", null), (reopened.Dispute!.State, reopened.Dispute.EffectiveVerdict));
        var detail = (await (await SendAsync(a.Sphi2, HttpMethod.Get, $"/api/v1/review-disputes/{dispute.Id}")).Content.ReadFromJsonAsync<DisputeDto>())!;
        Assert.Equal(["Opened", "Resolved", "Reopened"], detail.History.Select(h => h.Action));

        // Agreement afterwards does not close it; only an SPHI resolution does.
        var agreed = await Body(await ReviewAsync(a.Sphi, a.DetectionId, "CORRECT", 2));
        Assert.Equal("Open", agreed.Dispute!.State);
    }

    [Fact]
    public async Task Unsure_never_opens_a_dispute_and_other_PHIs_cannot_see_or_review()
    {
        var a = await ArrangeAsync();
        await Body(await ReviewAsync(a.Owner, a.DetectionId, "CORRECT", 0));
        var unsure = await Body(await ReviewAsync(a.Sphi, a.DetectionId, "UNSURE", 0));
        Assert.Null(unsure.Dispute);

        var other = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi));
        Assert.Equal(HttpStatusCode.NotFound, (await ReviewAsync(other, a.DetectionId, "CORRECT", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(other, HttpMethod.Get, $"/api/v1/ai-jobs/{a.JobId}/reviews")).StatusCode);
        var theirs = (await (await SendAsync(other, HttpMethod.Get, "/api/v1/review-disputes")).Content.ReadFromJsonAsync<List<DisputeDto>>())!;
        Assert.DoesNotContain(theirs, d => d.DetectionId == a.DetectionId);

        var elsewhere = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: await Factory.CreateUnitAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await ReviewAsync(elsewhere, a.DetectionId, "CORRECT", 0)).StatusCode);
    }

    [Fact]
    public async Task Invalid_requests_are_refused_and_review_history_is_append_only_in_the_database()
    {
        var a = await ArrangeAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await ReviewAsync(a.Owner, a.DetectionId, "WRONG_CLASS", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReviewAsync(a.Owner, a.DetectionId, "CONFIRM", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReviewAsync(a.Owner, a.DetectionId, "CORRECT", -1)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReviewAsync(a.Owner, a.DetectionId, "CORRECT", 0, new string('x', 501))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(a.Owner, HttpMethod.Get, "/api/v1/review-disputes?state=1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReviewAsync(a.Owner, long.MaxValue, "CORRECT", 0)).StatusCode);

        await Body(await ReviewAsync(a.Owner, a.DetectionId, "CORRECT", 0));
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DataAccess.Data.AeroGuardDbContext>();
        var update = await Assert.ThrowsAsync<SqlException>(() =>
            db.Database.ExecuteSqlAsync($"UPDATE dbo.DetectionReviews SET Verdict = 'FalsePositive' WHERE DetectionId = {a.DetectionId}"));
        Assert.Contains("append-only", update.Message);
        var delete = await Assert.ThrowsAsync<SqlException>(() =>
            db.Database.ExecuteSqlAsync($"DELETE FROM dbo.DetectionReviews WHERE DetectionId = {a.DetectionId}"));
        Assert.Contains("append-only", delete.Message);
    }
}

public class ReviewRuleTests
{
    [Theory]
    [InlineData(new[] { DetectionVerdict.Correct, DetectionVerdict.FalsePositive }, true)]
    [InlineData(new[] { DetectionVerdict.Correct, DetectionVerdict.WrongClass }, true)]
    [InlineData(new[] { DetectionVerdict.Correct, DetectionVerdict.Correct }, false)]
    [InlineData(new[] { DetectionVerdict.FalsePositive, DetectionVerdict.WrongClass }, false)]
    [InlineData(new[] { DetectionVerdict.Unsure, DetectionVerdict.Correct }, false)]
    [InlineData(new[] { DetectionVerdict.Unsure, DetectionVerdict.FalsePositive }, false)]
    [InlineData(new[] { DetectionVerdict.Correct }, false)]
    public void Only_correct_against_a_negative_verdict_conflicts(DetectionVerdict[] latest, bool conflict) =>
        Assert.Equal(conflict, ReviewRules.Conflicts(latest));

    [Fact]
    public void Wire_names_round_trip_and_unknown_names_are_refused()
    {
        foreach (var v in Enum.GetValues<DetectionVerdict>())
            Assert.Equal(v, ReviewRules.Parse(ReviewRules.Wire(v)));
        Assert.Null(ReviewRules.Parse("correct"));
        Assert.Null(ReviewRules.Parse("CONFIRM"));
        Assert.NotNull(ReviewRules.Validate(DetectionVerdict.WrongClass, "  ", 0));
        Assert.Null(ReviewRules.Validate(DetectionVerdict.WrongClass, "bucket", 0));
    }
}
