using System.Net;
using System.Net.Http.Json;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Reports;
using AeroGuard.Business.Review;
using AeroGuard.Models.Enums;

namespace AeroGuard.Api.Tests;

/// <summary>D34 (Abi, 26 Nov): a 0.25 review threshold for controlled tests/demos only, set by configuration.</summary>
public class ThresholdAiFactory : ScriptedAiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        base.ExtraSettings.Append(new("AiInference:ReviewConfidenceThreshold", "0.25"));
}

/// <summary>
/// With the test/demo threshold, raw boxes below it stay stored and listed (flagged) but are not findings: readiness, review
/// and FINAL ignore them, an image whose boxes are all below it needs the C-04 4.1 no-box decision, and every report says so.
/// SYNTHETIC scripted double: 70-px-wide images get one 0.10 box, others a 0.90 and a 0.10 box.
/// </summary>
public class ReviewThresholdTests : AnalysisTestBase, IClassFixture<ThresholdAiFactory>
{
    public ReviewThresholdTests(ThresholdAiFactory factory) : base(factory)
    {
        factory.Adapter.Provenance = InferenceProvenance.Real;
        factory.Adapter.Behavior = r => Task.FromResult(new InferenceResult(r.ImageWidth == 70
            ? [new InferenceDetection(0, 0, "fixture-class", 0.10, 1, 1, 9, 9)]
            : [new InferenceDetection(0, 0, "fixture-class", 0.90, 1, 1, 9, 9), new InferenceDetection(1, 0, "fixture-class", 0.10, 20, 20, 29, 29)], null, null));
    }

    [Fact]
    public async Task Boxes_below_the_test_threshold_are_kept_but_are_not_findings_and_the_report_discloses_them()
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 71, 80, 50);
        await UploadPngAsync(owner, flight.Code, 72, 70, 50);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);

        var raw = await DetectionsAsync(owner, job.Id);
        Assert.Equal(3, raw.Count); // nothing is dropped from storage or from the raw list
        Assert.Equal([false, true, true], raw.OrderByDescending(d => d.Confidence).Select(d => d.BelowReviewThreshold));

        var url = $"/api/v1/missions/{mission.Code}/reports/readiness";
        var before = (await (await SendAsync(owner, HttpMethod.Get, url)).Content.ReadFromJsonAsync<ReportReadinessDto>())!;
        Assert.Equal((1, 1, 2, 0.25), (before.Counts.Detections, before.Counts.DetectionsNotReviewed, before.Counts.BelowReviewThreshold, before.Counts.ReviewThreshold));
        Assert.Equal(["NOT_REVIEWED", "NO_BOX_NOT_REVIEWED"], before.Blockers.Select(b => b.Code));
        Assert.Contains(before.Disclosures, d => d.Code == "REVIEW_THRESHOLD" && d.Text.Contains("2 raw AI box(es)"));

        var finding = raw.Single(d => !d.BelowReviewThreshold);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/detections/{finding.Id}/reviews", new { verdict = "CORRECT", expectedVersion = 0 })).StatusCode);
        var noBox = Assert.Single((await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/ai-jobs/{job.Id}/source-reviews")).Content.ReadFromJsonAsync<List<SourceReviewsDto>>())!);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/analysis-attempts/{noBox.AttemptId}/source-reviews", new { verdict = "CORRECT", expectedVersion = 0 })).StatusCode);

        var after = (await (await SendAsync(owner, HttpMethod.Get, url)).Content.ReadFromJsonAsync<ReportReadinessDto>())!;
        Assert.Empty(after.Blockers);
        Assert.Equal(FlightState.Reviewed, WithDb(db => db.Flights.Single(f => f.Code == flight.Code).State));
        Assert.Equal(3, WithDb(db => db.Detections.Count(d => raw.Select(r => r.Id).Contains(d.Id)))); // raw rows unchanged
    }
}

public class ReviewThresholdRuleTests
{
    [Fact]
    public void Without_a_threshold_nothing_is_disclosed_and_with_one_it_always_is()
    {
        static ReadinessCounts C(double? t, int below) => new(1, 0, 1, 1, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 0, BelowReviewThreshold: below, ReviewThreshold: t);
        Assert.DoesNotContain(ReportReadiness.Evaluate(C(null, 0)).Disclosures, d => d.Code == "REVIEW_THRESHOLD");
        Assert.Contains(ReportReadiness.Evaluate(C(0.25, 0)).Disclosures, d => d.Code == "REVIEW_THRESHOLD" && d.Text.Contains("0.25"));
    }
}
