using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Reports;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Controllers;

public record GenerateReportRequest(string? Kind);

/// <summary>S10 Inspection reports V1: readiness, versions, generate DRAFT/FINAL, protected PDF download. SPH and PHI only.</summary>
[ApiController]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class ReportsController(IReportService reports) : ControllerBase
{
    [HttpGet("api/v1/missions/{code}/reports/readiness")]
    public async Task<IActionResult> Readiness(string code, CancellationToken ct)
    {
        var result = await reports.ReadinessAsync(User.GetUserId(), code, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("api/v1/missions/{code}/reports")]
    public async Task<IActionResult> List(string code, CancellationToken ct)
    {
        var result = await reports.ListAsync(User.GetUserId(), code, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPost("api/v1/missions/{code}/reports")]
    public async Task<IActionResult> Generate(string code, GenerateReportRequest request, CancellationToken ct)
    {
        var result = await reports.GenerateAsync(User.GetUserId(), code, request.Kind, ct);
        return result.Succeeded ? StatusCode(StatusCodes.Status201Created, result.Value) : ApiProblems.From(result);
    }

    [HttpGet("api/v1/reports/{id:guid}/pdf")]
    public async Task<IActionResult> Pdf(Guid id, CancellationToken ct)
    {
        var result = await reports.OpenPdfAsync(User.GetUserId(), id, ct);
        if (!result.Succeeded || result.Value is null)
            return ApiProblems.From(result);
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
    }
}
