using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Review;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Controllers;

/// <summary>S09 human review of AI detections and SPHI dispute resolution (SPH and PHI only). Routes are PROPOSED (S11 not frozen).</summary>
[ApiController]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class ReviewController(IReviewService reviews) : ControllerBase
{
    [HttpGet("api/v1/ai-jobs/{id:guid}/reviews")]
    public async Task<IActionResult> ForJob(Guid id, CancellationToken ct) =>
        From(await reviews.ListForJobAsync(User.GetUserId(), id, ct));

    [HttpPost("api/v1/detections/{id:long}/reviews")]
    public async Task<IActionResult> Submit(long id, SubmitDetectionReviewRequest request, CancellationToken ct) =>
        From(await reviews.SubmitAsync(User.GetUserId(), id, request, ct));

    [HttpGet("api/v1/ai-jobs/{id:guid}/source-reviews")]
    public async Task<IActionResult> SourcesForJob(Guid id, CancellationToken ct) =>
        From(await reviews.ListSourcesForJobAsync(User.GetUserId(), id, ct));

    [HttpPost("api/v1/analysis-attempts/{id:guid}/source-reviews")]
    public async Task<IActionResult> SubmitSource(Guid id, SubmitSourceReviewRequest request, CancellationToken ct) =>
        From(await reviews.SubmitSourceAsync(User.GetUserId(), id, request, ct));

    [HttpPost("api/v1/source-reviews/batch")]
    public async Task<IActionResult> SubmitSourceBatch(BatchSourceReviewRequest request, CancellationToken ct) =>
        From(await reviews.SubmitSourceBatchAsync(User.GetUserId(), request, ct));

    [HttpGet("api/v1/review-disputes")]
    public async Task<IActionResult> Disputes([FromQuery] string? state, CancellationToken ct) =>
        From(await reviews.ListDisputesAsync(User.GetUserId(), state, ct));

    [HttpGet("api/v1/review-disputes/{id:guid}")]
    public async Task<IActionResult> Dispute(Guid id, CancellationToken ct) =>
        From(await reviews.GetDisputeAsync(User.GetUserId(), id, ct));

    [HttpPost("api/v1/review-disputes/{id:guid}/resolution")]
    public async Task<IActionResult> Resolve(Guid id, ResolveDisputeRequest request, CancellationToken ct) =>
        From(await reviews.ResolveAsync(User.GetUserId(), id, request, ct));

    private IActionResult From<T>(Business.Common.ServiceResult<T> result) =>
        result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
}
