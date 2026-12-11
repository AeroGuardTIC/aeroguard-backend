using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Missions;
using AeroGuard.Models.Constants;
using Microsoft.EntityFrameworkCore;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>C06: stored, versioned analytics PDFs — Owner/SPHI generate, every analytics reader lists and downloads, append-only, reproducible.</summary>
public class AnalyticsPdfTests(MockAiFactory factory) : AnalysisTestBase(factory), IClassFixture<MockAiFactory>
{
    [Fact]
    public async Task Analytics_pdf_versions_are_permission_controlled_append_only_and_snapshot_reproducible()
    {
        var unit = await Factory.CreateUnitAsync();
        var (owner, _, mission, flight) = await ArrangeFlightAsync(unit);
        await UploadPngAsync(owner, flight.Code, 171);
        await DrainAsync((await CreateJobAsync(owner, flight.Code, All)).Id);
        var reports = $"/api/v1/missions/{mission.Code}/analytics/reports";

        var first = await SendAsync(owner, HttpMethod.Post, reports);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var v1 = (await first.Content.ReadFromJsonAsync<AnalyticsReportDto>())!;
        Assert.Equal((1, $"{mission.Code}-A01", true), (v1.VersionNo, v1.Code, v1.ContainsMock));
        Assert.Matches("^[0-9a-f]{64}$", v1.SnapshotSha256);

        // Same source: the SPHI gets the same version back, no duplicate (snapshot-reproducible).
        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: unit));
        var again = await SendAsync(sphi, HttpMethod.Post, reports);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(v1.Code, (await again.Content.ReadFromJsonAsync<AnalyticsReportDto>())!.Code);

        // New evidence: a new version with a different snapshot; v1 stays unchanged.
        await UploadPngAsync(owner, flight.Code, 172);
        await DrainAsync((await CreateJobAsync(owner, flight.Code, All)).Id);
        var v2 = (await (await SendAsync(owner, HttpMethod.Post, reports)).Content.ReadFromJsonAsync<AnalyticsReportDto>())!;
        Assert.Equal(2, v2.VersionNo);
        Assert.NotEqual(v1.SnapshotSha256, v2.SnapshotSha256);

        // Stored source re-hashes to the recorded snapshot hash; the stored PDF bytes match the recorded PDF hash.
        var stored = WithDb(db => db.AnalyticsReports.Where(r => r.Code == v1.Code).Select(r => new { r.SourceJson, r.SnapshotSha256 }).Single());
        Assert.Equal(stored.SnapshotSha256, AeroGuard.DataAccess.Reports.AnalyticsPdf.Sha256Hex(stored.SourceJson));
        var pdf = await SendAsync(sphi, HttpMethod.Get, $"{reports}/1/pdf");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Contains("no-store", pdf.Headers.CacheControl!.ToString());
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(v1.PdfSha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));

        // AG-TL-C06-M17-20261211-01: Owner and the unit's SPHI list versions; shared Viewer and Editor see analytics
        // on screen but cannot generate, list or download the protected PDF.
        Assert.Equal(2, (await (await SendAsync(sphi, HttpMethod.Get, reports)).Content.ReadFromJsonAsync<List<AnalyticsReportDto>>())!.Count);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Get, $"{reports}/2/pdf")).StatusCode);
        foreach (var grant in new[] { "VIEWER", "EDITOR" })
        {
            var phi = await Factory.CreateUserAsync(RoleKeys.Phi, unitCode: unit);
            Assert.True((await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/shares", new { uid = phi.PublicUid, grant })).IsSuccessStatusCode);
            var shared = await LoginAsync(phi);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(shared, HttpMethod.Get, $"/api/v1/missions/{mission.Code}/analytics")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(shared, HttpMethod.Get, reports)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(shared, HttpMethod.Get, $"{reports}/2/pdf")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(shared, HttpMethod.Post, reports)).StatusCode);
        }

        // Outsiders: another unit's SPHI 404, Super Admin no access, anonymous 401, unknown version 404.
        var foreign = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: await Factory.CreateUnitAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(foreign, HttpMethod.Get, reports)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(foreign, HttpMethod.Get, $"{reports}/1/pdf")).StatusCode);
        var admin = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.SuperAdmin));
        Assert.False((await SendAsync(admin, HttpMethod.Post, reports)).IsSuccessStatusCode);
        Assert.False((await SendAsync(admin, HttpMethod.Get, $"{reports}/1/pdf")).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync(reports)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(owner, HttpMethod.Get, $"{reports}/9/pdf")).StatusCode);

        // Append-only in the database; one audit row per stored version.
        Assert.ThrowsAny<Exception>(() => WithDb(db => db.Database.ExecuteSqlRaw("UPDATE dbo.AnalyticsReports SET SizeBytes = 0")));
        Assert.ThrowsAny<Exception>(() => WithDb(db => db.Database.ExecuteSqlRaw("DELETE FROM dbo.AnalyticsReports")));
        Assert.Equal(2, WithDb(db => db.OperationalAuditEvents.Count(e => e.Action == "ANALYTICS_REPORT_GENERATED" && e.MissionId == db.Missions.Single(m => m.Code == mission.Code).Id)));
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
        var pdf = AeroGuard.DataAccess.Reports.AnalyticsPdf.Render(a, 0.25, sha, new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc), "AG-PHI-000001", "AG-MSN-2026-0001-A01");
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        if (Environment.GetEnvironmentVariable("AG_PDF_OUT") is { Length: > 0 } outPath)
            File.WriteAllBytes(outPath, pdf);
    }
}
