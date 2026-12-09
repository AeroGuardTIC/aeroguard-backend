using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Api.Workers;
using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.Models.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace AeroGuard.Api.Tests;

public sealed class FfmpegIntegrationFactAttribute : FactAttribute
{
    public FfmpegIntegrationFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AEROGUARD_FFMPEG_TEST_CLIP")) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AEROGUARD_TEST_DATABASE")))
            Skip = "Opt in with a synthetic six-second clip, the approved FFmpeg binary and a new ISO-1 catalog.";
    }
}

public sealed class FfmpegIntegrationFactory : AeroGuardApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        [new("AiInference:Mode", "Mock"), new("Email:Mode", "Disabled")];
}

public sealed class FfmpegIntegrationTests(FfmpegIntegrationFactory factory, ITestOutputHelper output)
    : AnalysisTestBase(factory), IClassFixture<FfmpegIntegrationFactory>
{
    [FfmpegIntegrationFact]
    public async Task Approved_ffmpeg_extracts_frames_from_uploaded_mp4_and_exposes_them_to_analysis_and_review()
    {
        var clip = Environment.GetEnvironmentVariable("AEROGUARD_FFMPEG_TEST_CLIP");
        var executable = Environment.GetEnvironmentVariable("FrameExtraction__FfmpegPath");
        Assert.True(File.Exists(clip) && File.Exists(executable), "Supply the synthetic clip and approved FFmpeg executable.");
        var extractor = Assert.IsType<FfmpegFrameExtractor>(Factory.Services.GetRequiredService<IVideoFrameExtractor>());
        Assert.True(extractor.IsAvailable);
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var original = await File.ReadAllBytesAsync(clip!);
        using var upload = await UploadAsync(owner, flight.Code, original, "synthetic-6-second-clip.mp4");
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var video = (await upload.Content.ReadFromJsonAsync<MediaDto>())!;
        Assert.Equal(("Video", "video/mp4", "Pending", (int?)2000), (video.Kind, video.ContentType, video.ProcessingState, video.FrameIntervalMs));
        Assert.Equal(Sha(original), video.Sha256);
        Assert.Empty(WithDb(db => db.AiJobs.ToArray()));
        output.WriteLine("Upload HTTP 201. Original SHA-256 matches. Extraction queued. No automatic AI job.");

        // The fixture suppresses hosted workers globally. Start only the production frame worker on this isolated catalog.
        var workerConfig = new ConfigurationBuilder().AddInMemoryCollection(
            [new("FrameExtraction:WorkerEnabled", "true")]).Build();
        using var worker = new FrameExtractionWorker(Factory.Services.GetRequiredService<IServiceScopeFactory>(), workerConfig,
            Factory.Services.GetRequiredService<ILogger<FrameExtractionWorker>>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await worker.StartAsync(timeout.Token);
        try
        {
            while (WithDb(db => db.MediaAssets.Single(m => m.Id == video.Id).ProcessingState) is
                MediaProcessingState.Pending or MediaProcessingState.Processing)
                await Task.Delay(250, timeout.Token);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var storedVideo = WithDb(db => db.MediaAssets.Single(m => m.Id == video.Id));
        Assert.True(storedVideo.ProcessingState == MediaProcessingState.Completed, $"Extraction state {storedVideo.ProcessingState}: {storedVideo.ProcessingError}");
        var storage = Factory.Services.GetRequiredService<IMediaStorage>();
        Assert.Equal(original, await File.ReadAllBytesAsync(storage.GetLocalPath(storedVideo.StorageKey)));
        var storedFrames = WithDb(db => db.VideoFrames.Where(f => f.MediaAssetId == video.Id).OrderBy(f => f.FrameIndex).ToArray());
        using var list = await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{video.Id}/frames");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var frames = (await list.Content.ReadFromJsonAsync<FrameDto[]>())!;
        Assert.Equal(new long[] { 0, 2000, 4000 }, frames.Select(f => f.TimestampMs));
        Assert.Equal(new[] { 0, 1, 2 }, frames.Select(f => f.FrameIndex));
        Assert.Equal(storedFrames.Select(f => f.Id), frames.Select(f => f.Id));
        Assert.Equal(3, frames.Select(f => f.Sha256).Distinct().Count());
        foreach (var (frame, stored) in frames.Zip(storedFrames))
        {
            var file = storage.GetLocalPath(stored.StorageKey);
            Assert.StartsWith(TestEnvironment.MediaRoot + Path.DirectorySeparatorChar, file, StringComparison.OrdinalIgnoreCase);
            using var result = await SendAsync(owner, HttpMethod.Get, $"/api/v1/frames/{frame.Id}/content");
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("image/png", result.Content.Headers.ContentType?.MediaType);
            var bytes = await result.Content.ReadAsByteArrayAsync();
            Assert.Equal(await File.ReadAllBytesAsync(file), bytes);
            Assert.Equal((frame.SizeBytes, frame.Sha256), ((long)bytes.Length, Sha(bytes)));
            Assert.Equal((stored.SizeBytes, Convert.ToHexStringLower(stored.Sha256), stored.TimestampMs), (frame.SizeBytes, frame.Sha256, frame.TimestampMs));
            Assert.Equal(320, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)));
            Assert.Equal(180, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
            var decode = new ProcessStartInfo(executable!) { UseShellExecute = false, RedirectStandardError = true };
            foreach (var arg in new[] { "-nostdin", "-v", "error", "-i", file, "-f", "null", "-" }) decode.ArgumentList.Add(arg);
            using var process = Process.Start(decode)!;
            var error = await process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(error);
        }
        output.WriteLine("3 distinct 320x180 PNGs decoded. API, SQL metadata and stored bytes match at 0/2000/4000 ms.");

        var job = await CreateJobAsync(owner, flight.Code, new { selectionMode = "SELECTED", frameIds = frames.Select(f => f.Id) });
        Assert.Equal(frames.Select(f => f.Id).Order(), job.Items!.Select(i => i.FrameId!.Value).Order());
        Assert.Equal(3, (await DrainAsync(job.Id)).Count);
        Assert.Equal("Complete", (await GetJobAsync(owner, job.Id)).State);
        var detections = await DetectionsAsync(owner, job.Id);
        Assert.NotEmpty(detections);
        Assert.All(detections, d =>
        {
            Assert.Equal("MOCK", d.Provenance);
            Assert.Contains(d.SourceFrameId!.Value, frames.Select(f => f.Id));
        });
        using var review = await SendAsync(owner, HttpMethod.Post, $"/api/v1/detections/{detections[0].Id}/reviews",
            new { verdict = "CORRECT", comment = "Synthetic plumbing check", expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        output.WriteLine("All three frames passed AI-job selection and processing with MOCK provenance. Human Review saved one verdict.");
    }
}
