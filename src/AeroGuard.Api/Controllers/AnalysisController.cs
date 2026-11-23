using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Analysis;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Controllers;

/// <summary>Manual AI jobs and their detections (SPH and PHI only). Routes are PROPOSED; the S11 contract is not frozen.</summary>
[ApiController]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class AnalysisController(IAnalysisService analysis) : ControllerBase
{
    [HttpPost("api/v1/flights/{code}/ai-jobs")]
    public async Task<IActionResult> Create(string code, CreateAnalysisJobRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken ct)
    {
        var result = await analysis.CreateJobAsync(User.GetUserId(), code, request, idempotencyKey, ct);
        if (!result.Succeeded)
            return ApiProblems.From(result);
        var (dto, replayed) = (result.Value!.Value, result.Value.Replayed);
        return replayed ? Ok(dto) : AcceptedAtAction(nameof(Get), new { id = dto.Id }, dto);
    }

    [HttpGet("api/v1/flights/{code}/ai-jobs")]
    public async Task<IActionResult> ListForFlight(string code, CancellationToken ct)
    {
        var result = await analysis.ListForFlightAsync(User.GetUserId(), code, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("api/v1/media/{id:guid}/ai-jobs")]
    public async Task<IActionResult> ListForMedia(Guid id, CancellationToken ct)
    {
        var result = await analysis.ListForMediaAsync(User.GetUserId(), id, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("api/v1/ai-jobs/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var result = await analysis.GetJobAsync(User.GetUserId(), id, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("api/v1/ai-jobs/{id:guid}/detections")]
    public async Task<IActionResult> Detections(Guid id, CancellationToken ct)
    {
        var result = await analysis.GetDetectionsAsync(User.GetUserId(), id, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPost("api/v1/ai-jobs/{id:guid}/retry-failed")]
    public async Task<IActionResult> RetryFailed(Guid id, CancellationToken ct)
    {
        var result = await analysis.RetryFailedAsync(User.GetUserId(), id, ct);
        return result.Succeeded ? Accepted(result.Value) : ApiProblems.From(result);
    }
}
