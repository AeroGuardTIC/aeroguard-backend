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
public record AccountStatusRequest(string? Status, string? Reason);
public record AssistedResetRequest(string? VerificationMethod, string? Reference);
public record PhiTransferRequest(string? UnitCode, string? Reason);
public record OfficerEmailCorrectionRequest(string? Email, string? VerificationMethod, string? Reference);

[ApiController]
[Route("api/v1/accounts")]
public class AccountsController(IAccountService accounts, AeroGuard.Business.Auth.IAccountRecoveryService recovery) : ControllerBase
{
    [HttpPost("sphi")]
    [Authorize(Roles = RoleKeys.SuperAdmin)]
    public async Task<IActionResult> CreateSphi(CreateSphiRequest request, CancellationToken ct)
    {
        var result = await accounts.CreateSphiAsync(User.GetUserId(),
            new CreateSphiCommand(request.FullName ?? "", request.Email ?? "", request.OrganizationUnitCode ?? ""), ct);
        return await CreatedAsync(result, ct);
    }

    [HttpPost("phi")]
    [Authorize(Roles = RoleKeys.Sphi)]
    public async Task<IActionResult> CreatePhi(CreatePhiRequest request, CancellationToken ct)
    {
        var result = await accounts.CreatePhiAsync(User.GetUserId(), new CreatePhiCommand(request.FullName ?? "", request.Email), ct);
        return await CreatedAsync(result, ct);
    }

    /// <summary>R7 (DEC-B2): units for the SA's Create SPHI form. Code and name only; creation still validates the code.</summary>
    [HttpGet("/api/v1/org-units")]
    [Authorize(Roles = $"{RoleKeys.SuperAdmin},{RoleKeys.Sphi}")]
    public async Task<IActionResult> OrgUnits(CancellationToken ct)
    {
        var result = await accounts.ListOrganizationUnitsAsync(User.GetUserId(), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet]
    [Authorize(Roles = $"{RoleKeys.SuperAdmin},{RoleKeys.Sphi}")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var result = await accounts.ListAsync(User.GetUserId(), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpPost("{publicUid}/status")]
    [Authorize(Roles = $"{RoleKeys.SuperAdmin},{RoleKeys.Sphi}")]
    public async Task<IActionResult> SetStatus(string publicUid, AccountStatusRequest request, CancellationToken ct)
    {
        var result = await accounts.SetStatusAsync(User.GetUserId(), publicUid, request.Status, request.Reason, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    /// <summary>The temporary password appears in this response only (D57).</summary>
    [HttpPost("{publicUid}/reset")]
    [Authorize(Roles = $"{RoleKeys.SuperAdmin},{RoleKeys.Sphi}")]
    public async Task<IActionResult> Reset(string publicUid, AssistedResetRequest? request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var result = await accounts.ResetAsync(User.GetUserId(), publicUid, request?.VerificationMethod, request?.Reference, ct);
        return result.Succeeded ? Ok(new { result.Value!.PublicUid, result.Value.RoleKey, result.Value.TemporaryPassword }) : ApiProblems.From(result);
    }

    /// <summary>D22/D16/D24: the PHI's supervising SPHI moves it to another unit (sessions end, old-unit access ends).</summary>
    [HttpPost("{publicUid}/transfer")]
    [Authorize(Roles = RoleKeys.Sphi)]
    public async Task<IActionResult> Transfer(string publicUid, PhiTransferRequest? request, CancellationToken ct)
    {
        var result = await accounts.TransferPhiAsync(User.GetUserId(), publicUid, request?.UnitCode, request?.Reason, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    /// <summary>F-plan #8: officer-assisted correction of an unverified address. The address stays unverified.</summary>
    [HttpPost("{publicUid}/email")]
    [Authorize(Roles = $"{RoleKeys.SuperAdmin},{RoleKeys.Sphi}")]
    public async Task<IActionResult> CorrectEmail(string publicUid, OfficerEmailCorrectionRequest? request, CancellationToken ct)
    {
        var result = await accounts.CorrectEmailAsync(User.GetUserId(), publicUid, request?.Email, request?.VerificationMethod, request?.Reference, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("/api/v1/account-audit")]
    [Authorize(Roles = RoleKeys.SuperAdmin)]
    public async Task<IActionResult> Audit(CancellationToken ct)
    {
        var result = await accounts.AuditAsync(User.GetUserId(), ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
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

    private async Task<IActionResult> CreatedAsync(Business.Common.ServiceResult<CreatedAccount> result, CancellationToken ct)
    {
        if (!result.Succeeded || result.Value is null)
            return ApiProblems.From(result.Error, result.Detail);
        // The temporary secret appears only in this originating response (D57); never cache it.
        Response.Headers.CacheControl = "no-store";
        var a = result.Value;
        // Option C (Abi-approved): also mail UserID + temporary password + sign-in link to the address on the new account.
        // Best effort; the account already exists and the secret is still shown here once.
        var mailed = false;
        try { mailed = (await recovery.SendAccountCreatedMailAsync(a.Id, a.TemporaryPassword, ct)).Succeeded; }
        catch (Exception ex) when (ex is not OperationCanceledException) { mailed = false; }
        return StatusCode(StatusCodes.Status201Created, new { a.PublicUid, a.RoleKey, a.TemporaryPassword, CredentialMailQueued = mailed });
    }
}
