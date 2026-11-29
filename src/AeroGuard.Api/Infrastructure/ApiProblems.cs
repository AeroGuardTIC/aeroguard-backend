using AeroGuard.Business.Common;
using Microsoft.AspNetCore.Mvc;

namespace AeroGuard.Api.Infrastructure;

/// <summary>Maps service errors to RFC 7807 ProblemDetails with a stable machine-readable "code".</summary>
public static class ApiProblems
{
    public static ObjectResult From(ServiceError error, string? detail = null) => error switch
    {
        ServiceError.Validation => Create(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Validation failed", detail),
        // Uniform login failure: never reveal whether the account exists, is locked, disabled or pending.
        ServiceError.LoginInvalid => Create(StatusCodes.Status401Unauthorized, "LOGIN_INVALID", "Sign-in failed", "The identifier or password is incorrect."),
        ServiceError.AuthenticationRequired => Create(StatusCodes.Status401Unauthorized, "AUTHENTICATION_REQUIRED", "Authentication required", null),
        ServiceError.Forbidden => Create(StatusCodes.Status403Forbidden, "FORBIDDEN", "Forbidden", null),
        ServiceError.NotFound => Create(StatusCodes.Status404NotFound, "NOT_FOUND", "Not found", null),
        ServiceError.Conflict => Create(StatusCodes.Status409Conflict, "CONFLICT", "Conflict", detail),
        ServiceError.VersionConflict => Create(StatusCodes.Status409Conflict, "VERSION_CONFLICT", "Stale version", detail),
        ServiceError.InvalidState => Create(StatusCodes.Status409Conflict, "INVALID_STATE", "Not allowed in the current state", detail),
        ServiceError.IdempotencyConflict => Create(StatusCodes.Status409Conflict, "IDEMPOTENCY_CONFLICT", "Idempotency key reuse", detail),
        ServiceError.PayloadTooLarge => Create(StatusCodes.Status413PayloadTooLarge, "MEDIA_TOO_LARGE", "File too large", detail),
        ServiceError.UnsupportedMedia => Create(StatusCodes.Status415UnsupportedMediaType, "MEDIA_UNSUPPORTED", "Unsupported media", detail),
        ServiceError.InvalidMedia => Create(StatusCodes.Status422UnprocessableEntity, "MEDIA_INVALID", "Invalid media", detail),
        ServiceError.Unavailable => Create(StatusCodes.Status503ServiceUnavailable, "SERVICE_UNAVAILABLE", "Service unavailable", detail),
        _ => Create(StatusCodes.Status500InternalServerError, "INTERNAL_ERROR", "Unexpected error", null),
    };

    /// <summary>Error result for a typed service call; on a stale version, includes the current version the actor may see.</summary>
    public static ObjectResult From<T>(ServiceResult<T> result)
    {
        var response = From(result.Error, result.Detail);
        if (result.CurrentVersion is not null && response.Value is ProblemDetails problem)
            problem.Extensions["currentVersion"] = result.CurrentVersion;
        return response;
    }

    public static ObjectResult Create(int status, string code, string title, string? detail)
    {
        var problem = new ProblemDetails { Status = status, Title = title, Detail = detail };
        problem.Extensions["code"] = code;
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }

    /// <summary>Writes ProblemDetails from middleware/handlers (auth challenge, forbid, rate limit).</summary>
    public static async Task WriteAsync(HttpContext context, int status, string code, string title)
    {
        context.Response.StatusCode = status;
        var problem = new ProblemDetails { Status = status, Title = title };
        problem.Extensions["code"] = code;
        var service = context.RequestServices.GetRequiredService<IProblemDetailsService>();
        await service.WriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem });
    }
}
