using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Reports;
using AeroGuard.Business.Review;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>
/// C-04 4.1 Option A (Abi, 26 Nov): every analysed image/frame without an AI box needs a human decision before FINAL.
/// A SYNTHETIC scripted double stands in for the engine: 70-px-wide images get no box, any other width one box.
/// </summary>
public class SourceReviewTests : AnalysisTestBase, IClassFixture<ScriptedAiFactory>
{
    private const int NoBoxWidth = 70, BoxWidth = 80;

    public SourceReviewTests(ScriptedAiFactory factory) : base(factory)
    {
        factory.Adapter.Provenance = InferenceProvenance.Real;
        factory.Adapter.Behavior = r => Task.FromResult(new InferenceResult(
            r.ImageWidth == NoBoxWidth ? [] : [new InferenceDetection(0, 0, "fixture-class", 0.9, 1, 1, 9, 9)], null, null));
    }

    private sealed record Arranged(Session Owner, Business.Missions.MissionDto Mission, Business.Missions.FlightDto Flight, Guid JobId);

    /// <summary>A PHI-owned mission with <paramref name="noBox"/> box-free images and one boxed image (its finding reviewed CORRECT).</summary>
    private async Task<Arranged> ArrangeAsync(int noBox = 1)
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync();
        for (var i = 0; i < noBox; i++)
            await UploadPngAsync(owner, flight.Code, (byte)(60 + i), NoBoxWidth, 50);
        await UploadPngAsync(owner, flight.Code, 90, BoxWidth, 50);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        foreach (var d in await DetectionsAsync(owner, job.Id))
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/detections/{d.Id}/reviews", new { verdict = "CORRECT", expectedVersion = 0 })).StatusCode);
        return new Arranged(owner, mission, flight, job.Id);
    }

    private async Task<List<SourceReviewsDto>> SourcesAsync(Session s, Guid jobId)
    {
        var r = await SendAsync(s, HttpMethod.Get, $"/api/v1/ai-jobs/{jobId}/source-reviews");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<List<SourceReviewsDto>>())!;
    }

    private Task<HttpResponseMessage> DecideAsync(Session s, Guid attemptId, string verdict, int expected, string? comment = null) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/analysis-attempts/{attemptId}/source-reviews", new { verdict, comment, expectedVersion = expected });

    private async Task<ReportReadinessDto> ReadinessAsync(Session s, string mission) =>
        (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/missions/{mission}/reports/readiness")).Content.ReadFromJsonAsync<ReportReadinessDto>())!;

    private static async Task<SourceReviewsDto> Body(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<SourceReviewsDto>())!;
    }

    [Fact]
    public async Task A_no_box_image_blocks_FINAL_until_a_human_decides_and_decisions_are_versioned_and_append_only()
    {
        var a = await ArrangeAsync();
        var before = await ReadinessAsync(a.Owner, a.Mission.Code);
        Assert.Equal(["NO_BOX_NOT_REVIEWED"], before.Blockers.Select(b => b.Code));
        Assert.Equal((1, 0, 0), (before.Counts.NoBoxNotReviewed, before.Counts.NoBoxUnresolved, before.Counts.NoBoxMissedRisk));
        Assert.DoesNotContain(before.Disclosures, d => d.Code == "D35_V1");
        Assert.Equal(FlightState.Analyzed, WithDb(db => db.Flights.Single(f => f.Code == a.Flight.Code).State)); // not "Reviewed" yet

        var target = Assert.Single(await SourcesAsync(a.Owner, a.JobId));
        Assert.Equal((0, null, "REAL"), (target.MyCurrentVersion, target.Effective, target.Provenance));

        var v1 = await Body(await DecideAsync(a.Owner, target.AttemptId, "CORRECT", 0));
        Assert.Equal((1, "CORRECT"), (v1.MyCurrentVersion, v1.Effective));
        var stale = await DecideAsync(a.Owner, target.AttemptId, "UNSURE", 0);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("VERSION_CONFLICT", await CodeAsync(stale));

        var after = await ReadinessAsync(a.Owner, a.Mission.Code);
        Assert.Empty(after.Blockers);
        Assert.Equal(FlightState.Reviewed, WithDb(db => db.Flights.Single(f => f.Code == a.Flight.Code).State));
        Assert.Equal(1, WithDb(db => db.OperationalAuditEvents.Count(e => e.Action == "SOURCE_REVIEWED" && e.Detail!.StartsWith(target.AttemptId.ToString()))));

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DataAccess.Data.AeroGuardDbContext>();
        var update = await Assert.ThrowsAsync<SqlException>(() =>
            db.Database.ExecuteSqlAsync($"UPDATE dbo.SourceReviews SET Verdict = 'Unsure' WHERE AttemptId = {target.AttemptId}"));
        Assert.Contains("append-only", update.Message);
        var delete = await Assert.ThrowsAsync<SqlException>(() =>
            db.Database.ExecuteSqlAsync($"DELETE FROM dbo.SourceReviews WHERE AttemptId = {target.AttemptId}"));
        Assert.Contains("append-only", delete.Message);
    }

    [Fact]
    public async Task UNSURE_and_disagreement_keep_FINAL_blocked_and_a_missed_risk_needs_a_comment_and_is_disclosed()
    {
        var a = await ArrangeAsync();
        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi)); // same-unit supervisor
        var id = Assert.Single(await SourcesAsync(a.Owner, a.JobId)).AttemptId;

        var noComment = await DecideAsync(a.Owner, id, "INCORRECT", 0);
        Assert.Equal(HttpStatusCode.BadRequest, noComment.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DecideAsync(a.Owner, id, "NO_RISK", 0)).StatusCode);

        await Body(await DecideAsync(a.Owner, id, "UNSURE", 0));
        Assert.Equal(["NO_BOX_UNRESOLVED"], (await ReadinessAsync(a.Owner, a.Mission.Code)).Blockers.Select(b => b.Code));

        var missed = await Body(await DecideAsync(a.Owner, id, "INCORRECT", 1, "standing water in a tyre, top-left corner"));
        Assert.Equal("INCORRECT", missed.Effective);
        var r1 = await ReadinessAsync(a.Owner, a.Mission.Code);
        Assert.Empty(r1.Blockers);
        Assert.Contains(r1.Disclosures, d => d.Code == "MISSED_RISK");

        // A second reviewer disagrees: FINAL is blocked until the current decisions agree (no SPHI path yet, Abi question 2).
        var other = await Body(await DecideAsync(sphi, id, "CORRECT", 0));
        Assert.Null(other.Effective);
        Assert.Equal(["NO_BOX_UNRESOLVED"], (await ReadinessAsync(a.Owner, a.Mission.Code)).Blockers.Select(b => b.Code));
        var agreed = await Body(await DecideAsync(sphi, id, "INCORRECT", 1, "agree after zooming in"));
        Assert.Equal(("INCORRECT", 4), (agreed.Effective, agreed.Versions.Count));
        Assert.Equal(1, (await ReadinessAsync(a.Owner, a.Mission.Code)).Counts.NoBoxMissedRisk);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/missions/{a.Mission.Code}/reports", new { kind = "DRAFT" })).StatusCode);
    }

    [Fact]
    public async Task Only_a_current_no_box_run_is_a_target_and_Viewers_and_other_units_are_refused()
    {
        var a = await ArrangeAsync();
        var id = Assert.Single(await SourcesAsync(a.Owner, a.JobId)).AttemptId;
        var boxed = (await DetectionsAsync(a.Owner, a.JobId)).Single().AttemptId;

        var withBox = await DecideAsync(a.Owner, boxed, "CORRECT", 0);
        Assert.Equal(HttpStatusCode.Conflict, withBox.StatusCode);
        Assert.Equal("INVALID_STATE", await CodeAsync(withBox));
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(a.Owner, Guid.NewGuid(), "CORRECT", 0)).StatusCode);

        var viewerUser = await Factory.CreateUserAsync(RoleKeys.Phi);
        Assert.True((await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/missions/{a.Mission.Code}/shares", new { uid = viewerUser.PublicUid, grant = "VIEWER" })).IsSuccessStatusCode);
        var viewer = await LoginAsync(viewerUser);
        Assert.Single(await SourcesAsync(viewer, a.JobId)); // a Viewer reads
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(viewer, id, "CORRECT", 0)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Post, "/api/v1/source-reviews/batch", new { verdict = "CORRECT", attemptIds = new[] { id } })).StatusCode);

        var foreign = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: await Factory.CreateUnitAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(foreign, HttpMethod.Get, $"/api/v1/ai-jobs/{a.JobId}/source-reviews")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(foreign, id, "CORRECT", 0)).StatusCode);

        await Factory.SetMissionStateAsync(a.Mission.Code, MissionState.Completed);
        Assert.Equal(HttpStatusCode.Conflict, (await DecideAsync(a.Owner, id, "CORRECT", 0)).StatusCode);
        Assert.Equal(0, WithDb(db => db.SourceReviews.Count(r => r.AttemptId == id)));
    }

    [Fact]
    public async Task A_batch_records_CORRECT_once_per_listed_frame_with_one_batch_id_and_is_all_or_nothing()
    {
        var a = await ArrangeAsync(noBox: 3);
        var ids = (await SourcesAsync(a.Owner, a.JobId)).Select(s => s.AttemptId).ToList();
        Assert.Equal(3, ids.Count);
        var boxed = (await DetectionsAsync(a.Owner, a.JobId)).Single().AttemptId;
        Task<HttpResponseMessage> Batch(string verdict, IEnumerable<Guid> list) =>
            SendAsync(a.Owner, HttpMethod.Post, "/api/v1/source-reviews/batch", new { verdict, attemptIds = list.ToArray() });

        Assert.Equal(HttpStatusCode.BadRequest, (await Batch("INCORRECT", ids)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Batch("CORRECT", [])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Batch("CORRECT", [ids[0], ids[0]])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Batch("CORRECT", Enumerable.Range(0, SourceReviewRules.MaxBatch + 1).Select(_ => Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Batch("CORRECT", ids.Append(boxed))).StatusCode); // one non-target: nothing recorded
        Assert.Equal(0, WithDb(db => db.SourceReviews.Count(r => ids.Contains(r.AttemptId))));

        var ok = await Batch("CORRECT", ids);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var batch = (await ok.Content.ReadFromJsonAsync<BatchSourceReviewDto>())!;
        Assert.Equal(3, batch.Count);
        Assert.All(batch.Sources, s => Assert.Equal("CORRECT", s.Effective));
        Assert.Equal(3, WithDb(db => db.SourceReviews.Count(r => r.BatchId == batch.BatchId && ids.Contains(r.AttemptId))));
        Assert.Equal(1, WithDb(db => db.OperationalAuditEvents.Count(e => e.Action == "SOURCE_REVIEW_BATCH" && e.Detail!.StartsWith(batch.BatchId.ToString()))));
        Assert.Empty((await ReadinessAsync(a.Owner, a.Mission.Code)).Blockers);

        Assert.Equal(HttpStatusCode.Conflict, (await Batch("CORRECT", ids)).StatusCode); // already decided: change one by one
        Assert.Equal(2, (await Body(await DecideAsync(a.Owner, ids[0], "UNSURE", 1))).MyCurrentVersion);
    }
}

public class SourceReviewRuleTests
{
    [Fact]
    public void Effective_needs_one_agreed_definite_decision()
    {
        Assert.Null(ReviewCoverage.SourceEffective([]));
        Assert.Null(ReviewCoverage.SourceEffective([SourceVerdict.Unsure]));
        Assert.Null(ReviewCoverage.SourceEffective([SourceVerdict.Correct, SourceVerdict.Incorrect]));
        Assert.Equal(SourceVerdict.Correct, ReviewCoverage.SourceEffective([SourceVerdict.Correct, SourceVerdict.Correct]));
        Assert.Equal(SourceVerdict.Incorrect, ReviewCoverage.SourceEffective([SourceVerdict.Incorrect]));
    }

    [Fact]
    public void No_box_readiness_blocks_until_decided_and_a_missed_risk_is_disclosed()
    {
        static ReadinessCounts C(int notReviewed = 0, int unresolved = 0, int missed = 0) =>
            new(1, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, notReviewed, unresolved, missed);
        Assert.Equal(["NO_BOX_NOT_REVIEWED", "NO_BOX_UNRESOLVED"], ReportReadiness.Evaluate(C(1, 1)).Blockers.Select(b => b.Code));
        var (blockers, disclosures) = ReportReadiness.Evaluate(C(missed: 1));
        Assert.Empty(blockers);
        Assert.Equal(["NO_BOXES", "MISSED_RISK"], disclosures.Select(d => d.Code));
    }
}
