using AeroGuard.Business.Common;
using AeroGuard.Business.Missions;
using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Analysis;

/// <summary>Body of a manual "Run AI" request. ALL takes no IDs; SINGLE/SELECTED name images and/or extracted frames.</summary>
public record CreateAnalysisJobRequest(string? SelectionMode, IReadOnlyList<Guid>? MediaIds, IReadOnlyList<Guid>? FrameIds);

public record AnalysisAttemptDto(
    Guid Id, int AttemptNumber, string State, int DeliveryCount, string? Provenance, string? EngineName,
    string? ModelName, string? ModelVersion, int? ImageWidth, int? ImageHeight, int? DetectionCount,
    string? FailureCode, string? FailureDetail, DateTime CreatedAtUtc, DateTime? StartedAtUtc, DateTime? FinishedAtUtc,
    string? CheckpointSha256 = null, string? ClassMapSha256 = null);

public record AnalysisItemDto(Guid Id, int Ordinal, Guid? MediaId, Guid? FrameId, string SourceSha256, IReadOnlyList<AnalysisAttemptDto> Attempts);

/// <summary>
/// States are PROVISIONAL internal values (S08 §08.4); they are not D33 image results. Provenances lists the distinct
/// engine provenances ("MOCK", "REAL") of the job's finished attempts, empty until one has run, so lists can label MOCK output.
/// </summary>
public record AnalysisJobDto(
    Guid Id, string FlightCode, string MissionCode, string SelectionMode, string State, int ItemCount,
    IReadOnlyDictionary<string, int> CurrentAttemptStates, string RequestedByPublicUid, DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc, IReadOnlyList<AnalysisItemDto>? Items, IReadOnlyList<string> Provenances);

/// <summary>A potential-risk detection; never a confirmed breeding site. Provenance MOCK is synthetic.</summary>
/// <summary>BelowReviewThreshold: D34 test/demo threshold set and this raw box is below it (kept, not a finding).</summary>
public record DetectionDto(
    long Id, Guid JobId, Guid JobItemId, Guid AttemptId, int AttemptNumber, Guid? SourceMediaId, Guid? SourceFrameId,
    int LocalIndex, int ClassId, string ClassName, double Confidence, double XMin, double YMin, double XMax, double YMax,
    int ImageWidth, int ImageHeight, string CoordinateFrame, string Provenance, string? EngineName, string? ModelName,
    string? ModelVersion, DateTime CreatedAtUtc, bool BelowReviewThreshold = false);

public interface IAnalysisService
{
    Task<ServiceResult<Created<AnalysisJobDto>>> CreateJobAsync(Guid actorId, string flightCode, CreateAnalysisJobRequest request, string? idempotencyKey, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<AnalysisJobDto>>> ListForFlightAsync(Guid actorId, string flightCode, CancellationToken ct = default);
    /// <summary>Runs that covered one image or any frame of one video, newest first.</summary>
    Task<ServiceResult<IReadOnlyList<AnalysisJobDto>>> ListForMediaAsync(Guid actorId, Guid mediaId, CancellationToken ct = default);
    Task<ServiceResult<AnalysisJobDto>> GetJobAsync(Guid actorId, Guid jobId, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<DetectionDto>>> GetDetectionsAsync(Guid actorId, Guid jobId, CancellationToken ct = default);

    /// <summary>D31/D33 failed-only manual retry: a NEW attempt for each Failed/Blocked item; completed items untouched.</summary>
    Task<ServiceResult<AnalysisJobDto>> RetryFailedAsync(Guid actorId, Guid jobId, CancellationToken ct = default);
}

// ---- Replaceable inference adapter (internal backend contract; NOT Kayal's FastAPI schema) ----

public record InferenceRequest(Guid AnalysisAttemptId, ReadOnlyMemory<byte> Image, string ContentType, int ImageWidth, int ImageHeight);

public record InferenceDetection(int LocalIndex, int ClassId, string ClassName, double Confidence, double XMin, double YMin, double XMax, double YMax);

/// <summary>ModelName/ModelVersion only when the engine actually knows them; never guessed.</summary>
public record InferenceResult(IReadOnlyList<InferenceDetection> Detections, string? ModelName, string? ModelVersion,
    string? CheckpointSha256 = null, string? ClassMapSha256 = null);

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

/// <summary>
/// Thrown by an adapter for a refusal or an unusable answer that redelivery cannot fix. The message must be safe to
/// store and show: an HTTP status and a short engine code at most, never the engine's detail text, paths or hosts.
/// </summary>
public class PermanentInferenceException(string message) : Exception(message);

public class AiInferenceOptions
{
    public const string Section = "AiInference";
    public const string ModeDisabled = "Disabled";
    public const string ModeMock = "Mock";
    public const string ModeFastApi = "FastApi";

    public string Mode { get; set; } = ModeDisabled;
    public bool WorkerEnabled { get; set; } = true;
    /// <summary>600 = a 20-minute video at the 2-second frame interval (Thikal, 2026-11-19).</summary>
    public int MaxSelection { get; set; } = 600;
    public int MaxDetectionsPerImage { get; set; } = 300;

    /// <summary>
    /// D34 (Abi, 26 Nov): a review threshold for controlled experimental TESTS and DEMOS only (0.25), never an approved
    /// operational threshold and never set in committed configuration. Null (default) = every stored box is a finding.
    /// When set, boxes below it stay stored unchanged (raw) but are not listed for review, counted as findings or required
    /// for FINAL; an image/frame whose boxes are all below it is a no-box source (C-04 4.1). Disclosed on every report.
    /// </summary>
    public double? ReviewConfidenceThreshold { get; set; }

    /// <summary>D59 bounded automatic redelivery of the same attempt (numeric budget is CLARIFY).</summary>
    public int MaxDeliveries { get; set; } = 3;
    public int RetryDelaySeconds { get; set; } = 30;
    public int LeaseSeconds { get; set; } = 300;
    public int TimeoutSeconds { get; set; } = 120;

    public FastApiInferenceOptions FastApi { get; set; } = new();

    /// <summary>
    /// Fail closed at startup: MOCK only in Development; FastApi needs an absolute http(s) BaseUrl and an ApiKey.
    /// </summary>
    public static string ValidateMode(string? mode, bool isDevelopment, FastApiInferenceOptions? fastApi = null)
    {
        var value = string.IsNullOrWhiteSpace(mode) ? ModeDisabled : mode.Trim();
        if (value.Equals(ModeDisabled, StringComparison.OrdinalIgnoreCase))
            return ModeDisabled;
        if (value.Equals(ModeMock, StringComparison.OrdinalIgnoreCase))
            return isDevelopment ? ModeMock
                : throw new InvalidOperationException("AiInference:Mode=Mock is allowed only in Development. MOCK results must never reach a non-development environment.");
        if (value.Equals(ModeFastApi, StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(fastApi?.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidOperationException("AiInference:FastApi:BaseUrl must be an absolute http(s) URL.");
            if (string.IsNullOrWhiteSpace(fastApi!.ApiKey))
                throw new InvalidOperationException("AiInference:FastApi:ApiKey is required (user-secrets/environment; never commit it).");
            return ModeFastApi;
        }
        throw new InvalidOperationException($"AiInference:Mode '{value}' is not supported. Use Disabled, Mock (Development only) or FastApi.");
    }
}

/// <summary>
/// Kayal's FastAPI YOLO11 service. Contract: docs/proposals/fastapi-inference-request-for-kayal-2026-11-19.md, accepted by
/// Kayal as a proposed technical response (2026-11-20, not frozen; Abi approves final settings).
/// </summary>
public class FastApiInferenceOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Kayal proposed a Bearer API key: <c>Authorization: Bearer &lt;key&gt;</c>.</summary>
    public string ApiKeyHeader { get; set; } = "Authorization";
    /// <summary>Prefix before the key; empty sends the raw key (for a custom header such as X-Api-Key).</summary>
    public string ApiKeyScheme { get; set; } = "Bearer";
    public string InferPath { get; set; } = "/v1/infer";
    /// <summary>
    /// Optional pin of the approved checkpoint (for the 30 Nov integration: Exp05 d9502908…e390). When set, a response that
    /// reports another checkpoint, or none, fails permanently (MODEL_CHECKPOINT_MISMATCH): no result of another model is stored.
    /// </summary>
    public string? ExpectedCheckpointSha256 { get; set; }
}
