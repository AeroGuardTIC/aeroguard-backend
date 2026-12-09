using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Review;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Controllers;

/// <summary>R4c (D12, I-7.6): missed-by-AI risk records on images/frames that have AI boxes. Same roles and scope as reviewing.</summary>
[ApiController]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class MissedRiskController(IMissedRiskService missed) : ControllerBase
{
    [HttpGet("api/v1/ai-jobs/{id:guid}/missed-risks")]
    public async Task<IActionResult> ForJob(Guid id, CancellationToken ct) =>
        From(await missed.ListForJobAsync(User.GetUserId(), id, ct));

    [HttpPost("api/v1/analysis-attempts/{id:guid}/missed-risks")]
    public async Task<IActionResult> Create(Guid id, CreateMissedRiskRequest request, CancellationToken ct) =>
        From(await missed.CreateAsync(User.GetUserId(), id, request, ct));

    [HttpPost("api/v1/missed-risks/{recordKey:guid}/versions")]
    public async Task<IActionResult> AddVersion(Guid recordKey, MissedRiskVersionRequest request, CancellationToken ct) =>
        From(await missed.AddVersionAsync(User.GetUserId(), recordKey, request, ct));

    private IActionResult From<T>(Business.Common.ServiceResult<T> result) =>
        result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
}
