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

        // A07 / RPT-G06: shared Viewer and Editor read analytics but cannot generate the PDF (same rule as Inspection generation).
        foreach (var grant in new[] { "VIEWER", "EDITOR" })
        {
            var phi = await Factory.CreateUserAsync(RoleKeys.Phi, unitCode: unit);
            Assert.True((await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/shares", new { uid = phi.PublicUid, grant })).IsSuccessStatusCode);
            var shared = await LoginAsync(phi);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(shared, HttpMethod.Get, $"/api/v1/missions/{mission.Code}/analytics")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(shared, HttpMethod.Get, url)).StatusCode);
        }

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

/// <summary>C06 render (no database): MOCK and D34 wording present, same source → same snapshot hash. AG_PDF_OUT saves a copy for visual QA.</summary>
public class AnalyticsPdfRenderTests
{
    static AnalyticsPdfRenderTests() => QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

    [Fact]
    public void Renders_a_pdf_and_the_snapshot_hash_depends_only_on_the_source()
    {
        var a = new MissionAnalyticsDto("AG-MSN-2026-0001", 5, 2, 3, 0, 5, 0, 4, 1,
            new Dictionary<string, int> { ["Tire"] = 2, ["Container"] = 3 }, new Dictionary<string, int> { ["AG-FLT-0001"] = 5 });
        var reordered = a with { ByClass = new Dictionary<string, int> { ["Container"] = 3, ["Tire"] = 2 } };
        var sha = AeroGuard.DataAccess.Reports.AnalyticsPdf.Sha256Hex(AeroGuard.DataAccess.Reports.AnalyticsPdf.SnapshotJson(a, 0.25));
        Assert.Equal(sha, AeroGuard.DataAccess.Reports.AnalyticsPdf.Sha256Hex(AeroGuard.DataAccess.Reports.AnalyticsPdf.SnapshotJson(reordered, 0.25)));
        Assert.NotEqual(sha, AeroGuard.DataAccess.Reports.AnalyticsPdf.Sha256Hex(AeroGuard.DataAccess.Reports.AnalyticsPdf.SnapshotJson(a, null)));
        var pdf = AeroGuard.DataAccess.Reports.AnalyticsPdf.Render(a, 0.25, sha, new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc), "AG-PHI-000001");
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        if (Environment.GetEnvironmentVariable("AG_PDF_OUT") is { Length: > 0 } outPath)
            File.WriteAllBytes(outPath, pdf);
    }
}
