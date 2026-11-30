namespace AeroGuard.Business.Common;

/// <summary>Stable public error codes. The API maps each to an HTTP status and ProblemDetails "code".</summary>
public enum ServiceError
{
    None = 0,
    Validation,            // 400 VALIDATION_FAILED
    LoginInvalid,          // 401 LOGIN_INVALID (uniform for every login failure)
    AuthenticationRequired,// 401 AUTHENTICATION_REQUIRED
    Forbidden,             // 403 FORBIDDEN (visible target, action not allowed)
    NotFound,              // 404 NOT_FOUND (invisible or unknown target)
    Conflict,              // 409 CONFLICT
    VersionConflict,       // 409 VERSION_CONFLICT (stale expectedVersion)
    InvalidState,          // 409 INVALID_STATE (lifecycle does not allow the action)
    IdempotencyConflict,   // 409 IDEMPOTENCY_CONFLICT (same key, different request)
    PayloadTooLarge,       // 413 MEDIA_TOO_LARGE
    UnsupportedMedia,      // 415 MEDIA_UNSUPPORTED (bytes are not an accepted format)
    InvalidMedia,          // 422 MEDIA_INVALID (truncated or corrupted)
    Unavailable,           // 503 SERVICE_UNAVAILABLE (a dependency such as the geocoder is down or switched off)
}

public record ServiceResult(ServiceError Error = ServiceError.None, string? Detail = null)
{
    public bool Succeeded => Error == ServiceError.None;
    public static ServiceResult Ok() => new();
    public static ServiceResult Fail(ServiceError error, string? detail = null) => new(error, detail);
}

/// <param name="CurrentVersion">On VersionConflict: the current version, only for targets the actor may still see.</param>
public record ServiceResult<T>(T? Value, ServiceError Error = ServiceError.None, string? Detail = null, string? CurrentVersion = null)
{
    public bool Succeeded => Error == ServiceError.None;
    public static ServiceResult<T> Ok(T value) => new(value);
    public static ServiceResult<T> Fail(ServiceError error, string? detail = null) => new(default, error, detail);
    public static ServiceResult<T> Stale(string currentVersion) =>
        new(default, ServiceError.VersionConflict, "The record was changed by someone else. Reload and retry.", currentVersion);
}
