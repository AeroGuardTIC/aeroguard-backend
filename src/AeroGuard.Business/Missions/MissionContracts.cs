using AeroGuard.Business.Common;

namespace AeroGuard.Business.Missions;

public record MissionDto(
    string Code, string Name, string LocationName, DateOnly MissionDate, string? Notes, string State,
    string OrganizationUnitCode, string CreatedByPublicUid, bool IsOwner,
    DateTime CreatedAtUtc, DateTime UpdatedAtUtc, DateTime StateChangedAtUtc, int FlightCount, string Version,
    string Access, // OWNER / SUPERVISOR / EDITOR / VIEWER (S06 §06.3)
    LocationDto? Location = null, // migration #9 / D1; null = "Location unavailable"
    int? InspectionRadiusM = null); // migration #13 / R11; null = not set (the configured warning radius applies)

public record FlightDto(
    string Code, string MissionCode, int FlightNo, string? Name, string State, string? Notes, DateTime? CapturedAtUtc,
    string CreatedByPublicUid, DateTime CreatedAtUtc, DateTime UpdatedAtUtc, DateTime StateChangedAtUtc, string Version,
    LocationDto? Site = null, // migration #9 / D1 flight site; null = none recorded
    double? SiteOutsideKm = null, string? SiteOverrideReason = null); // set only while the site lies beyond the warning radius

public record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

/// <param name="Replayed">True when an Idempotency-Key matched an earlier identical request.</param>
public record Created<T>(T Value, bool Replayed);

public record CreateMissionCommand(string? Name, string? LocationName, DateOnly? MissionDate, string? Notes, string? IdempotencyKey, LocationInput? Location = null, int? InspectionRadiusM = null);
public record UpdateMissionCommand(string? Name, string? LocationName, DateOnly? MissionDate, string? Notes, string? ExpectedVersion, LocationInput? Location = null, int? InspectionRadiusM = null);
public record TransitionCommand(string? TargetState, string? Reason, string? ExpectedVersion);
public record CreateFlightCommand(string? Name, string? Notes, string? IdempotencyKey, LocationInput? Site = null, string? SiteOverrideReason = null);
public record UpdateFlightCommand(string? Name, string? Notes, string? ExpectedVersion, LocationInput? Site = null, string? SiteOverrideReason = null);
public record MissionQuery(string? State, string? Search, int Page = 1, int PageSize = 20);

public interface IMissionService
{
    Task<ServiceResult<Created<MissionDto>>> CreateAsync(Guid actorId, CreateMissionCommand command, CancellationToken ct = default);
    Task<ServiceResult<PagedResult<MissionDto>>> ListAsync(Guid actorId, MissionQuery query, CancellationToken ct = default);
    Task<ServiceResult<MissionDto>> GetAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    Task<ServiceResult<MissionDto>> UpdateAsync(Guid actorId, string missionCode, UpdateMissionCommand command, CancellationToken ct = default);
    Task<ServiceResult<MissionDto>> TransitionAsync(Guid actorId, string missionCode, TransitionCommand command, CancellationToken ct = default);

    Task<ServiceResult<Created<FlightDto>>> CreateFlightAsync(Guid actorId, string missionCode, CreateFlightCommand command, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<FlightDto>>> ListFlightsAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    Task<ServiceResult<FlightDto>> GetFlightAsync(Guid actorId, string flightCode, CancellationToken ct = default);
    Task<ServiceResult<FlightDto>> UpdateFlightAsync(Guid actorId, string flightCode, UpdateFlightCommand command, CancellationToken ct = default);
    Task<ServiceResult<FlightDto>> TransitionFlightAsync(Guid actorId, string flightCode, TransitionCommand command, CancellationToken ct = default);
}
