using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Missions;
using AeroGuard.Business.Reports;
using AeroGuard.Models.Constants;
using Microsoft.EntityFrameworkCore;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>S10 Inspection report V1 (Thikal 2026-11-21): readiness, DRAFT/FINAL, versions, protected PDF.</summary>
public class ReportTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    private async Task<ReportReadinessDto> ReadinessAsync(Session s, string mission) =>
        (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/missions/{mission}/reports/readiness")).Content.ReadFromJsonAsync<ReportReadinessDto>())!;

    private Task<HttpResponseMessage> GenerateAsync(Session s, string mission, string kind) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{mission}/reports", new { kind });

    private Task<HttpResponseMessage> ReviewAsync(Session s, long detectionId, string verdict, int expected) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/detections/{detectionId}/reviews", new { verdict, expectedVersion = expected });

    /// <summary>Analysed image with MOCK findings, none reviewed yet.</summary>
    private async Task<(Session Owner, MissionDto Mission, FlightDto Flight, List<Business.Analysis.DetectionDto> Detections)> ArrangeAsync(string? unit = null, bool failedItem = false)
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync(unit);
        await UploadPngAsync(owner, flight.Code, 101, 80, 60);
        if (failedItem)
            await UploadAsync(owner, flight.Code, SyntheticMedia.JpegStructure(7), "nosof.jpg"); // accepted, cannot be decoded
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        var detections = await DetectionsAsync(owner, job.Id);
        Assert.NotEmpty(detections);
        return (owner, mission, flight, detections);
    }

    private async Task ReviewAllAsync(Session s, IEnumerable<Business.Analysis.DetectionDto> detections)
    {
        foreach (var d in detections)
            Assert.Equal(HttpStatusCode.OK, (await ReviewAsync(s, d.Id, "CORRECT", 0)).StatusCode);
    }

    [Fact]
    public async Task Draft_is_always_possible_FINAL_waits_for_every_review_and_versions_are_immutable_PDFs()
    {
        var (owner, mission, _, detections) = await ArrangeAsync();
        var before = await ReadinessAsync(owner, mission.Code);
        Assert.True(before.CanGenerateDraft);
        Assert.False(before.CanGenerateFinal);
        Assert.Contains(before.Blockers, b => b.Code == "NOT_REVIEWED");
        Assert.Contains(before.Disclosures, d => d.Code == "MOCK");
        Assert.Contains(before.Disclosures, d => d.Code == "D35_V1");

        var refused = await GenerateAsync(owner, mission.Code, "FINAL");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("INVALID_STATE", await CodeAsync(refused));

        var draft = await GenerateAsync(owner, mission.Code, "DRAFT");
        Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
        var d1 = (await draft.Content.ReadFromJsonAsync<ReportDto>())!;
        Assert.Equal((1, "DRAFT", true, $"{mission.Code}-R01"), (d1.VersionNo, d1.Kind, d1.ContainsMock, d1.Code));

        var pdf = await SendAsync(owner, HttpMethod.Get, $"/api/v1/reports/{d1.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", pdf.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("no-store", pdf.Headers.CacheControl!.ToString());
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(d1.Sha256, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());

        await ReviewAllAsync(owner, detections);
        var ready = await ReadinessAsync(owner, mission.Code);
        Assert.True(ready.CanGenerateFinal);
        Assert.Empty(ready.Blockers);
        var final = await GenerateAsync(owner, mission.Code, "FINAL");
        Assert.Equal(HttpStatusCode.Created, final.StatusCode);
        var f2 = (await final.Content.ReadFromJsonAsync<ReportDto>())!;
        Assert.Equal((2, "FINAL"), (f2.VersionNo, f2.Kind));

        var list = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/missions/{mission.Code}/reports")).Content.ReadFromJsonAsync<List<ReportDto>>())!;
        Assert.Equal([2, 1], list.Select(r => r.VersionNo));

        // Immutable: the database refuses any edit of a published version.
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Task.Run(() =>
            WithDb(db => db.Database.ExecuteSqlRaw("UPDATE dbo.InspectionReports SET Kind = 'FINAL' WHERE VersionNo = 1"))));
        Assert.Contains("immutable", ex.Message);
    }

    [Fact]
    public async Task UNSURE_and_an_open_dispute_block_FINAL()
    {
        var (owner, mission, _, detections) = await ArrangeAsync();
        await ReviewAllAsync(owner, detections.Skip(1));
        await ReviewAsync(owner, detections[0].Id, "UNSURE", 0);
        Assert.Contains((await ReadinessAsync(owner, mission.Code)).Blockers, b => b.Code == "UNSURE");

        await ReviewAsync(owner, detections[0].Id, "CORRECT", 1);
        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        await ReviewAsync(sphi, detections[0].Id, "FALSE_POSITIVE", 0);
        var r = await ReadinessAsync(owner, mission.Code);
        Assert.Equal(1, r.Counts.OpenDisputes);
        Assert.Contains(r.Blockers, b => b.Code == "OPEN_DISPUTE");
        Assert.Equal(HttpStatusCode.Conflict, (await GenerateAsync(sphi, mission.Code, "FINAL")).StatusCode);
    }

    [Fact]
    public async Task A_failed_item_is_disclosed_not_a_FINAL_blocker()
    {
        var (owner, mission, flight, detections) = await ArrangeAsync(failedItem: true);
        await ReviewAllAsync(owner, detections);
        var r = await ReadinessAsync(owner, mission.Code);
        Assert.Equal(1, r.Counts.SourcesFailed);
        Assert.Contains(r.Disclosures, d => d.Code == "AI_FAILED");
        Assert.Empty(r.Blockers);
        Assert.Equal(HttpStatusCode.Created, (await GenerateAsync(owner, mission.Code, "FINAL")).StatusCode);
        // The flight lifecycle still does not advance on a failed item (S07).
        var f = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}")).Content.ReadFromJsonAsync<FlightDto>())!;
        Assert.Equal("Uploaded", f.State);
    }

    [Fact]
    public async Task Parallel_generations_get_distinct_version_numbers()
    {
        var (owner, mission, _, _) = await ArrangeAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => GenerateAsync(owner, mission.Code, "DRAFT")));
        Assert.All(results, x => Assert.Equal(HttpStatusCode.Created, x.StatusCode));
        var versions = await Task.WhenAll(results.Select(async x => (await x.Content.ReadFromJsonAsync<ReportDto>())!.VersionNo));
        Assert.Equal([1, 2, 3], versions.Order());
    }

    [Fact]
    public async Task Only_the_owner_and_SPHIs_of_the_unit_see_reports_and_only_while_the_mission_is_Active()
    {
        var (owner, mission, _, _) = await ArrangeAsync();
        var report = (await (await GenerateAsync(owner, mission.Code, "DRAFT")).Content.ReadFromJsonAsync<ReportDto>())!;

        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(sphi, HttpMethod.Get, $"/api/v1/reports/{report.Id}/pdf")).StatusCode);

        var otherUnit = await Factory.CreateUnitAsync();
        var outsider = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi, unitCode: otherUnit));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/reports/{report.Id}/pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/missions/{mission.Code}/reports/readiness")).StatusCode);
        var otherSphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: otherUnit));
        Assert.Equal(HttpStatusCode.NotFound, (await GenerateAsync(otherSphi, mission.Code, "DRAFT")).StatusCode);
        var sa = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(sa, HttpMethod.Get, $"/api/v1/reports/{report.Id}/pdf")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await GenerateAsync(owner, mission.Code, "SIGNED")).StatusCode);
        await Factory.SetMissionStateAsync(mission.Code, Models.Enums.MissionState.Completed);
        var closed = await GenerateAsync(owner, mission.Code, "DRAFT");
        Assert.Equal(HttpStatusCode.Conflict, closed.StatusCode);
        Assert.False((await ReadinessAsync(owner, mission.Code)).CanGenerate);
    }
}
