using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Accounts;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Controllers;

public record CreateSphiRequest(string? FullName, string? Email, string? OrganizationUnitCode);
public record CreatePhiRequest(string? FullName, string? Email);
public record PromoteRequest(string? Reason);

[ApiController]
[Route("api/v1/accounts")]
public class AccountsController(IAccountService accounts) : ControllerBase
{
    [HttpPost("sphi")]
    [Authorize(Roles = RoleKeys.SuperAdmin)]
    public async Task<IActionResult> CreateSphi(CreateSphiRequest request, CancellationToken ct)
    {
        var result = await accounts.CreateSphiAsync(User.GetUserId(),
            new CreateSphiCommand(request.FullName ?? "", request.Email ?? "", request.OrganizationUnitCode ?? ""), ct);
        return Created(result);
    }

    [HttpPost("phi")]
    [Authorize(Roles = RoleKeys.Sphi)]
    public async Task<IActionResult> CreatePhi(CreatePhiRequest request, CancellationToken ct)
    {
        var result = await accounts.CreatePhiAsync(User.GetUserId(), new CreatePhiCommand(request.FullName ?? "", request.Email), ct);
        return Created(result);
    }

    [HttpPost("{publicUid}/promote-to-sphi")]
    [Authorize(Roles = RoleKeys.SuperAdmin)]
    public async Task<IActionResult> Promote(string publicUid, PromoteRequest request, CancellationToken ct)
    {
        var result = await accounts.PromoteToSphiAsync(User.GetUserId(), new PromoteCommand(publicUid, request.Reason ?? ""), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result.Error, result.Detail);
    }

    [HttpGet("{publicUid}")]
    public async Task<IActionResult> Get(string publicUid, CancellationToken ct)
    {
        var result = await accounts.GetAsync(User.GetUserId(), publicUid, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result.Error, result.Detail);
    }

    private IActionResult Created(Business.Common.ServiceResult<CreatedAccount> result)
    {
        if (!result.Succeeded || result.Value is null)
            return ApiProblems.From(result.Error, result.Detail);
        // The temporary secret appears only in this originating response (D57); never cache it.
        Response.Headers.CacheControl = "no-store";
        var a = result.Value;
        return StatusCode(StatusCodes.Status201Created, new { a.PublicUid, a.RoleKey, a.TemporaryPassword });
    }
}
