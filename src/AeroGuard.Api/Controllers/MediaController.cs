using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Common;
using AeroGuard.Business.Media;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace AeroGuard.Api.Controllers;

public record PlaybackUrlDto(string Url, DateTime ExpiresAtUtc);

/// <summary>Post-flight media intake and protected media/frame reads (SPH and PHI only).</summary>
[ApiController]
[Authorize(Roles = $"{RoleKeys.Sphi},{RoleKeys.Phi}")]
public class MediaController(IMediaService media, IOptions<MediaOptions> options) : ControllerBase
{
    /// <summary>multipart/form-data with one "file" part; streamed to storage (not buffered in memory).</summary>
    [HttpPost("api/v1/flights/{code}/media")]
    [DisableFormValueModelBinding]
    public async Task<IActionResult> Upload(string code, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken ct)
    {
        var limits = options.Value;
        var bodyLimit = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = Math.Max(limits.MaxImageBytes, limits.MaxVideoBytes) + 1_048_576; // + multipart overhead

        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(HeaderUtilities.RemoveQuotes(contentType.Boundary).Value))
            return ApiProblems.From(ServiceError.Validation, "Send multipart/form-data with a 'file' part.");

        var reader = new MultipartReader(HeaderUtilities.RemoveQuotes(contentType.Boundary).Value!, Request.Body);
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(ct)) is not null)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.IsFileDisposition() || !string.Equals(disposition.Name.Value, "file", StringComparison.Ordinal))
                continue;

            var fileName = disposition.FileNameStar.Value ?? disposition.FileName.Value;
            var result = await media.UploadAsync(User.GetUserId(), code, new UploadCommand(section.Body, fileName, idempotencyKey), ct);
            if (!result.Succeeded)
                return ApiProblems.From(result);
            var (dto, replayed) = (result.Value!.Value, result.Value.Replayed);
            return replayed ? Ok(dto) : CreatedAtAction(nameof(Get), new { id = dto.Id }, dto);
        }
        return ApiProblems.From(ServiceError.Validation, "No 'file' part was found.");
    }

    [HttpGet("api/v1/flights/{code}/media")]
    public async Task<IActionResult> ListForFlight(string code, CancellationToken ct)
    {
        var result = await media.ListForFlightAsync(User.GetUserId(), code, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("api/v1/media/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var result = await media.GetAsync(User.GetUserId(), id, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("api/v1/media/{id:guid}/content")]
    public async Task<IActionResult> Content(Guid id, CancellationToken ct) =>
        Stream(await media.OpenContentAsync(User.GetUserId(), id, ct));

    /// <summary>Short-lived URL for a &lt;video&gt;/&lt;img&gt; element, which cannot send the Bearer header.</summary>
    [HttpPost("api/v1/media/{id:guid}/playback-url")]
    public async Task<IActionResult> PlaybackUrl(Guid id, [FromServices] PlaybackTokens tokens, CancellationToken ct)
    {
        var visible = await media.GetAsync(User.GetUserId(), id, ct);
        if (!visible.Succeeded)
            return ApiProblems.From(visible);
        if (!Guid.TryParse(User.FindFirst(AeroGuardClaims.Session)?.Value, out var sessionId))
            return Unauthorized();
        var (token, expires) = tokens.Issue(id, User.GetUserId(), sessionId);
        return Ok(new PlaybackUrlDto($"/api/v1/media/{id}/stream?token={Uri.EscapeDataString(token)}", expires));
    }

    /// <summary>Range-capable media stream authorized by a playback token instead of the Bearer header.</summary>
    [AllowAnonymous]
    [HttpGet("api/v1/media/{id:guid}/stream")]
    public async Task<IActionResult> StreamWithToken(Guid id, [FromQuery] string? token, [FromServices] PlaybackTokens tokens,
        [FromServices] AeroGuard.Business.Auth.IAuthService auth, CancellationToken ct)
    {
        var holder = tokens.Validate(token, id);
        if (holder is null || !await auth.IsSessionActiveAsync(holder.Value.UserId, holder.Value.SessionId, ct))
            return ApiProblems.From(ServiceResult<MediaContent>.Fail(ServiceError.NotFound));
        return Stream(await media.OpenContentAsync(holder.Value.UserId, id, ct));
    }

    [HttpGet("api/v1/media/{id:guid}/frames")]
    public async Task<IActionResult> Frames(Guid id, CancellationToken ct)
    {
        var result = await media.ListFramesAsync(User.GetUserId(), id, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    [HttpGet("api/v1/frames/{id:guid}/content")]
    public async Task<IActionResult> FrameContent(Guid id, CancellationToken ct) =>
        Stream(await media.OpenFrameAsync(User.GetUserId(), id, ct));

    [HttpPost("api/v1/media/{id:guid}/extract-frames")]
    public async Task<IActionResult> RequestExtraction(Guid id, CancellationToken ct)
    {
        var result = await media.RequestExtractionAsync(User.GetUserId(), id, ct);
        return result.Succeeded ? Accepted(result.Value) : ApiProblems.From(result);
    }

    [HttpPost("api/v1/media/{id:guid}/remove-duplicate")]
    public async Task<IActionResult> RemoveDuplicate(Guid id, RemoveDuplicateCommand request, CancellationToken ct)
    {
        var result = await media.RemoveDuplicateAsync(User.GetUserId(), id, request, ct);
        return result.Succeeded ? Ok(result.Value) : ApiProblems.From(result);
    }

    private IActionResult Stream(ServiceResult<MediaContent> result)
    {
        if (!result.Succeeded || result.Value is null)
            return ApiProblems.From(result);
        // Protected evidence: never cached by shared caches, never content-sniffed.
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(result.Value.Content, result.Value.ContentType, result.Value.FileName, enableRangeProcessing: true);
    }
}

/// <summary>Prevents MVC from buffering the multipart body before the action streams it.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DisableFormValueModelBindingAttribute : Attribute, Microsoft.AspNetCore.Mvc.Filters.IResourceFilter
{
    public void OnResourceExecuting(Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext context)
    {
        var factories = context.ValueProviderFactories;
        factories.RemoveType<FormValueProviderFactory>();
        factories.RemoveType<FormFileValueProviderFactory>();
        factories.RemoveType<JQueryFormValueProviderFactory>();
    }

    public void OnResourceExecuted(Microsoft.AspNetCore.Mvc.Filters.ResourceExecutedContext context) { }
}
