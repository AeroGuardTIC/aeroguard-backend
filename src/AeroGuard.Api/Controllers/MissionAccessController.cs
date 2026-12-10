using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Missions;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Controllers;

public record ShareRequest(string? Uid, string? Grant);

/// <summary>Mission sharing (S06), analytics (D66) and redacted activity (CR-AUDIT-01). SPH and PHI only; SA is account-only.</summary>
[ApiController]
[Route("api/v1/missions/{code}")]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class MissionAccessController(IShareService shares, IMissionInsightService insights) : ControllerBase
{
    [HttpGet("shares")]
    public async Task<IActionResult> Shares(string code, CancellationToken ct) => From(await shares.ListAsync(User.GetUserId(), code, ct));

    [HttpGet("share-candidates")]
    public async Task<IActionResult> Candidates(string code, CancellationToken ct) => From(await shares.CandidatesAsync(User.GetUserId(), code, ct));

    [HttpPost("shares")]
    public async Task<IActionResult> Grant(string code, ShareRequest request, CancellationToken ct) =>
        From(await shares.GrantAsync(User.GetUserId(), code, request.Uid, request.Grant, ct));

    [HttpDelete("shares/{uid}")]
    public async Task<IActionResult> Revoke(string code, string uid, CancellationToken ct)
    {
        var result = await shares.RevokeAsync(User.GetUserId(), code, uid, ct);
        return result.Succeeded ? NoContent() : ApiProblems.From(result.Error, result.Detail);
    }

    /// <summary>C06: analytics PDF (same readers as analytics); X-Snapshot-Sha256 = hash of the source analytics.</summary>
    [HttpGet("analytics/pdf")]
    public async Task<IActionResult> AnalyticsPdf(string code, CancellationToken ct)
    {
        var result = await insights.AnalyticsPdfAsync(User.GetUserId(), code, ct);
        if (!result.Succeeded || result.Value is null)
            return ApiProblems.From(result.Error, result.Detail);
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["X-Snapshot-Sha256"] = result.Value.SnapshotSha256;
        return File(result.Value.Content, "application/pdf", result.Value.FileName);
    }

    [HttpGet("analytics")]
    public async Task<IActionResult> Analytics(string code, CancellationToken ct) => From(await insights.AnalyticsAsync(User.GetUserId(), code, ct));

    [HttpGet("activity")]
    public async Task<IActionResult> Activity(string code, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        return From(await insights.ActivityAsync(User.GetUserId(), code, ct));
    }

    private IActionResult From<T>(Business.Common.ServiceResult<T> r) => r.Succeeded ? Ok(r.Value) : ApiProblems.From(r);
}

/// <summary>D49 in-app notifications of the signed-in account (any role).</summary>
[ApiController]
[Route("api/v1/notifications")]
public class NotificationsController(INotificationService notifications) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var result = await notifications.ListAsync(User.GetUserId(), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPost("{id:guid}/read")]
    public async Task<IActionResult> Read(Guid id, CancellationToken ct)
    {
        var result = await notifications.MarkReadAsync(User.GetUserId(), id, ct);
        return result.Succeeded ? NoContent() : ApiProblems.From(result.Error, result.Detail);
    }
}
