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
}

public record ServiceResult(ServiceError Error = ServiceError.None, string? Detail = null)
{
    public bool Succeeded => Error == ServiceError.None;
    public static ServiceResult Ok() => new();
    public static ServiceResult Fail(ServiceError error, string? detail = null) => new(error, detail);
}

public record ServiceResult<T>(T? Value, ServiceError Error = ServiceError.None, string? Detail = null)
{
    public bool Succeeded => Error == ServiceError.None;
    public static ServiceResult<T> Ok(T value) => new(value);
    public static ServiceResult<T> Fail(ServiceError error, string? detail = null) => new(default, error, detail);
}
