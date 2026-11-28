using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Media;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AeroGuard.Api.Tests;

/// <summary>Factory whose extraction engine is the SYNTHETIC test double (pipeline tests only).</summary>
public class SyntheticExtractionFactory : AeroGuardApiFactory
{
    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<IVideoFrameExtractor>(new SyntheticFrameExtractor(3)));
}

/// <summary>Small configured limits to test size enforcement without multi-megabyte uploads.</summary>
public class SmallLimitFactory : AeroGuardApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
    [
        new("Media:MaxImageBytes", "500"),
        new("Media:MaxVideoBytes", "2000"),
    ];
}

public abstract class MediaTestBase(AeroGuardApiFactory factory)
{
    protected readonly AeroGuardApiFactory Factory = factory;
    protected readonly HttpClient Client = factory.NewClient();

    protected async Task<Session> LoginAsync(TestUser user) => (await Session.LoginAsync(Client, user.PublicUid, user.Password)).Session!;

    protected async Task<HttpResponseMessage> SendAsync(Session s, HttpMethod method, string url, object? body = null) =>
        await Client.SendAsync(s.Request(method, url, body));

    protected async Task<HttpResponseMessage> UploadAsync(Session s, string flightCode, byte[] bytes, string fileName, string? key = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream"); // client type is ignored
        form.Add(file, "file", fileName);
        var request = s.Request(HttpMethod.Post, $"/api/v1/flights/{flightCode}/media");
        request.Content = form;
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        return await Client.SendAsync(request);
    }

    /// <summary>Owner (PHI unless stated) with an Active mission and one Planned flight.</summary>
    protected async Task<(Session Owner, TestUser OwnerUser, MissionDto Mission, FlightDto Flight)> ArrangeFlightAsync(string? unitCode = null, string role = RoleKeys.Phi)
    {
        await Factory.EnsureSeededAsync();
        var user = await Factory.CreateUserAsync(role, unitCode: unitCode ?? AeroGuardApiFactory.Unit);
        var owner = await LoginAsync(user);
        var created = await SendAsync(owner, HttpMethod.Post, "/api/v1/missions",
            new { name = AeroGuardApiFactory.UniqueName("Synthetic media mission"), locationName = "Synthetic ward", missionDate = AeroGuardApiFactory.FutureMissionDate });
        var mission = (await created.Content.ReadFromJsonAsync<MissionDto>())!;
        mission = (await (await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/transitions",
            new { targetState = "Active", expectedVersion = mission.Version })).Content.ReadFromJsonAsync<MissionDto>())!;
        var flight = (await (await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/flights", new { notes = "media" }))
            .Content.ReadFromJsonAsync<FlightDto>())!;
        return (owner, user, mission, flight);
    }

    protected async Task<(ExtractionOutcome, Guid?)> ProcessAsync(Guid mediaId)
    {
        using var scope = Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<FrameExtractionProcessor>().ProcessNextAsync(onlyMediaId: mediaId);
    }

    protected static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>BE-3 intake against real SQL Server + real private disk storage, with SYNTHETIC media.</summary>
public class MediaIntakeTests(AeroGuardApiFactory factory) : MediaTestBase(factory), IClassFixture<AeroGuardApiFactory>
{
    [Fact]
    public async Task Png_upload_is_detected_hashed_stored_and_served_back_identically_with_protective_headers()
    {
        var (owner, ownerUser, _, flight) = await ArrangeFlightAsync();
        var png = SyntheticMedia.Png(11);

        var response = await UploadAsync(owner, flight.Code, png, "../../windows/evil.png");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var media = (await response.Content.ReadFromJsonAsync<MediaDto>())!;
        Assert.Equal("Image", media.Kind);
        Assert.Equal("image/png", media.ContentType);
        Assert.Equal(Sha(png), media.Sha256);
        Assert.Equal(png.Length, media.SizeBytes);
        Assert.Equal("evil.png", media.OriginalFileName); // directories stripped; display only
        Assert.Equal("NotRequired", media.ProcessingState);
        Assert.Equal("USER_UPLOAD", media.EvidenceSource);
        Assert.Null(media.CapturedAtUtc);
        Assert.Equal(ownerUser.PublicUid, media.UploadedByPublicUid);
        Assert.DoesNotContain("originals/", await response.Content.ReadAsStringAsync()); // no storage keys/paths leak

        var content = await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{media.Id}/content");
        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.Equal(png, await content.Content.ReadAsByteArrayAsync());
        Assert.Equal("nosniff", content.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("no-store", content.Headers.CacheControl!.ToString());

        var list = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}/media")).Content.ReadFromJsonAsync<List<MediaDto>>();
        Assert.Single(list!, m => m.Id == media.Id && m.FlightCode == flight.Code);
    }

    [Fact]
    public async Task Jpeg_and_mp4_are_detected_from_bytes_not_from_the_file_name()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();

        var jpeg = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.JpegStructure(3), "photo.png")).Content.ReadFromJsonAsync<MediaDto>())!;
        var mp4 = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(), "clip.jpg")).Content.ReadFromJsonAsync<MediaDto>())!;
        var mov = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(brand: "qt  "), "clip.mov")).Content.ReadFromJsonAsync<MediaDto>())!;

        Assert.Equal(("Image", "image/jpeg"), (jpeg.Kind, jpeg.ContentType));
        Assert.Equal(("Video", "video/mp4", "Pending", 2000), (mp4.Kind, mp4.ContentType, mp4.ProcessingState, mp4.FrameIntervalMs!.Value));
        Assert.Equal("video/quicktime", mov.ContentType);
    }

    [Fact]
    public async Task Unsupported_corrupted_empty_and_missing_files_are_rejected_without_storing_anything()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var cases = new (byte[] Bytes, string Name, HttpStatusCode Status, string Code)[]
        {
            ("just some text, not media"u8.ToArray(), "notes.png", HttpStatusCode.UnsupportedMediaType, "MEDIA_UNSUPPORTED"),
            (SyntheticMedia.Png()[..^12], "cut.png", HttpStatusCode.UnprocessableEntity, "MEDIA_INVALID"),
            (SyntheticMedia.JpegStructure()[..^2], "cut.jpg", HttpStatusCode.UnprocessableEntity, "MEDIA_INVALID"),
            (SyntheticMedia.TruncatedMp4(), "cut.mp4", HttpStatusCode.UnprocessableEntity, "MEDIA_INVALID"),
            ([], "empty.png", HttpStatusCode.BadRequest, "VALIDATION_FAILED"),
        };
        foreach (var (bytes, name, status, code) in cases)
        {
            var response = await UploadAsync(owner, flight.Code, bytes, name);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, await AuthEndpointTests.CodeAsync(response));
        }

        var noFile = owner.Request(HttpMethod.Post, $"/api/v1/flights/{flight.Code}/media");
        noFile.Content = new MultipartFormDataContent { { new StringContent("x"), "notfile" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.SendAsync(noFile)).StatusCode);

        var list = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}/media")).Content.ReadFromJsonAsync<List<MediaDto>>();
        Assert.Empty(list!);
    }

    [Fact]
    public async Task Sphi_mission_owner_uploads_evidence_to_its_own_flight() // C-01
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync(role: RoleKeys.Sphi);

        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(owner, flight.Code, SyntheticMedia.Png(31), "sphi.png")).StatusCode);
        var list = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}/media")).Content.ReadFromJsonAsync<List<MediaDto>>();
        Assert.Single(list!);
    }

    [Fact]
    public async Task Media_is_isolated_by_unit_and_owner_and_closed_to_super_admin_and_anonymous()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var media = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Png(21), "a.png")).Content.ReadFromJsonAsync<MediaDto>())!;
        var otherUnit = await Factory.CreateUnitAsync();
        var foreignSphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: otherUnit));
        var peerPhi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi));
        var sameSphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        var sa = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));

        foreach (var outsider in new[] { foreignSphi, peerPhi })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(outsider, flight.Code, SyntheticMedia.Png(22), "x.png")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/flights/{flight.Code}/media")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/media/{media.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/media/{media.Id}/content")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/media/{media.Id}/frames")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(sameSphi, HttpMethod.Get, $"/api/v1/media/{media.Id}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(sa, HttpMethod.Get, $"/api/v1/media/{media.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync($"/api/v1/media/{media.Id}/content")).StatusCode);
    }

    [Fact]
    public async Task Uploads_respect_mission_and_flight_lifecycle()
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync();
        await Factory.SetFlightStateAsync(flight.Code, FlightState.Reviewed);
        var afterReview = await UploadAsync(owner, flight.Code, SyntheticMedia.Png(31), "late.png");
        Assert.Equal(HttpStatusCode.Conflict, afterReview.StatusCode);
        Assert.Equal("INVALID_STATE", await AuthEndpointTests.CodeAsync(afterReview));

        // OPS-G19 system-derived: the first accepted file moves Planned -> Uploaded.
        var (owner2, _, _, flight2) = await ArrangeFlightAsync();
        await UploadAsync(owner2, flight2.Code, SyntheticMedia.Png(32), "ok.png");
        var after = await (await SendAsync(owner2, HttpMethod.Get, $"/api/v1/flights/{flight2.Code}")).Content.ReadFromJsonAsync<FlightDto>();
        Assert.Equal("Uploaded", after!.State);
    }

    [Fact]
    public async Task Idempotent_retry_replays_and_identical_bytes_are_flagged_as_duplicate_candidates()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var png = SyntheticMedia.Png(41);
        var key = $"u-{Guid.NewGuid():N}";

        var first = await UploadAsync(owner, flight.Code, png, "a.png", key);
        var retry = await UploadAsync(owner, flight.Code, png, "a.png", key);
        var otherBytes = await UploadAsync(owner, flight.Code, SyntheticMedia.Png(42), "b.png", key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var firstId = (await first.Content.ReadFromJsonAsync<MediaDto>())!.Id;
        Assert.Equal(firstId, (await retry.Content.ReadFromJsonAsync<MediaDto>())!.Id);
        Assert.Equal("IDEMPOTENCY_CONFLICT", await AuthEndpointTests.CodeAsync(otherBytes));

        // D12: the same bytes uploaded again WITHOUT a key are accepted but marked as a duplicate candidate.
        var again = (await (await UploadAsync(owner, flight.Code, png, "a-copy.png")).Content.ReadFromJsonAsync<MediaDto>())!;
        Assert.NotEqual(firstId, again.Id);
        Assert.Equal(firstId, again.DuplicateOfMediaId);

        // Concurrent retries with one key store exactly one original.
        var raceKey = $"r-{Guid.NewGuid():N}";
        var race = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => UploadAsync(owner, flight.Code, SyntheticMedia.Png(43), "r.png", raceKey)));
        var ids = (await Task.WhenAll(race.Select(r => r.Content.ReadFromJsonAsync<MediaDto>()))).Select(m => m!.Id).Distinct().ToList();
        Assert.Single(ids);
    }

    [Fact]
    public async Task Parallel_uploads_of_different_files_are_all_stored_with_correct_hashes()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var files = Enumerable.Range(0, 6).Select(i => SyntheticMedia.Png((byte)(100 + i))).ToArray();

        var responses = await Task.WhenAll(files.Select((f, i) => UploadAsync(owner, flight.Code, f, $"p{i}.png")));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var media = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<MediaDto>()));
        Assert.Equal(files.Select(Sha).OrderBy(h => h), media.Select(m => m!.Sha256).OrderBy(h => h));
    }

    [Fact]
    public async Task Without_an_approved_engine_videos_are_blocked_and_no_frames_are_invented()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var video = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(seed: 7), "v.mp4")).Content.ReadFromJsonAsync<MediaDto>())!;

        var (outcome, _) = await ProcessAsync(video.Id);

        Assert.Equal(ExtractionOutcome.Blocked, outcome);
        var after = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{video.Id}")).Content.ReadFromJsonAsync<MediaDto>();
        Assert.Equal("Blocked", after!.ProcessingState);
        Assert.StartsWith("FRAME_EXTRACTOR_UNAVAILABLE", after.ProcessingError);
        Assert.Equal(0, after.FrameCount);
    }

    [Fact]
    public async Task Database_keeps_accepted_originals_immutable()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var media = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Png(51), "i.png")).Content.ReadFromJsonAsync<MediaDto>())!;
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();

        var rehash = await Assert.ThrowsAnyAsync<Exception>(() =>
            db.Database.ExecuteSqlAsync($"UPDATE dbo.MediaAssets SET SizeBytes = SizeBytes + 1 WHERE Id = {media.Id}"));
        Assert.Contains("immutable", rehash.Message, StringComparison.OrdinalIgnoreCase);
        var delete = await Assert.ThrowsAnyAsync<Exception>(() =>
            db.Database.ExecuteSqlAsync($"DELETE FROM dbo.MediaAssets WHERE Id = {media.Id}"));
        Assert.Contains("cannot be deleted", delete.Message, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Frame pipeline with the SYNTHETIC extractor double: timestamps, hashing, retry safety.</summary>
public class FramePipelineTests(SyntheticExtractionFactory factory) : MediaTestBase(factory), IClassFixture<SyntheticExtractionFactory>
{
    [Fact]
    public async Task Extracted_frames_keep_video_relative_timestamps_hashes_and_are_not_duplicated_on_retry()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var video = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(seed: 9), "v.mp4")).Content.ReadFromJsonAsync<MediaDto>())!;

        Assert.Equal(ExtractionOutcome.Completed, (await ProcessAsync(video.Id)).Item1);
        Assert.Equal(ExtractionOutcome.NothingToDo, (await ProcessAsync(video.Id)).Item1); // completed work is never re-claimed

        var frames = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{video.Id}/frames")).Content.ReadFromJsonAsync<List<FrameDto>>())!;
        Assert.Equal([0, 1, 2], frames.Select(f => f.FrameIndex));
        Assert.Equal([0L, 2000L, 4000L], frames.Select(f => f.TimestampMs));
        foreach (var frame in frames)
        {
            var bytes = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/frames/{frame.Id}/content")).Content.ReadAsByteArrayAsync();
            Assert.Equal(frame.Sha256, Sha(bytes));
        }

        var again = await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{video.Id}/extract-frames");
        Assert.Equal("INVALID_STATE", await AuthEndpointTests.CodeAsync(again));
    }

    [Fact]
    public async Task Blocked_video_can_be_requeued_and_completes_once()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var video = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(seed: 13), "v.mp4")).Content.ReadFromJsonAsync<MediaDto>())!;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            await db.MediaAssets.Where(a => a.Id == video.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.ProcessingState, MediaProcessingState.Blocked));
        }

        var requeue = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{video.Id}/extract-frames")));
        Assert.All(requeue, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => ProcessAsync(video.Id)));
        Assert.Single(outcomes, o => o.Item1 == ExtractionOutcome.Completed); // lease: exactly one worker processes it
        var media = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{video.Id}")).Content.ReadFromJsonAsync<MediaDto>();
        Assert.Equal(("Completed", 3), (media!.ProcessingState, media.FrameCount));
    }
}

public class MediaSizeLimitTests(SmallLimitFactory factory) : MediaTestBase(factory), IClassFixture<SmallLimitFactory>
{
    [Fact]
    public async Task Oversized_images_and_videos_are_rejected_with_413()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();

        var bigImage = await UploadAsync(owner, flight.Code, [.. SyntheticMedia.JpegStructure()[..^2], .. new byte[600], 0xFF, 0xD9], "big.jpg");
        var bigVideo = await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(payloadBytes: 3000), "big.mp4");
        var smallVideo = await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(payloadBytes: 800), "ok.mp4");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigImage.StatusCode);
        Assert.Equal("MEDIA_TOO_LARGE", await AuthEndpointTests.CodeAsync(bigImage));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigVideo.StatusCode);
        Assert.Equal(HttpStatusCode.Created, smallVideo.StatusCode); // 800 B video > image limit, within video limit
    }
}

public class MediaUnitTests
{
    [Fact]
    public void Inspector_detects_by_magic_bytes()
    {
        Assert.Equal(MediaInspector.Png, MediaInspector.Detect(SyntheticMedia.Png()));
        Assert.Equal(MediaInspector.Jpeg, MediaInspector.Detect(SyntheticMedia.JpegStructure()));
        Assert.Equal(MediaInspector.Mp4, MediaInspector.Detect(SyntheticMedia.Mp4Structure()));
        Assert.Equal(MediaInspector.Mov, MediaInspector.Detect(SyntheticMedia.Mp4Structure(brand: "qt  ")));
        Assert.Null(MediaInspector.Detect("GIF89a....."u8));
    }

    [Fact]
    public void Ffmpeg_showinfo_timestamps_are_parsed_in_order_as_milliseconds()
    {
        string[] stderr =
        [
            "Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'x.mp4':",
            "[Parsed_showinfo_1 @ 000001] n:   0 pts:      0 pts_time:0       duration:512",
            "[Parsed_showinfo_1 @ 000001] n:   1 pts: 640000 pts_time:5.005   duration:512",
            "[Parsed_showinfo_1 @ 000001] n:   2 pts:1280512 pts_time:10.0104 duration:512",
            "frame=    3 fps=0.0 q=-0.0 Lsize=N/A time=00:00:10.01",
        ];
        Assert.Equal([0L, 5005L, 10010L], FfmpegShowInfo.ParseTimestampsMs(stderr));
    }

    [Theory]
    [InlineData("../../etc/passwd", ".png", "passwd")]
    [InlineData(@"C:\temp\drone.jpg", ".jpg", "drone.jpg")]
    [InlineData("", ".png", "upload.png")]
    [InlineData("..", ".mp4", "upload.mp4")]
    public void File_names_are_display_only_and_cannot_traverse(string input, string ext, string expected) =>
        Assert.Equal(expected, MediaService.SafeFileName(input, ext));
}
