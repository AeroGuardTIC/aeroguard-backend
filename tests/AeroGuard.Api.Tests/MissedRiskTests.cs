using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Dashboard;
using AeroGuard.Business.Reports;
using AeroGuard.Business.Review;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>
/// R4c (D12, I-7.6, migration #15 M-MR): optional missed-by-AI risk records on images/frames that HAVE AI boxes.
/// Disclosure only (D12.2 a), bound to the AI run (D12.1 a), no challenge record (D12.3 a). SYNTHETIC scripted engine:
/// 70-px-wide images get no box, 80-px-wide ones get one box (1,1)-(9,9).
/// </summary>
public class MissedRiskTests : AnalysisTestBase, IClassFixture<ScriptedAiFactory>
{
    private const int NoBoxWidth = 70, BoxWidth = 80, Height = 50;

    public MissedRiskTests(ScriptedAiFactory factory) : base(factory)
    {
        factory.Adapter.Provenance = InferenceProvenance.Real;
        factory.Adapter.Behavior = r => Task.FromResult(new InferenceResult(
            r.ImageWidth == NoBoxWidth ? [] : [new InferenceDetection(0, 0, "fixture-class", 0.9, 1, 1, 9, 9)], null, null));
    }

    private sealed record Arranged(Session Owner, string Mission, Guid JobId, Guid Boxed, Guid NoBox);

    /// <summary>One boxed image (its box reviewed CORRECT) and one no-box image (decided CORRECT): FINAL-ready evidence.</summary>
    private async Task<Arranged> ArrangeAsync()
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 61, NoBoxWidth, Height);
        await UploadPngAsync(owner, flight.Code, 91, BoxWidth, Height);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        var det = Assert.Single(await DetectionsAsync(owner, job.Id));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/detections/{det.Id}/reviews", new { verdict = "CORRECT", expectedVersion = 0 })).StatusCode);
        var noBox = Assert.Single((await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/ai-jobs/{job.Id}/source-reviews")).Content.ReadFromJsonAsync<List<SourceReviewsDto>>())!).AttemptId;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Post, $"/api/v1/analysis-attempts/{noBox}/source-reviews", new { verdict = "CORRECT", expectedVersion = 0 })).StatusCode);
        return new Arranged(owner, mission.Code, job.Id, det.AttemptId, noBox);
    }

    private Task<HttpResponseMessage> CreateAsync(Session s, Guid attemptId, string? comment, string? riskClass = null, object? box = null) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/analysis-attempts/{attemptId}/missed-risks", new { riskClass, comment, box });

    private Task<HttpResponseMessage> VersionAsync(Session s, Guid key, int expected, string? comment = null, bool withdraw = false, string? riskClass = null) =>
        SendAsync(s, HttpMethod.Post, $"/api/v1/missed-risks/{key}/versions", new { expectedVersion = expected, riskClass, comment, box = (object?)null, withdraw });

    private async Task<List<MissedRiskSourceDto>> ListAsync(Session s, Guid jobId)
    {
        var r = await SendAsync(s, HttpMethod.Get, $"/api/v1/ai-jobs/{jobId}/missed-risks");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<List<MissedRiskSourceDto>>())!;
    }

    private static async Task<MissedRiskSourceDto> Body(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<MissedRiskSourceDto>())!;
    }

    private async Task WithDbAsync(Func<AeroGuard.DataAccess.Data.AeroGuardDbContext, Task> action)
    {
        using var scope = Factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AeroGuard.DataAccess.Data.AeroGuardDbContext>());
    }

    private async Task<ReportReadinessDto> ReadinessAsync(Session s, string mission) =>
        (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/missions/{mission}/reports/readiness")).Content.ReadFromJsonAsync<ReportReadinessDto>())!;

    [Fact]
    public async Task A_missed_risk_on_a_boxed_frame_is_disclosed_counted_and_never_blocks_FINAL()
    {
        var a = await ArrangeAsync();
        var before = await ReadinessAsync(a.Owner, a.Mission);
        Assert.Empty(before.Blockers);
        Assert.DoesNotContain(before.Disclosures, d => d.Code == "MISSED_RISK");

        var target = Assert.Single(await ListAsync(a.Owner, a.JobId)); // only the boxed image is a target
        Assert.Equal((a.Boxed, BoxWidth, Height, 0), (target.AttemptId, target.ImageWidth, target.ImageHeight, target.Records.Count));

        var saved = await Body(await CreateAsync(a.Owner, a.Boxed, "  standing water in a bucket, right edge  ", "Artificial Container", new { xMin = 40, yMin = 10, xMax = 79.5, yMax = 49 }));
        var rec = Assert.Single(saved.Records);
        Assert.Equal((true, 1, "standing water in a bucket, right edge", "Artificial Container", false), (rec.IsMine, rec.Current.VersionNo, rec.Current.Comment, rec.Current.RiskClass, rec.Current.IsWithdrawn));
        Assert.Equal(new MissedRiskBox(40, 10, 79.5, 49), rec.Current.Box);

        var after = await ReadinessAsync(a.Owner, a.Mission);
        Assert.Empty(after.Blockers); // D12.2 (a): disclosure only
        Assert.Equal((1, 0), (after.Counts.MissedRiskRecorded, after.Counts.NoBoxMissedRisk));
        Assert.Contains(after.Disclosures, d => d.Code == "MISSED_RISK" && d.Text.Contains("other AI boxes"));
        Assert.Equal(1, (await (await SendAsync(a.Owner, HttpMethod.Get, "/api/v1/dashboard")).Content.ReadFromJsonAsync<DashboardDto>())!.MissedByAi);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/missions/{a.Mission}/reports", new { kind = "DRAFT" })).StatusCode);
        // FINAL by an SPHI of the unit who does not own the mission (C-04 4.4) is still allowed with the record present.
        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi));
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(sphi, HttpMethod.Post, $"/api/v1/missions/{a.Mission}/reports", new { kind = "FINAL" })).StatusCode);
        Assert.Equal(1, WithDb(db => db.OperationalAuditEvents.Count(e => e.Action == "MISSED_RISK_RECORDED" && e.Detail!.StartsWith(a.Boxed.ToString()))));
    }

    [Fact]
    public async Task A_rerun_does_not_carry_a_record_over_but_offers_it_for_reconfirmation()
    {
        var (owner, _, mission, flight) = await ArrangeFlightAsync();
        var media = await UploadPngAsync(owner, flight.Code, 92, BoxWidth, Height);
        var first = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(first.Id);
        var oldAttempt = Assert.Single(await ListAsync(owner, first.Id)).AttemptId;
        await Body(await CreateAsync(owner, oldAttempt, "water in a drain, top right", "Drain-Inlet"));
        Assert.Equal(1, (await ReadinessAsync(owner, mission.Code)).Counts.MissedRiskRecorded);

        var rerun = await CreateJobAsync(owner, flight.Code, new { selectionMode = "SINGLE", mediaIds = new[] { media.Id } });
        await DrainAsync(rerun.Id);
        Assert.Empty(await ListAsync(owner, first.Id)); // the old run is superseded: no longer a target
        var now = Assert.Single(await ListAsync(owner, rerun.Id));
        Assert.Empty(now.Records);
        var earlier = Assert.Single(now.EarlierRuns!);
        Assert.Equal(("water in a drain, top right", "Drain-Inlet"), (earlier.Current.Comment, earlier.Current.RiskClass));
        Assert.Equal(0, (await ReadinessAsync(owner, mission.Code)).Counts.MissedRiskRecorded); // not carried over

        var copied = await Body(await CreateAsync(owner, now.AttemptId, earlier.Current.Comment, earlier.Current.RiskClass));
        Assert.Single(copied.Records);
        Assert.Equal(1, (await ReadinessAsync(owner, mission.Code)).Counts.MissedRiskRecorded);
    }

    [Fact]
    public async Task Input_is_validated_and_only_a_current_boxed_run_is_a_target()
    {
        var a = await ArrangeAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(a.Owner, a.Boxed, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(a.Owner, a.Boxed, "ab")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(a.Owner, a.Boxed, new string('x', 1001))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(a.Owner, a.Boxed, "a tyre", "Puddle")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(a.Owner, a.Boxed, "a tyre", box: new { xMin = 10, yMin = 10, xMax = 81, yMax = 20 })).StatusCode); // outside 80 px
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(a.Owner, a.Boxed, "a tyre", box: new { xMin = 20, yMin = 10, xMax = 10, yMax = 20 })).StatusCode); // inverted
        var noBox = await CreateAsync(a.Owner, a.NoBox, "a tyre in the corner");
        Assert.Equal(HttpStatusCode.Conflict, noBox.StatusCode); // C-04 4.1 decision applies there instead
        Assert.Equal("INVALID_STATE", await CodeAsync(noBox));
        Assert.Equal(HttpStatusCode.NotFound, (await CreateAsync(a.Owner, Guid.NewGuid(), "a tyre in the corner")).StatusCode);
        Assert.Equal(0, WithDb(db => db.MissedRiskRecords.Count(r => r.AttemptId == a.Boxed || r.AttemptId == a.NoBox)));
        Assert.Equal(HttpStatusCode.OK, (await CreateAsync(a.Owner, a.Boxed, "other risk, no box", MissedRiskRules.Other)).StatusCode);
    }

    [Fact]
    public async Task Only_the_author_appends_versions_and_a_withdrawal_removes_the_disclosure()
    {
        var a = await ArrangeAsync();
        var key = Assert.Single((await Body(await CreateAsync(a.Owner, a.Boxed, "water in a tyre, bottom left"))).Records).RecordKey;

        var sphi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi)); // same unit, may review, is not the author
        Assert.Equal(HttpStatusCode.Forbidden, (await VersionAsync(sphi, key, 1, "not mine to change")).StatusCode);
        Assert.True(Assert.Single(Assert.Single(await ListAsync(sphi, a.JobId)).Records) is { IsMine: false, ReviewerPublicUid.Length: > 0 });

        var v2 = Assert.Single((await Body(await VersionAsync(a.Owner, key, 1, "water in a tyre, bottom left corner", riskClass: "Tire"))).Records);
        Assert.Equal((2, "Tire", 2), (v2.Current.VersionNo, v2.Current.RiskClass, v2.Versions.Count));
        var stale = await VersionAsync(a.Owner, key, 1, "lost update");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var withdrawn = Assert.Single((await Body(await VersionAsync(a.Owner, key, 2, withdraw: true))).Records);
        Assert.Equal((3, true, "water in a tyre, bottom left corner"), (withdrawn.Current.VersionNo, withdrawn.Current.IsWithdrawn, withdrawn.Current.Comment));
        var r = await ReadinessAsync(a.Owner, a.Mission);
        Assert.Equal(0, r.Counts.MissedRiskRecorded);
        Assert.DoesNotContain(r.Disclosures, d => d.Code == "MISSED_RISK");
        Assert.Equal(HttpStatusCode.Conflict, (await VersionAsync(a.Owner, key, 3, "revive")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await VersionAsync(a.Owner, Guid.NewGuid(), 1, "unknown")).StatusCode);
        Assert.Equal(3, WithDb(db => db.MissedRiskRecords.Count(x => x.RecordKey == key))); // history kept
    }

    [Fact]
    public async Task Viewers_other_units_and_closed_missions_cannot_record_and_rows_are_append_only()
    {
        var a = await ArrangeAsync();
        var viewerUser = await Factory.CreateUserAsync(RoleKeys.Phi);
        Assert.True((await SendAsync(a.Owner, HttpMethod.Post, $"/api/v1/missions/{a.Mission}/shares", new { uid = viewerUser.PublicUid, grant = "VIEWER" })).IsSuccessStatusCode);
        var viewer = await LoginAsync(viewerUser);
        Assert.Single(await ListAsync(viewer, a.JobId)); // a Viewer reads
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(viewer, a.Boxed, "viewer cannot write")).StatusCode);

        var foreign = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Sphi, unitCode: await Factory.CreateUnitAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(foreign, HttpMethod.Get, $"/api/v1/ai-jobs/{a.JobId}/missed-risks")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CreateAsync(foreign, a.Boxed, "other unit")).StatusCode);

        var key = Assert.Single((await Body(await CreateAsync(a.Owner, a.Boxed, "kept as evidence"))).Records).RecordKey;
        await Factory.SetMissionStateAsync(a.Mission, MissionState.Completed);
        Assert.Equal(HttpStatusCode.Conflict, (await CreateAsync(a.Owner, a.Boxed, "after completion")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await VersionAsync(a.Owner, key, 1, withdraw: true)).StatusCode);

        // Database guards: no UPDATE/DELETE (51060); a version keeps its run and author (51061).
        var update = await Assert.ThrowsAsync<SqlException>(() => WithDbAsync(db => db.Database.ExecuteSqlAsync($"UPDATE dbo.MissedRiskRecords SET Comment = N'changed' WHERE RecordKey = {key}")));
        Assert.Equal(51060, update.Number);
        var delete = await Assert.ThrowsAsync<SqlException>(() => WithDbAsync(db => db.Database.ExecuteSqlAsync($"DELETE FROM dbo.MissedRiskRecords WHERE RecordKey = {key}")));
        Assert.Equal(51060, delete.Number);
        var otherAuthor = viewerUser.Id;
        var hijack = await Assert.ThrowsAsync<SqlException>(() => WithDbAsync(db => db.Database.ExecuteSqlAsync(
            $"INSERT INTO dbo.MissedRiskRecords (RecordKey, VersionNo, AttemptId, ReviewerUserId, Comment, IsWithdrawn, CreatedAtUtc) VALUES ({key}, 2, {a.Boxed}, {otherAuthor}, N'hijack', 0, SYSUTCDATETIME())")));
        Assert.Equal(51061, hijack.Number);
        Assert.Equal(1, WithDb(db => db.MissedRiskRecords.Count(x => x.RecordKey == key)));
    }
}
