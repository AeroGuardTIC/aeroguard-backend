using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>MOCK engine (Development only) plus the synthetic frame extractor so frames can be selected.</summary>
public class MockAiFactory : AeroGuardApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings => [new("AiInference:Mode", "Mock")];

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<IVideoFrameExtractor>(new SyntheticFrameExtractor(2)));
}

/// <summary>SYNTHETIC scripted engine double: each test sets Behavior to simulate engine output or failure.</summary>
public class ScriptedAiFactory : AeroGuardApiFactory
{
    public ScriptedInferenceAdapter Adapter { get; } = new();

    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        [new("AiInference:RetryDelaySeconds", "0"), new("AiInference:MaxDeliveries", "3")];

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<IAiInferenceAdapter>(Adapter));
}

public class ScriptedInferenceAdapter : IAiInferenceAdapter
{
    public Func<InferenceRequest, Task<InferenceResult>> Behavior { get; set; } = _ => Task.FromResult(new InferenceResult([], null, null));
    public string EngineName => "scripted-test-double";
    public InferenceProvenance Provenance { get; set; } = InferenceProvenance.Mock;   // Real only to exercise FINAL gating; still a synthetic double
    public bool IsAvailable => true;
    public Task<InferenceResult> InferAsync(InferenceRequest request, CancellationToken ct) => Behavior(request);
}

public abstract class AnalysisTestBase(AeroGuardApiFactory factory) : MediaTestBase(factory)
{
    protected async Task<MediaDto> UploadPngAsync(Session s, string flightCode, byte seed, int width = 64, int height = 48) =>
        (await (await UploadAsync(s, flightCode, SyntheticMedia.Png(seed, width, height), $"img{seed}.png")).Content.ReadFromJsonAsync<MediaDto>())!;

    protected async Task<HttpResponseMessage> RunAiAsync(Session s, string flightCode, object body, string? key = null)
    {
        var request = s.Request(HttpMethod.Post, $"/api/v1/flights/{flightCode}/ai-jobs", body);
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        return await Client.SendAsync(request);
    }

    protected async Task<AnalysisJobDto> CreateJobAsync(Session s, string flightCode, object body)
    {
        var response = await RunAiAsync(s, flightCode, body);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AnalysisJobDto>())!;
    }

    protected async Task<AnalysisJobDto> GetJobAsync(Session s, Guid jobId) =>
        (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/ai-jobs/{jobId}")).Content.ReadFromJsonAsync<AnalysisJobDto>())!;

    protected async Task<List<DetectionDto>> DetectionsAsync(Session s, Guid jobId) =>
        (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/ai-jobs/{jobId}/detections")).Content.ReadFromJsonAsync<List<DetectionDto>>())!;

    protected async Task<AnalysisOutcome> ProcessOnceAsync(Guid jobId)
    {
        using var scope = Factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<AnalysisProcessor>().ProcessNextAsync(onlyJobId: jobId)).Outcome;
    }

    /// <summary>
    /// Processes the job until nothing of it is claimable. N-9 (Abi 26 Nov, test-only): the claim uses READPAST, so while another
    /// test class's processor holds a lock on a row it is scanning, a claimable attempt of THIS job can be skipped and
    /// NothingToDo comes back early. Retry briefly while the job still has a claimable or in-flight attempt.
    /// </summary>
    protected async Task<List<AnalysisOutcome>> DrainAsync(Guid jobId)
    {
        var outcomes = new List<AnalysisOutcome>();
        for (var idle = 0; idle < 40;)
        {
            var o = await ProcessOnceAsync(jobId);
            if (o != AnalysisOutcome.NothingToDo) { outcomes.Add(o); idle = 0; continue; }
            var now = DateTime.UtcNow;
            var pending = WithDb(db => db.AnalysisAttempts.Any(a => a.JobId == jobId
                && ((a.State == AnalysisAttemptState.Queued && (a.LeaseExpiresUtc == null || a.LeaseExpiresUtc <= now))
                    || (a.State == AnalysisAttemptState.Processing && a.LeaseExpiresUtc < now))));
            if (!pending)
                break; // a deliberately delayed redelivery (lease in the future) still ends the drain, as before
            idle++;
            await Task.Delay(50);
        }
        return outcomes;
    }

    protected T WithDb<T>(Func<AeroGuardDbContext, T> query)
    {
        using var scope = Factory.Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>());
    }

    protected Guid FlightId(Business.Missions.FlightDto f) => WithDb(db => db.Flights.Single(x => x.Code == f.Code).Id);

    protected static object All => new { selectionMode = "ALL" };

    protected async Task<List<Business.Missions.NotificationDto>> AiNotificationsAsync(Session s) =>
        (await (await SendAsync(s, HttpMethod.Get, "/api/v1/notifications")).Content.ReadFromJsonAsync<List<Business.Missions.NotificationDto>>())!
            .Where(n => n.Category == "AI").ToList();
}

/// <summary>BE-4 jobs against real SQL Server with the MOCK engine. MOCK proves plumbing only, never AI quality.</summary>
public class AnalysisJobTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    [Fact]
    public async Task Upload_does_not_start_AI_and_a_job_freezes_its_selection_and_persists_MOCK_provenance()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var a = await UploadPngAsync(owner, flight.Code, 11);
        var b = await UploadPngAsync(owner, flight.Code, 12);
        var none = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}/ai-jobs")).Content.ReadFromJsonAsync<List<AnalysisJobDto>>();
        Assert.Empty(none!);

        var job = await CreateJobAsync(owner, flight.Code, All);
        Assert.Equal("Queued", job.State);
        Assert.Empty(job.Provenances); // nothing has run yet
        Assert.Equal(2, job.ItemCount);
        Assert.Equal(new[] { a.Id, b.Id }, job.Items!.Select(i => i.MediaId!.Value));
        Assert.All(job.Items!, i => Assert.Equal("Queued", Assert.Single(i.Attempts).State));
        Assert.Equal(a.Sha256, job.Items![0].SourceSha256);

        await UploadPngAsync(owner, flight.Code, 13); // after selection: must not join the frozen snapshot
        Assert.Equal([AnalysisOutcome.Completed, AnalysisOutcome.Completed], await DrainAsync(job.Id));

        job = await GetJobAsync(owner, job.Id);
        Assert.Equal("Complete", job.State);
        Assert.Equal(["MOCK"], job.Provenances);
        var listed = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}/ai-jobs")).Content.ReadFromJsonAsync<List<AnalysisJobDto>>();
        Assert.Equal(["MOCK"], Assert.Single(listed!).Provenances); // the list labels MOCK output without loading items
        Assert.Equal(2, job.Items!.Count);
        Assert.All(job.Items!, i =>
        {
            var attempt = Assert.Single(i.Attempts);
            Assert.Equal(("Completed", "MOCK", 1, 64, 48), (attempt.State, attempt.Provenance, attempt.DeliveryCount, attempt.ImageWidth, attempt.ImageHeight));
            Assert.Null(attempt.ModelName);
            Assert.Null(attempt.ModelVersion);
        });

        var detections = await DetectionsAsync(owner, job.Id);
        Assert.NotEmpty(detections);
        Assert.Equal(job.Items!.Sum(i => i.Attempts[0].DetectionCount), detections.Count);
        Assert.All(detections, d =>
        {
            Assert.Equal("MOCK", d.Provenance);
            Assert.Equal("MOCK_CLASS_0", d.ClassName);
            Assert.Equal(AnalysisRules.CoordinateFrame, d.CoordinateFrame);
            Assert.True(d.XMin >= 0 && d.XMax > d.XMin && d.XMax <= 64 && d.YMin >= 0 && d.YMax > d.YMin && d.YMax <= 48);
            var item = job.Items!.Single(i => i.Id == d.JobItemId);
            Assert.Equal(item.MediaId, d.SourceMediaId); // a box belongs to exactly its own source image
            Assert.Equal(item.Attempts[0].Id, d.AttemptId);
        });

        var audit = WithDb(db => db.OperationalAuditEvents.Where(e => e.FlightId == FlightId(flight) && e.Action.StartsWith("AI_")).Select(e => e.Action).ToList());
        Assert.Single(audit, "AI_JOB_CREATED");
        Assert.Equal(2, audit.Count(x => x == "AI_ATTEMPT_COMPLETED"));
    }

    [Fact]
    public async Task Mock_output_is_deterministic_for_the_same_bytes()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var image = await UploadPngAsync(owner, flight.Code, 21, 120, 90);
        var first = await CreateJobAsync(owner, flight.Code, new { selectionMode = "SINGLE", mediaIds = new[] { image.Id } });
        await DrainAsync(first.Id);
        var second = await CreateJobAsync(owner, flight.Code, new { selectionMode = "SINGLE", mediaIds = new[] { image.Id } });
        await DrainAsync(second.Id);

        static object Shape(DetectionDto d) => (d.LocalIndex, d.ClassId, d.Confidence, d.XMin, d.YMin, d.XMax, d.YMax);
        Assert.Equal((await DetectionsAsync(owner, first.Id)).Select(Shape), (await DetectionsAsync(owner, second.Id)).Select(Shape));
    }

    [Fact]
    public async Task Invalid_selections_are_rejected_without_leaking_other_flights()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var (otherOwner, _, _, otherFlight) = await ArrangeFlightAsync();
        var mine = await UploadPngAsync(owner, flight.Code, 31);
        var foreign = await UploadPngAsync(otherOwner, otherFlight.Code, 32);
        var video = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(seed: 33), "v.mp4")).Content.ReadFromJsonAsync<MediaDto>())!;

        object[] invalid =
        [
            new { selectionMode = "SINGLE", mediaIds = new[] { mine.Id, foreign.Id } },
            new { selectionMode = "SELECTED", mediaIds = new[] { mine.Id, mine.Id } },
            new { selectionMode = "ALL", mediaIds = new[] { mine.Id } },
            new { selectionMode = "SELECTED" },
            new { selectionMode = "1", mediaIds = new[] { mine.Id } },
            new { selectionMode = "EVERYTHING" },
        ];
        foreach (var body in invalid)
        {
            var r = await RunAiAsync(owner, flight.Code, body);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("VALIDATION_FAILED", await CodeAsync(r));
        }

        // Nonexistent, another MOH/flight's image, a video original and a not-yet-extracted frame all look the same.
        var details = new List<string?>();
        foreach (var body in new object[]
                 {
                     new { selectionMode = "SINGLE", mediaIds = new[] { Guid.NewGuid() } },
                     new { selectionMode = "SINGLE", mediaIds = new[] { foreign.Id } },
                     new { selectionMode = "SINGLE", mediaIds = new[] { video.Id } },
                     new { selectionMode = "SINGLE", frameIds = new[] { Guid.NewGuid() } },
                 })
        {
            var r = await RunAiAsync(owner, flight.Code, body);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            details.Add((await r.Content.ReadFromJsonAsync<Dictionary<string, object>>())!["detail"]?.ToString());
        }
        Assert.Single(details.Distinct());

        var (emptyOwner, _, _, emptyFlight) = await ArrangeFlightAsync();
        var empty = await RunAiAsync(emptyOwner, emptyFlight.Code, All);
        Assert.Equal(HttpStatusCode.Conflict, empty.StatusCode);
        Assert.Equal("INVALID_STATE", await CodeAsync(empty));
        Assert.Equal(0, WithDb(db => db.AiJobs.Count(j => j.FlightId == FlightId(flight) || j.FlightId == FlightId(emptyFlight))));
    }

    [Fact]
    public async Task Roles_scope_and_MOH_isolation_are_enforced()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 41);
        var job = await CreateJobAsync(owner, flight.Code, All);

        var anonymous = await Client.PostAsJsonAsync($"/api/v1/flights/{flight.Code}/ai-jobs", All);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync($"/api/v1/ai-jobs/{job.Id}")).StatusCode);

        var admin = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));
        Assert.Equal(HttpStatusCode.Forbidden, (await RunAiAsync(admin, flight.Code, All)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(admin, HttpMethod.Get, $"/api/v1/ai-jobs/{job.Id}/detections")).StatusCode);

        var otherPhi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi));
        var otherUnit = await Factory.CreateUnitAsync();
        var foreignSphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: otherUnit));
        foreach (var outsider in new[] { otherPhi, foreignSphi })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await RunAiAsync(outsider, flight.Code, All)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/ai-jobs/{job.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/ai-jobs/{job.Id}/detections")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Post, $"/api/v1/ai-jobs/{job.Id}/retry-failed")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/flights/{flight.Code}/ai-jobs")).StatusCode);
        }

        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(sphi, HttpMethod.Get, $"/api/v1/ai-jobs/{job.Id}")).StatusCode);
        await DrainAsync(job.Id);
        await UploadPngAsync(owner, flight.Code, 42);
        Assert.Equal(HttpStatusCode.Accepted, (await RunAiAsync(sphi, flight.Code, All)).StatusCode); // SPHI in supervised scope may run AI
    }

    [Fact]
    public async Task Idempotency_key_replays_the_same_job_and_rejects_a_different_selection()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var a = await UploadPngAsync(owner, flight.Code, 51);
        var b = await UploadPngAsync(owner, flight.Code, 52);
        var body = new { selectionMode = "SELECTED", mediaIds = new[] { a.Id } };

        var first = await RunAiAsync(owner, flight.Code, body, "ai-key-0001");
        var replay = await RunAiAsync(owner, flight.Code, body, "ai-key-0001"); // replay wins over the busy check
        var changed = await RunAiAsync(owner, flight.Code, new { selectionMode = "SELECTED", mediaIds = new[] { b.Id } }, "ai-key-0001");

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal((await first.Content.ReadFromJsonAsync<AnalysisJobDto>())!.Id, (await replay.Content.ReadFromJsonAsync<AnalysisJobDto>())!.Id);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(changed));
        Assert.Equal(1, WithDb(db => db.AiJobs.Count(j => j.FlightId == FlightId(flight))));
    }

    [Fact]
    public async Task Busy_items_and_closed_flights_are_refused()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var a = await UploadPngAsync(owner, flight.Code, 61);
        var job = await CreateJobAsync(owner, flight.Code, new { selectionMode = "SINGLE", mediaIds = new[] { a.Id } });

        var busy = await RunAiAsync(owner, flight.Code, All);
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Equal("CONFLICT", await CodeAsync(busy));

        await DrainAsync(job.Id);
        await Factory.SetFlightStateAsync(flight.Code, FlightState.Reviewed);
        var closed = await RunAiAsync(owner, flight.Code, All);
        Assert.Equal(HttpStatusCode.Conflict, closed.StatusCode);
        Assert.Equal("INVALID_STATE", await CodeAsync(closed));
        Assert.Equal(1, WithDb(db => db.AiJobs.Count(j => j.FlightId == FlightId(flight))));
    }

    [Fact]
    public async Task Parallel_requests_create_exactly_one_job()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 71);
        await UploadPngAsync(owner, flight.Code, 72);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => RunAiAsync(owner, flight.Code, All, $"parallel-key-{i:D4}")));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Accepted);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Accepted), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Equal(1, WithDb(db => db.AiJobs.Count(j => j.FlightId == FlightId(flight))));
    }

    [Fact]
    public async Task Parallel_workers_process_each_attempt_exactly_once()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        for (byte i = 0; i < 8; i++)
            await UploadPngAsync(owner, flight.Code, (byte)(80 + i));
        var job = await CreateJobAsync(owner, flight.Code, All);

        var outcomes = (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => DrainAsync(job.Id))))).SelectMany(o => o).ToList();
        Assert.Equal(8, outcomes.Count(o => o == AnalysisOutcome.Completed));

        job = await GetJobAsync(owner, job.Id);
        Assert.Equal("Complete", job.State);
        Assert.All(job.Items!, i => Assert.Equal(1, Assert.Single(i.Attempts).DeliveryCount));
        var detections = await DetectionsAsync(owner, job.Id);
        Assert.Equal(job.Items!.Sum(i => i.Attempts[0].DetectionCount), detections.Count);
        Assert.Equal(detections.Count, detections.Select(d => (d.AttemptId, d.LocalIndex)).Distinct().Count());
    }

    [Fact]
    public async Task Undecodable_item_fails_and_failed_only_retry_creates_a_new_attempt()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var good = await UploadPngAsync(owner, flight.Code, 91);
        await UploadAsync(owner, flight.Code, SyntheticMedia.JpegStructure(92), "nosof.jpg"); // valid framing, no SOF → no dimensions
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);

        job = await GetJobAsync(owner, job.Id);
        Assert.Equal("Partial", job.State);
        var failed = job.Items!.Single(i => i.MediaId != good.Id);
        Assert.Equal(("Failed", "IMAGE_DECODE_FAILED"), (failed.Attempts[0].State, failed.Attempts[0].FailureCode));
        Assert.DoesNotContain(await DetectionsAsync(owner, job.Id), d => d.JobItemId == failed.Id);
        // N1: the requester gets per-state counts and a link to human review, because something completed.
        var reviewReady = $"AI analysis finished for flight {flight.Code}: 1 completed · 1 failed. Potential findings are ready for human review.";
        var note = Assert.Single(await AiNotificationsAsync(owner));
        Assert.Equal((reviewReady, $"/flights/{flight.Code}/review"), (note.Text, note.Link));

        var retry = await SendAsync(owner, HttpMethod.Post, $"/api/v1/ai-jobs/{job.Id}/retry-failed");
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        job = (await retry.Content.ReadFromJsonAsync<AnalysisJobDto>())!;
        Assert.Equal("Queued", job.Items!.Single(i => i.Id == failed.Id).Attempts.Single(a => a.AttemptNumber == 2).State);
        Assert.Single(job.Items!.Single(i => i.MediaId == good.Id).Attempts); // successful item untouched
        Assert.Equal("Processing", job.State);

        await DrainAsync(job.Id);
        job = await GetJobAsync(owner, job.Id);
        var history = job.Items!.Single(i => i.Id == failed.Id).Attempts;
        Assert.Equal([1, 2], history.Select(a => a.AttemptNumber));
        Assert.All(history, a => Assert.Equal("Failed", a.State)); // attempt 1 preserved, not rewritten
        Assert.Equal("Partial", job.State);
        // The retry run notifies again; the retried item is counted once (latest attempt), not twice.
        Assert.All(await AiNotificationsAsync(owner), n => Assert.Equal(reviewReady, n.Text));
        Assert.Equal(2, (await AiNotificationsAsync(owner)).Count);

        Assert.Single(WithDb(db => db.OperationalAuditEvents.Where(e => e.FlightId == FlightId(flight) && e.Action == "AI_JOB_RETRY_REQUESTED").ToList()));
        var none = await SendAsync(owner, HttpMethod.Post, $"/api/v1/ai-jobs/{(await CreateJobAsync(owner, flight.Code, new { selectionMode = "SINGLE", mediaIds = new[] { good.Id } })).Id}/retry-failed");
        Assert.Equal(HttpStatusCode.Conflict, none.StatusCode);
    }

    [Fact]
    public async Task Extracted_frames_can_be_analyzed_and_detections_reference_the_frame()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var video = (await (await UploadAsync(owner, flight.Code, SyntheticMedia.Mp4Structure(seed: 101), "v.mp4")).Content.ReadFromJsonAsync<MediaDto>())!;
        var pendingFrames = await RunAiAsync(owner, flight.Code, All);
        Assert.Equal(HttpStatusCode.Conflict, pendingFrames.StatusCode); // not extracted yet → nothing analyzable

        Assert.Equal(ExtractionOutcome.Completed, (await ProcessAsync(video.Id)).Item1);
        var frames = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{video.Id}/frames")).Content.ReadFromJsonAsync<List<FrameDto>>())!;
        var job = await CreateJobAsync(owner, flight.Code, new { selectionMode = "SELECTED", frameIds = frames.Select(f => f.Id).ToArray() });
        await DrainAsync(job.Id);

        var detections = await DetectionsAsync(owner, job.Id);
        Assert.NotEmpty(detections);
        Assert.All(detections, d => Assert.Contains(d.SourceFrameId!.Value, frames.Select(f => f.Id)));
        Assert.All(detections, d => Assert.Null(d.SourceMediaId));
    }

    [Fact]
    public async Task Tampered_source_is_an_integrity_incident_not_an_analysis()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var image = await UploadPngAsync(owner, flight.Code, 111);
        var job = await CreateJobAsync(owner, flight.Code, All);

        var key = WithDb(db => db.MediaAssets.Single(a => a.Id == image.Id).StorageKey);
        var path = Factory.Services.GetRequiredService<IMediaStorage>().GetLocalPath(key);
        var original = await File.ReadAllBytesAsync(path);
        try
        {
            await File.WriteAllBytesAsync(path, SyntheticMedia.Png(112, 64, 48)); // test-owned synthetic file only
            Assert.Equal(AnalysisOutcome.Failed, await ProcessOnceAsync(job.Id));
        }
        finally
        {
            await File.WriteAllBytesAsync(path, original); // restore the stored original byte-for-byte
        }

        var attempt = (await GetJobAsync(owner, job.Id)).Items![0].Attempts[0];
        Assert.Equal("SOURCE_INTEGRITY_MISMATCH", attempt.FailureCode);
        Assert.Empty(await DetectionsAsync(owner, job.Id));
        Assert.Single(WithDb(db => db.OperationalAuditEvents.Where(e => e.FlightId == FlightId(flight) && e.Action == "AI_SOURCE_INTEGRITY_INCIDENT").ToList()));
    }

    [Fact]
    public async Task Database_keeps_attempts_selections_and_detections_immutable()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 121);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        var attemptId = (await GetJobAsync(owner, job.Id)).Items![0].Attempts[0].Id;

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        await Assert.ThrowsAsync<SqlException>(() => db.AnalysisAttempts.Where(a => a.Id == attemptId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Provenance, InferenceProvenance.Real)));
        await Assert.ThrowsAsync<SqlException>(() => db.Detections.Where(d => d.AttemptId == attemptId).ExecuteDeleteAsync());
        await Assert.ThrowsAsync<SqlException>(() => db.Detections.Where(d => d.AttemptId == attemptId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Provenance, InferenceProvenance.Real)));
        await Assert.ThrowsAsync<SqlException>(() => db.AiJobItems.Where(i => i.JobId == job.Id).ExecuteDeleteAsync());
        await Assert.ThrowsAsync<SqlException>(() => db.AiJobs.Where(j => j.Id == job.Id).ExecuteDeleteAsync());
        Assert.Equal("Mock", db.AnalysisAttempts.Where(a => a.Id == attemptId).Select(a => a.Provenance.ToString()).Single());
    }
}

/// <summary>No engine configured (default Disabled mode): work is explicitly Blocked, never synthesized.</summary>
public class AnalysisNoEngineTests(AeroGuardApiFactory factory) : AnalysisTestBase(factory), IClassFixture<AeroGuardApiFactory>
{
    [Fact]
    public async Task Missing_engine_blocks_the_attempt_and_retry_starts_a_new_attempt()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 131);
        var job = await CreateJobAsync(owner, flight.Code, All);
        Assert.Equal([AnalysisOutcome.Blocked], await DrainAsync(job.Id));

        job = await GetJobAsync(owner, job.Id);
        var attempt = job.Items![0].Attempts[0];
        Assert.Equal(("Blocked", "AI_ENGINE_UNAVAILABLE", (string?)null), (attempt.State, attempt.FailureCode, attempt.Provenance));
        Assert.Equal("Failed", job.State);
        Assert.Empty(await DetectionsAsync(owner, job.Id));
        // N1: nothing completed → no "review ready" wording; the link stays on AI Analysis for the retry.
        var note = Assert.Single(await AiNotificationsAsync(owner));
        Assert.Equal(($"AI analysis failed for flight {flight.Code}: 0 completed · 1 blocked. Open AI Analysis to retry.", $"/flights/{flight.Code}/analysis"), (note.Text, note.Link));

        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/ai-jobs/{job.Id}/retry-failed")).StatusCode);
        Assert.Equal(2, (await GetJobAsync(owner, job.Id)).Items![0].Attempts.Count);
    }
}

/// <summary>Engine-output validation, D59 redelivery and lease fencing, driven by a SYNTHETIC scripted engine.</summary>
public class AnalysisEngineTests(ScriptedAiFactory factory) : AnalysisTestBase(factory), IClassFixture<ScriptedAiFactory>
{
    private ScriptedInferenceAdapter Engine => ((ScriptedAiFactory)Factory).Adapter;

    private static Task<InferenceResult> Boxes(params InferenceDetection[] d) => Task.FromResult(new InferenceResult(d, "test-model", null));

    [Fact]
    public async Task Malformed_engine_boxes_are_rejected_not_clamped()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var cases = new Dictionary<int, InferenceDetection[]>
        {
            [10] = [new(0, 0, "c", 0.5, 0, 0, 11, 5)],                     // beyond width
            [11] = [new(0, 0, "c", 0.5, 5, 0, 5, 5)],                      // zero width
            [12] = [new(0, 0, "c", double.NaN, 0, 0, 2, 2)],               // NaN confidence
            [13] = [new(0, 0, "c", 1.5, 0, 0, 2, 2)],                      // confidence > 1
            [14] = [new(0, 0, "c", 0.5, 0, 0, 2, 2), new(0, 0, "c", 0.5, 1, 1, 3, 3)], // duplicate index
            [15] = [new(0, -1, "c", 0.5, 0, 0, 2, 2)],                     // negative class id
            [16] = [new(0, 0, "c", 0.5, -0.5, 0, 2, 2)],                   // negative coordinate
        };
        foreach (var width in cases.Keys)
            await UploadPngAsync(owner, flight.Code, (byte)(140 + width), width, 10);
        Engine.Behavior = r => Boxes(cases[r.ImageWidth]);

        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        job = await GetJobAsync(owner, job.Id);
        Assert.Equal("Failed", job.State);
        Assert.All(job.Items!, i => Assert.Equal("RESPONSE_VALIDATION_FAILED", i.Attempts[0].FailureCode));
        Assert.Empty(await DetectionsAsync(owner, job.Id));
    }

    [Fact]
    public async Task Valid_edge_boxes_and_zero_detections_are_stored_as_returned()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 171, 20, 10);
        await UploadPngAsync(owner, flight.Code, 172, 21, 10);
        Engine.Behavior = r => r.ImageWidth == 20 ? Boxes(new InferenceDetection(7, 3, "class-3", 1.0, 0, 0, 20, 10)) : Boxes();

        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        job = await GetJobAsync(owner, job.Id);
        Assert.Equal("Complete", job.State);
        var d = Assert.Single(await DetectionsAsync(owner, job.Id));
        Assert.Equal((7, 3, "class-3", 0.0, 20.0, "test-model"), (d.LocalIndex, d.ClassId, d.ClassName, d.XMin, d.XMax, d.ModelName));
        Assert.Contains(job.Items!, i => i.Attempts[0].DetectionCount == 0); // zero boxes ≠ failure, and no D33 label is invented
    }

    [Fact]
    public async Task Transient_failures_redeliver_the_same_attempt_then_exhaust()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 181, 30, 10);
        await UploadPngAsync(owner, flight.Code, 182, 31, 10);
        var calls = new Dictionary<int, int>();
        Engine.Behavior = r =>
        {
            calls[r.ImageWidth] = calls.GetValueOrDefault(r.ImageWidth) + 1;
            // width 30 recovers on its 3rd delivery; width 31 never does
            return r.ImageWidth == 30 && calls[r.ImageWidth] == 3 ? Boxes(new InferenceDetection(0, 0, "c", 0.9, 1, 1, 5, 5))
                : throw new TransientInferenceException("engine busy");
        };

        var job = await CreateJobAsync(owner, flight.Code, All);
        var outcomes = await DrainAsync(job.Id);
        Assert.Equal(4, outcomes.Count(o => o == AnalysisOutcome.Requeued));

        job = await GetJobAsync(owner, job.Id);
        var recovered = job.Items!.Single(i => i.Attempts[0].State == "Completed").Attempts;
        Assert.Equal(("Completed", 3), (Assert.Single(recovered).State, recovered[0].DeliveryCount)); // same attempt, not a new one
        var exhausted = job.Items!.Single(i => i.Attempts[0].State == "Failed").Attempts;
        Assert.Equal(("DELIVERY_RETRIES_EXHAUSTED", 3), (Assert.Single(exhausted).FailureCode, exhausted[0].DeliveryCount));
        Assert.Equal("Partial", job.State);
        Assert.Single(await DetectionsAsync(owner, job.Id));
    }

    [Fact]
    public async Task Expired_lease_is_recovered_on_the_same_attempt()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 191, 40, 10);
        Engine.Behavior = _ => Boxes(new InferenceDetection(0, 0, "c", 0.4, 1, 1, 9, 9));
        var job = await CreateJobAsync(owner, flight.Code, All);
        var attemptId = job.Items![0].Attempts[0].Id;

        // Arrange a crashed worker: claimed once, lease already expired.
        WithDb(db => db.AnalysisAttempts.Where(a => a.Id == attemptId).ExecuteUpdate(s => s
            .SetProperty(a => a.State, AnalysisAttemptState.Processing).SetProperty(a => a.DeliveryCount, 1)
            .SetProperty(a => a.LeaseExpiresUtc, DateTime.UtcNow.AddMinutes(-1))));

        Assert.Equal([AnalysisOutcome.Completed], await DrainAsync(job.Id));
        var attempt = Assert.Single((await GetJobAsync(owner, job.Id)).Items![0].Attempts);
        Assert.Equal((attemptId, "Completed", 2), (attempt.Id, attempt.State, attempt.DeliveryCount));
    }

    [Fact]
    public async Task A_worker_that_lost_its_lease_persists_nothing()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 201, 50, 10);
        var job = await CreateJobAsync(owner, flight.Code, All);
        var attemptId = job.Items![0].Attempts[0].Id;
        Engine.Behavior = _ =>
        {
            // Another worker re-claims while this one is still inferring.
            WithDb(db => db.AnalysisAttempts.Where(a => a.Id == attemptId).ExecuteUpdate(s => s.SetProperty(a => a.DeliveryCount, a => a.DeliveryCount + 1)));
            return Boxes(new InferenceDetection(0, 0, "c", 0.4, 1, 1, 9, 9));
        };

        Assert.Equal(AnalysisOutcome.LeaseLost, await ProcessOnceAsync(job.Id));
        Assert.Empty(await DetectionsAsync(owner, job.Id));
        var current = await GetJobAsync(owner, job.Id);
        Assert.Equal(("Processing", "Processing"), (current.State, current.Items![0].Attempts[0].State)); // single-item job shows Processing mid-flight
    }

    [Fact]
    public async Task Unexpected_engine_error_fails_the_item_without_leaking_details()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 211, 60, 10);
        Engine.Behavior = _ => throw new InvalidOperationException("secret internal path C:\\models\\x");
        var job = await CreateJobAsync(owner, flight.Code, All);
        Assert.Equal([AnalysisOutcome.Failed], await DrainAsync(job.Id));

        var attempt = (await GetJobAsync(owner, job.Id)).Items![0].Attempts[0];
        Assert.Equal("INFERENCE_FAILED", attempt.FailureCode);
        Assert.DoesNotContain("secret", attempt.FailureDetail);
    }

    [Fact]
    public async Task Engine_refusal_keeps_its_safe_status_and_code()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 221, 70, 10);
        Engine.Behavior = _ => throw new PermanentInferenceException("AI service refused the image (413, IMAGE_TOO_LARGE).");
        var job = await CreateJobAsync(owner, flight.Code, All);
        Assert.Equal([AnalysisOutcome.Failed], await DrainAsync(job.Id));

        var attempt = (await GetJobAsync(owner, job.Id)).Items![0].Attempts[0];
        Assert.Equal(("INFERENCE_FAILED", "AI service refused the image (413, IMAGE_TOO_LARGE)."), (attempt.FailureCode, attempt.FailureDetail));
    }
}

/// <summary>Pure rules (no database).</summary>
public class AnalysisUnitTests
{
    [Fact]
    public void Mock_mode_is_refused_outside_development_and_FastApi_needs_url_and_key()
    {
        Assert.Equal("Disabled", AiInferenceOptions.ValidateMode(null, false));
        Assert.Equal("Mock", AiInferenceOptions.ValidateMode("mock", true));
        Assert.Contains("only in Development", Assert.Throws<InvalidOperationException>(() => AiInferenceOptions.ValidateMode("Mock", false)).Message);
        Assert.Contains("not supported", Assert.Throws<InvalidOperationException>(() => AiInferenceOptions.ValidateMode("Real", true)).Message);

        var ok = new FastApiInferenceOptions { BaseUrl = "http://ai.internal:8000", ApiKey = "k" };
        Assert.Equal("FastApi", AiInferenceOptions.ValidateMode("fastapi", false, ok));
        Assert.Contains("BaseUrl", Assert.Throws<InvalidOperationException>(() => AiInferenceOptions.ValidateMode("FastApi", false, null)).Message);
        Assert.Contains("BaseUrl", Assert.Throws<InvalidOperationException>(() =>
            AiInferenceOptions.ValidateMode("FastApi", false, new FastApiInferenceOptions { BaseUrl = "ftp://x", ApiKey = "k" })).Message);
        Assert.Contains("ApiKey", Assert.Throws<InvalidOperationException>(() =>
            AiInferenceOptions.ValidateMode("FastApi", false, new FastApiInferenceOptions { BaseUrl = "https://x" })).Message);
    }

    [Fact]
    public void Dimensions_come_from_png_and_jpeg_headers()
    {
        Assert.Equal((64, 48), AnalysisRules.ReadDimensions(SyntheticMedia.Png(1, 64, 48)));
        byte[] jpegWithSof = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x01, 0xE0, 0x02, 0x80, 0x03, 0xFF, 0xD9];
        Assert.Equal((640, 480), AnalysisRules.ReadDimensions(jpegWithSof));
        Assert.Null(AnalysisRules.ReadDimensions(SyntheticMedia.JpegStructure()));
        Assert.Null(AnalysisRules.ReadDimensions(SyntheticMedia.Mp4Structure()));
    }

    [Fact]
    public void Job_aggregate_follows_latest_attempts()
    {
        AnalysisAttemptState[] Q = [AnalysisAttemptState.Queued, AnalysisAttemptState.Queued];
        Assert.Equal(AnalysisJobState.Queued, AnalysisRules.Aggregate(Q));
        Assert.Equal(AnalysisJobState.Processing, AnalysisRules.Aggregate([AnalysisAttemptState.Completed, AnalysisAttemptState.Queued]));
        Assert.Equal(AnalysisJobState.Complete, AnalysisRules.Aggregate([AnalysisAttemptState.Completed, AnalysisAttemptState.Completed]));
        Assert.Equal(AnalysisJobState.Partial, AnalysisRules.Aggregate([AnalysisAttemptState.Completed, AnalysisAttemptState.Blocked]));
        Assert.Equal(AnalysisJobState.Failed, AnalysisRules.Aggregate([AnalysisAttemptState.Failed, AnalysisAttemptState.Blocked]));
    }

    [Fact]
    public async Task Mock_adapter_is_deterministic_and_always_inside_the_image()
    {
        var mock = new MockInferenceAdapter();
        Assert.Equal(InferenceProvenance.Mock, mock.Provenance);
        for (var i = 0; i < 200; i++)
        {
            var bytes = SyntheticMedia.Png((byte)i, 1 + i % 7, 1 + i % 5);
            var request = new InferenceRequest(Guid.NewGuid(), bytes, "image/png", 1 + i % 7, 1 + i % 5);
            var result = await mock.InferAsync(request, default);
            Assert.Null(AnalysisRules.Validate(result, request.ImageWidth, request.ImageHeight, 300));
            Assert.Equal(result.Detections, (await mock.InferAsync(request, default)).Detections);
        }
    }
}
