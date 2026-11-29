using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using AeroGuard.Api.Controllers;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;

namespace AeroGuard.Api.Tests;

/// <summary>Video analysis: runs per video and token-authorized playback. SYNTHETIC media, MOCK engine.</summary>
public class VideoAnalysisTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    private async Task<(MediaDto Video, List<FrameDto> Frames)> VideoWithFramesAsync(Session s, string flightCode, byte seed)
    {
        var video = (await (await UploadAsync(s, flightCode, SyntheticMedia.Mp4Structure(seed: seed), $"v{seed}.mp4")).Content.ReadFromJsonAsync<MediaDto>())!;
        await ProcessAsync(video.Id);
        var frames = (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/media/{video.Id}/frames")).Content.ReadFromJsonAsync<List<FrameDto>>())!;
        return (video, frames);
    }

    [Fact]
    public async Task Runs_are_listed_per_video_and_hidden_from_other_PHIs()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var (a, aFrames) = await VideoWithFramesAsync(owner, flight.Code, 21);
        var (b, _) = await VideoWithFramesAsync(owner, flight.Code, 22);
        Assert.Equal(2, aFrames.Count);

        var job = await CreateJobAsync(owner, flight.Code, new { selectionMode = "SELECTED", frameIds = aFrames.Select(f => f.Id) });
        await DrainAsync(job.Id);

        var forA = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{a.Id}/ai-jobs")).Content.ReadFromJsonAsync<List<AnalysisJobDto>>())!;
        var forB = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{b.Id}/ai-jobs")).Content.ReadFromJsonAsync<List<AnalysisJobDto>>())!;
        Assert.Equal([job.Id], forA.Select(j => j.Id));
        Assert.Equal("Complete", forA[0].State);
        Assert.Empty(forB);

        // Detections point back to frames, so the UI can place them on the video timeline.
        var detections = await DetectionsAsync(owner, job.Id);
        Assert.All(detections, d => Assert.Contains(d.SourceFrameId!.Value, aFrames.Select(f => f.Id)));
        Assert.All(detections, d => Assert.Equal("MOCK", d.Provenance));

        var other = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(other, HttpMethod.Get, $"/api/v1/media/{a.Id}/ai-jobs")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{Guid.NewGuid()}/ai-jobs")).StatusCode);
    }

    [Fact]
    public async Task Playback_token_streams_the_original_with_ranges_and_is_bound_to_media_and_session()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var bytes = SyntheticMedia.Mp4Structure(seed: 31);
        var video = (await (await UploadAsync(owner, flight.Code, bytes, "p.mp4")).Content.ReadFromJsonAsync<MediaDto>())!;
        var image = await UploadPngAsync(owner, flight.Code, 32);

        var issued = await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{video.Id}/playback-url");
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var playback = (await issued.Content.ReadFromJsonAsync<PlaybackUrlDto>())!;
        Assert.True(playback.ExpiresAtUtc > DateTime.UtcNow);

        // No Bearer header: the token alone authorizes, exactly as a <video src> request would.
        var anonymous = Factory.NewClient();
        var full = await anonymous.GetAsync(playback.Url);
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        Assert.Equal(bytes, await full.Content.ReadAsByteArrayAsync());
        Assert.Equal("video/mp4", full.Content.Headers.ContentType!.MediaType);
        Assert.Contains("no-store", full.Headers.CacheControl!.ToString());

        var ranged = new HttpRequestMessage(HttpMethod.Get, playback.Url);
        ranged.Headers.Range = new RangeHeaderValue(0, 9);
        var part = await anonymous.SendAsync(ranged);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(bytes[..10], await part.Content.ReadAsByteArrayAsync());

        // Bound to the media item: the same token cannot open another file.
        var token = playback.Url[(playback.Url.IndexOf("token=", StringComparison.Ordinal) + 6)..];
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/media/{image.Id}/stream?token={token}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/media/{video.Id}/stream?token=forged")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/media/{video.Id}/stream")).StatusCode);

        // Another PHI cannot even obtain a token.
        var other = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(other, HttpMethod.Post, $"/api/v1/media/{video.Id}/playback-url")).StatusCode);

        // Logout ends playback at once, not when the token expires.
        var logout = await Client.SendAsync(owner.Request(HttpMethod.Post, "/api/v1/auth/logout", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(playback.Url)).StatusCode);
    }
}

/// <summary>REAL FastAPI adapter against a scripted HTTP handler (no network). Wire shape is the PROPOSED contract.</summary>
public class FastApiInferenceAdapterTests
{
    private static readonly FastApiInferenceOptions Options = new() { BaseUrl = "http://ai.test", ApiKey = "test-key" };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return await respond(request);
        }
    }

    private static (FastApiInferenceAdapter, Handler) Adapter(HttpStatusCode status, string json) =>
        Adapter(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") }));

    private static (FastApiInferenceAdapter, Handler) Adapter(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond, FastApiInferenceOptions? options = null)
    {
        var handler = new Handler(respond);
        return (new FastApiInferenceAdapter(new HttpClient(handler) { BaseAddress = new Uri(Options.BaseUrl) }, options ?? Options), handler);
    }

    // Exp05 identity as in Kayal's Step188 package (model_info.json); the reference responses carry both hashes.
    private const string Exp05 = "d9502908fd0eb73a61286692666dc04293c5802fbe9ed864485938d380ede390";
    private const string ClassMap = "b7443b823eed259ac2d9cdebe327fb63bd1601a599b092d99669c079c482887b";

    private static Func<HttpRequestMessage, Task<HttpResponseMessage>> Reply(InferenceRequest r, string checkpoint) => _ =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""
            { "requestId": "{{r.AnalysisAttemptId}}", "model": { "name": "aeroguard-exp05-personal", "version": "exp05-test",
              "checkpointSha256": "{{checkpoint}}", "classMapSha256": "{{ClassMap}}" }, "detections": [] }
            """, Encoding.UTF8, "application/json") });

    [Fact]
    public async Task The_reported_checkpoint_and_class_map_hashes_are_kept_and_a_pinned_checkpoint_refuses_any_other_model()
    {
        var r = Request();
        var (plain, _) = Adapter(Reply(r, Exp05.ToUpperInvariant()));
        var result = await plain.InferAsync(r, CancellationToken.None);
        Assert.Equal((Exp05, ClassMap), (result.CheckpointSha256, result.ClassMapSha256)); // stored lower-case

        var pinned = new FastApiInferenceOptions { BaseUrl = Options.BaseUrl, ApiKey = Options.ApiKey, ExpectedCheckpointSha256 = Exp05 };
        Assert.Equal(Exp05, (await Adapter(Reply(r, Exp05), pinned).Item1.InferAsync(r, CancellationToken.None)).CheckpointSha256);
        var other = await Assert.ThrowsAsync<PermanentInferenceException>(() => Adapter(Reply(r, new string('a', 64)), pinned).Item1.InferAsync(r, CancellationToken.None));
        Assert.Contains("MODEL_CHECKPOINT_MISMATCH", other.Message);
        await Assert.ThrowsAsync<PermanentInferenceException>(() => Adapter(Reply(r, "not-a-hash"), null).Item1.InferAsync(r, CancellationToken.None));
    }

    private static InferenceRequest Request(Guid? id = null) =>
        new(id ?? Guid.NewGuid(), SyntheticMedia.Png(1, 64, 48), "image/png", 64, 48);

    [Fact]
    public async Task Success_maps_detections_and_model_and_sends_key_image_and_request_id()
    {
        var request = Request();
        var (adapter, handler) = Adapter(HttpStatusCode.OK, $$"""
            { "requestId": "{{request.AnalysisAttemptId}}", "model": { "name": "aeroguard-yolo11", "version": "1.0.0" },
              "detections": [ { "index": 0, "classId": 2, "className": "standing_water", "confidence": 0.81,
                                "xMin": 1.5, "yMin": 2, "xMax": 30, "yMax": 40.25 } ] }
            """);

        var result = await adapter.InferAsync(request, CancellationToken.None);

        Assert.Equal(InferenceProvenance.Real, adapter.Provenance);
        Assert.Equal(("aeroguard-yolo11", "1.0.0"), (result.ModelName, result.ModelVersion));
        var d = Assert.Single(result.Detections);
        Assert.Equal((0, 2, "standing_water", 0.81, 1.5, 2.0, 30.0, 40.25), (d.LocalIndex, d.ClassId, d.ClassName, d.Confidence, d.XMin, d.YMin, d.XMax, d.YMax));
        Assert.Equal("/v1/infer", handler.Last!.RequestUri!.AbsolutePath);
        Assert.Equal("Bearer test-key", handler.Last.Headers.GetValues("Authorization").Single()); // Kayal: Bearer API key
        Assert.Contains("name=image", handler.Body);
        Assert.Contains(request.AnalysisAttemptId.ToString(), handler.Body);
    }

    [Fact]
    public async Task A_custom_header_without_a_scheme_sends_the_raw_key()
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "detections": [] }""", Encoding.UTF8, "application/json") }));
        var adapter = new FastApiInferenceAdapter(new HttpClient(handler) { BaseAddress = new Uri("http://ai.test") },
            new FastApiInferenceOptions { BaseUrl = "http://ai.test", ApiKey = "k1", ApiKeyHeader = "X-Api-Key", ApiKeyScheme = "" });
        await adapter.InferAsync(Request(), CancellationToken.None);
        Assert.Equal("k1", handler.Last!.Headers.GetValues("X-Api-Key").Single());
        Assert.False(handler.Last.Headers.Contains("Authorization"));
    }

    [Fact]
    public async Task Empty_detections_is_a_valid_result()
    {
        var (adapter, _) = Adapter(HttpStatusCode.OK, """{ "detections": [] }""");
        Assert.Empty((await adapter.InferAsync(Request(), CancellationToken.None)).Detections);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task Busy_service_is_transient_so_the_worker_redelivers(HttpStatusCode status)
    {
        var (adapter, _) = Adapter(status, "{}");
        await Assert.ThrowsAsync<TransientInferenceException>(() => adapter.InferAsync(Request(), CancellationToken.None));
    }

    [Fact]
    public async Task Unreachable_service_is_transient()
    {
        var (adapter, _) = Adapter(_ => throw new HttpRequestException("connection refused"));
        await Assert.ThrowsAsync<TransientInferenceException>(() => adapter.InferAsync(Request(), CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{ "code": "IMAGE_UNREADABLE", "detail": "secret path C:\\x" }""", "IMAGE_UNREADABLE")]
    [InlineData(HttpStatusCode.Unauthorized, "not json", "401")]
    [InlineData(HttpStatusCode.OK, "not json", "malformed")]
    [InlineData(HttpStatusCode.OK, """{ "model": {} }""", "no detections")]
    public async Task Refusals_and_bad_bodies_fail_the_attempt_without_leaking_detail(HttpStatusCode status, string body, string expected)
    {
        var (adapter, _) = Adapter(status, body);
        var ex = await Assert.ThrowsAsync<PermanentInferenceException>(() => adapter.InferAsync(Request(), CancellationToken.None));
        Assert.Contains(expected, ex.Message);
        Assert.DoesNotContain("secret", ex.Message);
    }

    [Fact]
    public async Task Size_differing_from_the_stored_file_is_refused_as_a_rotated_or_resized_grid()
    {
        var (adapter, _) = Adapter(HttpStatusCode.OK, """{ "image": { "width": 48, "height": 64 }, "detections": [] }""");
        var ex = await Assert.ThrowsAsync<PermanentInferenceException>(() => adapter.InferAsync(Request(), CancellationToken.None));
        Assert.Contains("48x64", ex.Message);

        var (same, _) = Adapter(HttpStatusCode.OK, """{ "image": { "width": 64, "height": 48 }, "detections": [] }""");
        Assert.Empty((await same.InferAsync(Request(), CancellationToken.None)).Detections);
    }

    [Fact]
    public async Task Answer_for_another_request_id_is_refused()
    {
        var (adapter, _) = Adapter(HttpStatusCode.OK, $$"""{ "requestId": "{{Guid.NewGuid()}}", "detections": [] }""");
        var ex = await Assert.ThrowsAsync<PermanentInferenceException>(() => adapter.InferAsync(Request(), CancellationToken.None));
        Assert.Contains("different requestId", ex.Message);
    }
}
