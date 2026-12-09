using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests;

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
}
