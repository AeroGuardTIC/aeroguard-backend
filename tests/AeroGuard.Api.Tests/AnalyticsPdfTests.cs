using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Missions;
using AeroGuard.Models.Constants;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>C06: separate analytics PDF — same readers as analytics, no-store, audited, snapshot hash reproducible from the same source.</summary>
public class AnalyticsPdfTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    [Fact]
    public async Task Analytics_pdf_is_permission_controlled_reproducible_and_audited()
    {
        var unit = await Factory.CreateUnitAsync();
        var (owner, _, mission, flight) = await ArrangeFlightAsync(unit);
        await UploadPngAsync(owner, flight.Code, 171);
        await DrainAsync((await CreateJobAsync(owner, flight.Code, All)).Id);
        var url = $"/api/v1/missions/{mission.Code}/analytics/pdf";

        var first = await SendAsync(owner, HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("application/pdf", first.Content.Headers.ContentType!.MediaType);
        Assert.Contains("no-store", first.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", first.Headers.GetValues("X-Content-Type-Options").Single());
        var bytes = await first.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        var sha = first.Headers.GetValues("X-Snapshot-Sha256").Single();
        Assert.Matches("^[0-9a-f]{64}$", sha);

        // Same source → same snapshot hash, also for the unit's SPHI (same analytics, different reader).
        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: unit));
        var second = await SendAsync(sphi, HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(sha, second.Headers.GetValues("X-Snapshot-Sha256").Single());
        var a = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/missions/{mission.Code}/analytics")).Content.ReadFromJsonAsync<MissionAnalyticsDto>())!;
        Assert.True(a.MockFindings > 0); // MOCK factory: PDF carries the MOCK banner/watermark

        // Outsiders: another unit's SPHI and the Super Admin get no PDF; anonymous 401.
        var foreign = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: await Factory.CreateUnitAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(foreign, HttpMethod.Get, url)).StatusCode);
        var admin = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));
        Assert.False((await SendAsync(admin, HttpMethod.Get, url)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync(url)).StatusCode);

        var audits = WithDb(db => db.OperationalAuditEvents.Where(e => e.Action == "ANALYTICS_PDF_GENERATED" && e.Detail!.Contains(sha)).Count());
        Assert.Equal(2, audits);
    }
}
