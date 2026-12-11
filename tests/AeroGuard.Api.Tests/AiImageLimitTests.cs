using System.Net;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Analysis;
using AeroGuard.Models.Enums;

namespace AeroGuard.Api.Tests;

/// <summary>AG-TL-AI-INTEGRATION-20261211-01 option (a): the AI service limits (Exp10 MAX_BYTES 12 MiB, MAX_PIXELS 16,000,000).</summary>
public class AiImageLimitRuleTests
{
    [Fact]
    public void The_rule_matches_the_ai_service_contract_exactly()
    {
        Assert.Equal(12 * 1024 * 1024, AnalysisRules.AiMaxImageBytes);
        Assert.Null(AnalysisRules.AiImageLimitError(12 * 1024 * 1024, 4000, 4000));      // both limits inclusive
        Assert.Contains("12 MiB", AnalysisRules.AiImageLimitError(12 * 1024 * 1024 + 1, 10, 10));
        Assert.Contains("16 megapixels", AnalysisRules.AiImageLimitError(1000, 4001, 4000));
        Assert.Null(AnalysisRules.AiImageLimitError(1000, 8000, 2000));
    }
}

/// <summary>Uploads over 12 MiB or 16 MP are refused before any AI scheduling, with a clear message; nothing is stored.</summary>
public class AiImageUploadLimitTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    [Fact]
    public async Task Oversized_images_are_rejected_at_upload_with_a_clear_message()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();

        var big = new byte[12 * 1024 * 1024 + 1];
        SyntheticMedia.Png().AsSpan(0, 8).CopyTo(big);
        var tooBig = await UploadAsync(owner, flight.Code, big, "big.png");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooBig.StatusCode);
        Assert.Contains("12 MiB", await tooBig.Content.ReadAsStringAsync());

        var wide = await UploadAsync(owner, flight.Code, SyntheticMedia.Png(3, 4001, 4000), "wide.png");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, wide.StatusCode);
        Assert.Contains("4001x4000", await wide.Content.ReadAsStringAsync());
        Assert.Contains("16 megapixels", await wide.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(owner, flight.Code, SyntheticMedia.Png(4, 64, 48), "ok.png")).StatusCode);
        Assert.Equal(1, WithDb(db => db.MediaAssets.Count(m => db.Flights.Any(f => f.Id == m.FlightId && f.Code == flight.Code))));
    }
}

/// <summary>An image stored before the alignment (simulated by a higher upload limit) is never sent to the AI service.</summary>
public class LegacyLargeImageAiFactory : ScriptedAiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        base.ExtraSettings.Append(new("Media:MaxImagePixels", "20000000"));
}

public class AiImageLegacyLimitTests(LegacyLargeImageAiFactory factory) : AnalysisTestBase(factory), IClassFixture<LegacyLargeImageAiFactory>
{
    [Fact]
    public async Task A_stored_image_over_16_megapixels_fails_clearly_without_calling_the_ai_service()
    {
        var calls = 0;
        factory.Adapter.Behavior = _ => { Interlocked.Increment(ref calls); return Task.FromResult(new InferenceResult([], null, null)); };
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var media = await UploadPngAsync(owner, flight.Code, 5, 4001, 4000);
        var sha = WithDb(db => db.MediaAssets.Where(m => m.Id == media.Id).Select(m => m.Sha256).Single());

        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);

        var attempt = WithDb(db => db.AnalysisAttempts.Single(a => a.JobId == job.Id));
        Assert.Equal((AnalysisAttemptState.Failed, "IMAGE_EXCEEDS_AI_LIMIT"), (attempt.State, attempt.FailureCode));
        Assert.Contains("16 megapixels", attempt.FailureDetail);
        Assert.Equal(0, calls);
        Assert.Equal("Failed", (await GetJobAsync(owner, job.Id)).State, ignoreCase: true);
        Assert.Equal(sha, WithDb(db => db.MediaAssets.Where(m => m.Id == media.Id).Select(m => m.Sha256).Single())); // original untouched
    }
}
