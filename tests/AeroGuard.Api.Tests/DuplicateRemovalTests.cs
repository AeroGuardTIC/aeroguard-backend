using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AeroGuard.Api.Tests;

/// <summary>Storage whose Delete fails while FailDeletes is set: the R9 tombstone must commit and a repeat must finish the deletion.</summary>
public sealed class FlakyDeleteStorage(IMediaStorage inner) : IMediaStorage
{
    public static volatile bool FailDeletes;
    public Task<StagedUpload> StageAsync(Stream source, long maxBytes, CancellationToken ct) => inner.StageAsync(source, maxBytes, ct);
    public Stream OpenStaged(StagedUpload staged) => inner.OpenStaged(staged);
    public Task PromoteAsync(StagedUpload staged, string finalKey, CancellationToken ct) => inner.PromoteAsync(staged, finalKey, ct);
    public void DiscardStaged(StagedUpload staged) => inner.DiscardStaged(staged);
    public Task<(long Size, byte[] Sha256)> ImportFileAsync(string localPath, string finalKey, CancellationToken ct) => inner.ImportFileAsync(localPath, finalKey, ct);
    public Stream OpenRead(string key) => inner.OpenRead(key);
    public string GetLocalPath(string key) => inner.GetLocalPath(key);
    public string CreateWorkDirectory() => inner.CreateWorkDirectory();
    public void Delete(string key) { if (FailDeletes) throw new IOException("simulated delete failure (test)"); inner.Delete(key); }
}

public class FlakyDeleteFactory : MockAiFactory
{
    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);
        var inner = (IMediaStorage)services.Single(d => d.ServiceType == typeof(IMediaStorage)).ImplementationInstance!;
        services.Replace(ServiceDescriptor.Singleton<IMediaStorage>(new FlakyDeleteStorage(inner)));
    }
}

/// <summary>R9 / DEC-B1 (migration #14): permanent removal of same-flight byte-identical duplicates, never the original.</summary>
public class DuplicateRemovalTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    private static object Remove(string? confirmation = "REMOVE", string? reason = "Uploaded twice by mistake (fixture)") => new { reason, confirmation };

    private async Task<(Session Owner, string Mission, string Flight, MediaDto Original, MediaDto Copy)> ArrangeDuplicateAsync(byte seed)
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync();
        var png = SyntheticMedia.Png(seed, 4, 4);
        var a = (await (await UploadAsync(owner, flight.Code, png, "a.png")).Content.ReadFromJsonAsync<MediaDto>())!;
        var b = (await (await UploadAsync(owner, flight.Code, png, "b.png")).Content.ReadFromJsonAsync<MediaDto>())!;
        return (owner, mission.Code, flight.Code, a, b);
    }

    [Fact]
    public async Task A_duplicate_is_removed_with_confirmation_and_reason_and_the_original_never_is()
    {
        var (owner, missionCode, flightCode, original, copy) = await ArrangeDuplicateAsync(91);

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{original.Id}/remove-duplicate", Remove())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", Remove(confirmation: "remove"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", Remove(reason: "x"))).StatusCode);

        // An editor (shared) cannot remove evidence; only the owner or a supervising SPHI can.
        var editor = await Factory.CreateUserAsync(RoleKeys.Phi);
        Assert.True((await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{missionCode}/shares", new { uid = editor.PublicUid, grant = "EDITOR" })).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(await LoginAsync(editor), HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", Remove())).StatusCode);

        var removed = await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", Remove());
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        var dto = (await removed.Content.ReadFromJsonAsync<DuplicateRemovalDto>())!;
        Assert.Equal((copy.Id, original.Id, true), (dto.MediaId, dto.OriginalMediaId, dto.FileDeleted));

        // Hidden everywhere; the original stays; repeating the request is safe.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{copy.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{copy.Id}/content")).StatusCode);
        var list = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flightCode}/media")).Content.ReadFromJsonAsync<List<MediaDto>>())!;
        Assert.Equal([original.Id], list.Select(m => m.Id));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{original.Id}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", Remove())).StatusCode);
        // The removed upload cannot be sent to AI.
        Assert.False((await RunAiAsync(owner, flightCode, new { selectionMode = "SINGLE", mediaIds = new[] { copy.Id } })).IsSuccessStatusCode);

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var row = await db.MediaAssets.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.Id == copy.Id);
        Assert.NotNull(row.RemovedAtUtc); Assert.NotNull(row.FileDeletedAtUtc);
        Assert.False(File.Exists(Path.Combine(TestEnvironment.MediaRoot, row.StorageKey)));
        Assert.True(await db.OperationalAuditEvents.AnyAsync(e => e.Action == "MEDIA_DUPLICATE_REMOVED" && e.Detail!.StartsWith(copy.Id.ToString())));

        // Database protections: rows are still never deleted, and a removal cannot be changed or undone.
        var del = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlAsync($"DELETE FROM dbo.MediaAssets WHERE Id = {copy.Id}"));
        Assert.Equal(51006, del.Number);
        var undo = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlAsync($"UPDATE dbo.MediaAssets SET RemovalReason = N'changed' WHERE Id = {copy.Id}"));
        Assert.Equal(51008, undo.Number);
        var restore = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlAsync($"UPDATE dbo.MediaAssets SET RemovedAtUtc = NULL, RemovedByUserId = NULL, RemovalReason = NULL, FileDeletedAtUtc = NULL WHERE Id = {copy.Id}"));
        Assert.Equal(51008, restore.Number);
    }

    [Fact]
    public async Task A_duplicate_with_AI_analysis_cannot_be_removed()
    {
        var (owner, _, flightCode, _, copy) = await ArrangeDuplicateAsync(92);
        await CreateJobAsync(owner, flightCode, new { selectionMode = "SINGLE", mediaIds = new[] { copy.Id } });
        var r = await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", Remove());
        Assert.False(r.IsSuccessStatusCode);
        Assert.Contains("AI analysis", await r.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{copy.Id}")).StatusCode);
    }

    [Fact]
    public async Task A_report_generated_after_the_upload_blocks_removal()
    {
        var (owner, missionCode, _, _, copy) = await ArrangeDuplicateAsync(93);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{missionCode}/reports", new { kind = "DRAFT" })).StatusCode);
        var r = await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", Remove());
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("report", await r.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{copy.Id}")).StatusCode);
    }

    [Fact]
    public async Task The_canonical_original_stays_byte_identical_and_unremovable_after_its_copies_are_removed()
    {
        var (owner, _, flightCode, original, copy) = await ArrangeDuplicateAsync(94);
        var third = (await (await UploadAsync(owner, flightCode, SyntheticMedia.Png(94, 4, 4), "c.png")).Content.ReadFromJsonAsync<MediaDto>())!;
        foreach (var id in new[] { third.Id, copy.Id })
            Assert.Equal(original.Id, (await (await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{id}/remove-duplicate", Remove())).Content.ReadFromJsonAsync<DuplicateRemovalDto>())!.OriginalMediaId);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{original.Id}/remove-duplicate", Remove())).StatusCode);
        var bytes = await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{original.Id}/content")).Content.ReadAsByteArrayAsync();
        Assert.Equal(original.Sha256, Sha(bytes));
    }

    [Fact]
    public async Task Concurrent_AI_job_and_removal_never_leave_a_removed_upload_with_AI_work()
    {
        for (byte seed = 100; seed < 106; seed++)
        {
            var (owner, _, flightCode, _, copy) = await ArrangeDuplicateAsync(seed);
            var removal = SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", Remove());
            var job = RunAiAsync(owner, flightCode, new { selectionMode = "SINGLE", mediaIds = new[] { copy.Id } });
            await Task.WhenAll(removal, job);
            Assert.False(removal.Result.IsSuccessStatusCode && job.Result.IsSuccessStatusCode, $"seed {seed}: both succeeded");
            Assert.True(removal.Result.IsSuccessStatusCode || job.Result.IsSuccessStatusCode, $"seed {seed}: neither succeeded");

            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
            var removed = await db.MediaAssets.IgnoreQueryFilters().Where(m => m.Id == copy.Id).Select(m => m.RemovedAtUtc).SingleAsync() is not null;
            var hasJob = await db.AiJobItems.AnyAsync(i => i.MediaAssetId == copy.Id);
            Assert.False(removed && hasJob, $"seed {seed}: removed upload has AI work");
        }
    }
}

/// <summary>R9: the tombstone commits even when the file delete fails, and repeating the request finishes the deletion.</summary>
public class DuplicateRemovalDeleteFailureTests(FlakyDeleteFactory factory) : AnalysisTestBase(factory), IClassFixture<FlakyDeleteFactory>
{
    [Fact]
    public async Task A_failed_file_delete_is_retried_safely_by_repeating_the_request()
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync();
        var png = SyntheticMedia.Png(120, 4, 4);
        await UploadAsync(owner, flight.Code, png, "a.png");
        var copy = (await (await UploadAsync(owner, flight.Code, png, "b.png")).Content.ReadFromJsonAsync<MediaDto>())!;
        var body = new { reason = "Uploaded twice by mistake (fixture)", confirmation = "REMOVE" };
        DuplicateRemovalDto first;
        FlakyDeleteStorage.FailDeletes = true;
        try { first = (await (await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", body)).Content.ReadFromJsonAsync<DuplicateRemovalDto>())!; }
        finally { FlakyDeleteStorage.FailDeletes = false; }
        Assert.False(first.FileDeleted);

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var row = await db.MediaAssets.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.Id == copy.Id);
        Assert.NotNull(row.RemovedAtUtc); Assert.Null(row.FileDeletedAtUtc);
        Assert.True(File.Exists(Path.Combine(TestEnvironment.MediaRoot, row.StorageKey)));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{copy.Id}")).StatusCode); // already hidden

        var retry = (await (await SendAsync(owner, HttpMethod.Post, $"/api/v1/media/{copy.Id}/remove-duplicate", body)).Content.ReadFromJsonAsync<DuplicateRemovalDto>())!;
        Assert.Equal((true, first.RemovedAtUtc), (retry.FileDeleted, retry.RemovedAtUtc)); // same removal, not a new one
        Assert.False(File.Exists(Path.Combine(TestEnvironment.MediaRoot, row.StorageKey)));
        Assert.Equal(1, await db.OperationalAuditEvents.CountAsync(e => e.Action == "MEDIA_DUPLICATE_REMOVED" && e.Detail!.StartsWith(copy.Id.ToString())));
    }
}
