using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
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
    public async Task Draft_is_always_possible_MOCK_never_reaches_FINAL_and_versions_are_immutable_PDFs()
    {
        var (owner, mission, _, detections) = await ArrangeAsync();
        var before = await ReadinessAsync(owner, mission.Code);
        Assert.True(before.CanGenerateDraft);
        Assert.False(before.CanGenerateFinal);
        Assert.Contains(before.Blockers, b => b.Code == "NOT_REVIEWED");
        Assert.Contains(before.Blockers, b => b.Code == "MOCK");   // C-04 4.3
        Assert.DoesNotContain(before.Disclosures, d => d.Code == "D35_V1"); // C-04 4.1 replaced the V1 disclosure

        Assert.False(before.CanSignOffFinal); // C-04 4.4: the owner prepares; it never signs off FINAL
        Assert.Equal(HttpStatusCode.Forbidden, (await GenerateAsync(owner, mission.Code, "FINAL")).StatusCode);
        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        Assert.True((await ReadinessAsync(sphi, mission.Code)).CanSignOffFinal);
        var refused = await GenerateAsync(sphi, mission.Code, "FINAL"); // an eligible signatory is still refused while evidence is not ready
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
        var output = Environment.GetEnvironmentVariable("AEROGUARD_PDF_PREVIEW_DIR");
        if (!string.IsNullOrWhiteSpace(output))
        {
            Directory.CreateDirectory(output);
            await File.WriteAllBytesAsync(Path.Combine(output, "api-draft.pdf"), bytes);
        }

        // Every finding reviewed: MOCK is the only blocker left, and the backend still refuses FINAL (C-04 4.3).
        await ReviewAllAsync(owner, detections);
        var reviewed = await ReadinessAsync(owner, mission.Code);
        Assert.False(reviewed.CanGenerateFinal);
        Assert.Equal(["MOCK"], reviewed.Blockers.Select(b => b.Code));
        Assert.Equal(HttpStatusCode.Conflict, (await GenerateAsync(sphi, mission.Code, "FINAL")).StatusCode);
        var draft2 = await GenerateAsync(owner, mission.Code, "DRAFT");
        Assert.Equal(HttpStatusCode.Created, draft2.StatusCode);
        var f2 = (await draft2.Content.ReadFromJsonAsync<ReportDto>())!;
        Assert.Equal((2, "DRAFT", true), (f2.VersionNo, f2.Kind, f2.ContainsMock));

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
    public async Task Single_SPHI_rule_the_only_SPHI_who_reviewed_cannot_resolve_so_the_dispute_stays_open_and_FINAL_stays_blocked() // C-06
    {
        var unit = await Factory.CreateUnitAsync();
        var (owner, mission, _, detections) = await ArrangeAsync(unit);
        await ReviewAllAsync(owner, detections);
        var only = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: unit)); // the unit's only SPHI
        await ReviewAsync(only, detections[0].Id, "FALSE_POSITIVE", 0);
        var queue = (await (await SendAsync(only, HttpMethod.Get, "/api/v1/review-disputes?state=Open")).Content.ReadFromJsonAsync<List<Business.Review.DisputeDto>>())!;
        var dispute = Assert.Single(queue, d => d.DetectionId == detections[0].Id);
        Assert.True(dispute.CallerReviewed);
        var self = await SendAsync(only, HttpMethod.Post, $"/api/v1/review-disputes/{dispute.Id}/resolution",
            new { effectiveVerdict = "CORRECT", reason = "my own call", expectedVersion = dispute.Version });
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode); // no self-resolution, and nothing resolves it automatically
        // An SPHI of another unit cannot even see it (cross-unit review needs your separate authorization).
        var foreign = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(foreign, HttpMethod.Get, $"/api/v1/review-disputes/{dispute.Id}")).StatusCode);
        var r = await ReadinessAsync(only, mission.Code);
        Assert.Equal(1, r.Counts.OpenDisputes);
        Assert.Contains(r.Blockers, b => b.Code == "OPEN_DISPUTE");
        Assert.False(r.CanGenerateFinal);
        Assert.Equal(HttpStatusCode.Conflict, (await GenerateAsync(only, mission.Code, "FINAL")).StatusCode);
    }

    [Fact]
    public async Task A_failed_item_blocks_FINAL() // C-04 4.2 (was a disclosure in report V1)
    {
        var (owner, mission, flight, detections) = await ArrangeAsync(failedItem: true);
        await ReviewAllAsync(owner, detections);
        var r = await ReadinessAsync(owner, mission.Code);
        Assert.Equal(1, r.Counts.SourcesFailed);
        Assert.Contains(r.Blockers, b => b.Code == "AI_FAILED");
        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        Assert.Equal(HttpStatusCode.Conflict, (await GenerateAsync(sphi, mission.Code, "FINAL")).StatusCode);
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

/// <summary>C-04 4.2/4.3: the FINAL path needs non-MOCK output. A SYNTHETIC scripted double labelled REAL stands in for a
/// real engine here (gating only; no model runs and nothing here claims real AI results).</summary>
public class ReportFinalTests : AnalysisTestBase, IClassFixture<ScriptedAiFactory>
{
    public ReportFinalTests(ScriptedAiFactory factory) : base(factory)
    {
        factory.Adapter.Provenance = Models.Enums.InferenceProvenance.Real;
        factory.Adapter.Behavior = _ => Task.FromResult(new Business.Analysis.InferenceResult(
            [new Business.Analysis.InferenceDetection(0, 0, "fixture-class", 0.9, 1, 1, 9, 9)], null, null));
    }

    private async Task<ReportReadinessDto> ReadinessAsync(Session s, string mission) =>
        (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/missions/{mission}/reports/readiness")).Content.ReadFromJsonAsync<ReportReadinessDto>())!;

    private Task<HttpResponseMessage> GenerateAsync(Session s, string mission, string kind) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{mission}/reports", new { kind });

    /// <summary>A mission owned by a <paramref name="role"/> of <paramref name="unit"/>, every REAL-labelled finding reviewed CORRECT.</summary>
    private async Task<(Session Owner, MissionDto Mission)> ReviewedMissionAsync(string? unit = null, string role = RoleKeys.Phi, bool corrected = false)
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync(unit, role);
        await UploadPngAsync(owner, flight.Code, 111, 80, 60);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        foreach (var d in await DetectionsAsync(owner, job.Id))
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/detections/{d.Id}/reviews",
                new { verdict = corrected ? "WRONG_CLASS" : "CORRECT", expectedVersion = 0,
                    correctedClassId = corrected ? (int?)3 : null, comment = corrected ? "Synthetic tire correction" : null })).StatusCode);
        return (owner, mission);
    }

    [Fact]
    public async Task Reviewed_non_MOCK_evidence_reaches_FINAL_only_through_an_independent_SPHI_sign_off_and_an_empty_flight_blocks_it_again()
    {
        var (owner, mission) = await ReviewedMissionAsync(corrected: true);
        var ready = await ReadinessAsync(owner, mission.Code);
        Assert.Empty(ready.Blockers);
        Assert.Equal((false, false), (ready.CanSignOffFinal, ready.CanGenerateFinal)); // C-04 4.4: the PHI owner prepares only
        Assert.Equal(HttpStatusCode.Forbidden, (await GenerateAsync(owner, mission.Code, "FINAL")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await GenerateAsync(owner, mission.Code, "DRAFT")).StatusCode);

        var sphiUser = await Factory.CreateUserAsync(RoleKeys.Sphi);
        var sphi = await LoginAsync(sphiUser);
        var signer = await ReadinessAsync(sphi, mission.Code);
        Assert.Equal((true, true), (signer.CanSignOffFinal, signer.CanGenerateFinal));
        var final = await GenerateAsync(sphi, mission.Code, "FINAL");
        Assert.Equal(HttpStatusCode.Created, final.StatusCode);
        var f = (await final.Content.ReadFromJsonAsync<ReportDto>())!;
        Assert.Equal(("FINAL", false, sphiUser.PublicUid), (f.Kind, f.ContainsMock, f.CreatedByPublicUid));
        var report = WithDb(db => db.InspectionReports.Single(r => r.Id == f.Id));
        using var manifest = JsonDocument.Parse(report.SourceJson);
        var source = manifest.RootElement.GetProperty("flights")[0].GetProperty("sources")[0];
        var mediaId = source.GetProperty("MediaId").GetGuid();
        var mediaHash = WithDb(db => db.MediaAssets.Single(m => m.Id == mediaId).Sha256);
        Assert.Equal(Convert.ToHexStringLower(mediaHash), source.GetProperty("FileSha256").GetString());
        var finding = source.GetProperty("detections")[0];
        Assert.Equal("WrongClass", finding.GetProperty("effective").GetString());
        Assert.Equal("Tire", finding.GetProperty("reviews")[0].GetProperty("CorrectedClassName").GetString());
        using var downloaded = await SendAsync(owner, HttpMethod.Get, $"/api/v1/reports/{f.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, downloaded.StatusCode);
        Assert.Equal("application/pdf", downloaded.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"AeroGuard-{f.Code}.pdf", downloaded.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        var pdf = await downloaded.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(pdf, 0, 5));
        Assert.Equal(report.Sha256, SHA256.HashData(pdf));
        Assert.Equal(report.SizeBytes, pdf.LongLength);
        var output = Environment.GetEnvironmentVariable("AEROGUARD_PDF_PREVIEW_DIR");
        if (!string.IsNullOrWhiteSpace(output))
        {
            Directory.CreateDirectory(output);
            await File.WriteAllBytesAsync(Path.Combine(output, "api-final.pdf"), pdf);
        }
        // Traceable: the audit event names the signing SPHI and marks the sign-off.
        var audit = WithDb(db => db.OperationalAuditEvents.Where(e => e.Action == "INSPECTION_REPORT_GENERATED" && e.Detail!.StartsWith(f.Code + " FINAL"))
            .Select(e => new { e.ActorUserId, e.Detail }).Single());
        Assert.Equal(sphiUser.Id, audit.ActorUserId);
        Assert.EndsWith("SPHI-SIGN-OFF", audit.Detail);

        // C-04 4.2: a new flight with no evidence blocks the next FINAL, also for the signatory.
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/flights", new { notes = "no evidence yet" })).StatusCode);
        Assert.Equal(["EMPTY_FLIGHT"], (await ReadinessAsync(sphi, mission.Code)).Blockers.Select(b => b.Code));
        Assert.Equal(HttpStatusCode.Conflict, (await GenerateAsync(sphi, mission.Code, "FINAL")).StatusCode);
    }

    [Fact]
    public async Task An_SPHI_never_signs_off_its_own_mission_and_a_unit_whose_only_SPHI_owns_it_has_no_FINAL() // Abi 29 Nov item 4
    {
        var unit = await Factory.CreateUnitAsync();
        var (owner, mission) = await ReviewedMissionAsync(unit, RoleKeys.Sphi);
        var own = await ReadinessAsync(owner, mission.Code);
        Assert.Empty(own.Blockers);
        Assert.Equal((false, false), (own.CanSignOffFinal, own.CanGenerateFinal));
        Assert.Equal(HttpStatusCode.Forbidden, (await GenerateAsync(owner, mission.Code, "FINAL")).StatusCode);
        // No other SPHI in the unit, and an SPHI of another unit cannot see the mission: FINAL stays blocked.
        var foreign = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        Assert.Equal(HttpStatusCode.NotFound, (await GenerateAsync(foreign, mission.Code, "FINAL")).StatusCode);

        // A second SPHI of the unit can sign off.
        var second = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: unit));
        Assert.True((await ReadinessAsync(second, mission.Code)).CanGenerateFinal);
        Assert.Equal(HttpStatusCode.Created, (await GenerateAsync(second, mission.Code, "FINAL")).StatusCode);
    }
}

/// <summary>C-04 4.2/4.3 rule table, on the production ReportReadiness.Evaluate (no database).</summary>
public class ReportReadinessRuleTests
{
    private static ReadinessCounts Counts(int failed = 0, int framesFailed = 0, int emptyFlights = 0, int mock = 0, int noBoxes = 0) =>
        new(Flights: 1 + emptyFlights, FlightsWithoutEvidence: emptyFlights, Sources: 2, SourcesAnalysed: 2 - failed, SourcesFailed: failed,
            SourcesInProgress: 0, SourcesNotAnalysed: 0, SourcesWithoutBoxes: noBoxes, VideosExtracting: 0, VideosExtractionFailed: framesFailed,
            Detections: 1, DetectionsResolved: 1, DetectionsNotReviewed: 0, DetectionsUnsure: 0, OpenDisputes: 0,
            MockDetections: mock, RealDetections: 1 - mock, MockSources: mock);

    [Fact]
    public void Failures_empty_flights_and_MOCK_block_FINAL_while_no_box_frames_stay_disclosed()
    {
        Assert.Empty(ReportReadiness.Evaluate(Counts()).Blockers);
        var (blockers, disclosures) = ReportReadiness.Evaluate(Counts(failed: 1, framesFailed: 1, emptyFlights: 1, mock: 1, noBoxes: 1));
        Assert.Equal(["AI_FAILED", "FRAMES_FAILED", "EMPTY_FLIGHT", "MOCK"], blockers.Select(b => b.Code));
        Assert.Equal(["NO_BOXES"], disclosures.Select(d => d.Code));
    }
}
