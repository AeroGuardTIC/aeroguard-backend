using AeroGuard.Business.Common;
using AeroGuard.Business.Missions;
using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Analysis;

/// <summary>Body of a manual "Run AI" request. ALL takes no IDs; SINGLE/SELECTED name images and/or extracted frames.</summary>
public record CreateAnalysisJobRequest(string? SelectionMode, IReadOnlyList<Guid>? MediaIds, IReadOnlyList<Guid>? FrameIds);

public record AnalysisAttemptDto(
    Guid Id, int AttemptNumber, string State, int DeliveryCount, string? Provenance, string? EngineName,
    string? ModelName, string? ModelVersion, int? ImageWidth, int? ImageHeight, int? DetectionCount,
    string? FailureCode, string? FailureDetail, DateTime CreatedAtUtc, DateTime? StartedAtUtc, DateTime? FinishedAtUtc);

public record AnalysisItemDto(Guid Id, int Ordinal, Guid? MediaId, Guid? FrameId, string SourceSha256, IReadOnlyList<AnalysisAttemptDto> Attempts);

/// <summary>States are PROVISIONAL internal values (S08 §08.4); they are not D33 image results.</summary>
public record AnalysisJobDto(
    Guid Id, string FlightCode, string MissionCode, string SelectionMode, string State, int ItemCount,
    IReadOnlyDictionary<string, int> CurrentAttemptStates, string RequestedByPublicUid, DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc, IReadOnlyList<AnalysisItemDto>? Items);

/// <summary>A potential-risk detection; never a confirmed breeding site. Provenance MOCK is synthetic.</summary>
public record DetectionDto(
    long Id, Guid JobId, Guid JobItemId, Guid AttemptId, int AttemptNumber, Guid? SourceMediaId, Guid? SourceFrameId,
    int LocalIndex, int ClassId, string ClassName, double Confidence, double XMin, double YMin, double XMax, double YMax,
    int ImageWidth, int ImageHeight, string CoordinateFrame, string Provenance, string? EngineName, string? ModelName,
    string? ModelVersion, DateTime CreatedAtUtc);

public interface IAnalysisService
{
    Task<ServiceResult<Created<AnalysisJobDto>>> CreateJobAsync(Guid actorId, string flightCode, CreateAnalysisJobRequest request, string? idempotencyKey, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<AnalysisJobDto>>> ListForFlightAsync(Guid actorId, string flightCode, CancellationToken ct = default);
    Task<ServiceResult<AnalysisJobDto>> GetJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<DetectionDto>>> GetDetectionsAsync(Guid actorId, Guid jobId, CancellationToken ct = default);

    /// <summary>D31/D33 failed-only manual retry: a NEW attempt for each Failed/Blocked item; completed items untouched.</summary>
    Task<ServiceResult<AnalysisJobDto>> RetryFailedAsync(Guid actorId, Guid jobId, CancellationToken ct = default);
}

// ---- Replaceable inference adapter (internal backend contract; NOT Kayal's FastAPI schema) ----

public record InferenceRequest(Guid AnalysisAttemptId, ReadOnlyMemory<byte> Image, string ContentType, int ImageWidth, int ImageHeight);

public record InferenceDetection(int LocalIndex, int ClassId, string ClassName, double Confidence, double XMin, double YMin, double XMax, double YMax);

/// <summary>ModelName/ModelVersion only when the engine actually knows them; never guessed.</summary>
public record InferenceResult(IReadOnlyList<InferenceDetection> Detections, string? ModelName, string? ModelVersion);

/// <summary>
/// AI inference engine. The MOCK implementation is synthetic; a REAL adapter (Kayal's FastAPI YOLO11) will be added
/// only after its contract, model artifact and class map are handed over and verified.
/// </summary>
public interface IAiInferenceAdapter
{
    string EngineName { get; }
    InferenceProvenance Provenance { get; }
    bool IsAvailable { get; }
    Task<InferenceResult> InferAsync(InferenceRequest request, CancellationToken ct);
}

/// <summary>Thrown by an adapter for a failure that may succeed on redelivery (network, timeout, 429/503).</summary>
public class TransientInferenceException(string message) : Exception(message);

public class AiInferenceOptions
{
    public const string Section = "AiInference";
    public const string ModeDisabled = "Disabled";
    public const string ModeMock = "Mock";

    public string Mode { get; set; } = ModeDisabled;
    public bool WorkerEnabled { get; set; } = true;
    public int MaxSelection { get; set; } = 500;
    public int MaxDetectionsPerImage { get; set; } = 300;

    /// <summary>D59 bounded automatic redelivery of the same attempt (numeric budget is CLARIFY).</summary>
    public int MaxDeliveries { get; set; } = 3;
    public int RetryDelaySeconds { get; set; } = 30;
    public int LeaseSeconds { get; set; } = 300;
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Fail closed at startup: MOCK only in Development; no REAL adapter exists yet, so any other mode is refused.
    /// </summary>
    public static string ValidateMode(string? mode, bool isDevelopment)
    {
        var value = string.IsNullOrWhiteSpace(mode) ? ModeDisabled : mode.Trim();
        if (value.Equals(ModeDisabled, StringComparison.OrdinalIgnoreCase))
            return ModeDisabled;
        if (value.Equals(ModeMock, StringComparison.OrdinalIgnoreCase))
            return isDevelopment ? ModeMock
                : throw new InvalidOperationException("AiInference:Mode=Mock is allowed only in Development. MOCK results must never reach a non-development environment.");
        throw new InvalidOperationException(
            $"AiInference:Mode '{value}' is not supported. No REAL inference adapter is implemented yet (awaiting the approved FastAPI YOLO11 contract).");
    }
}
