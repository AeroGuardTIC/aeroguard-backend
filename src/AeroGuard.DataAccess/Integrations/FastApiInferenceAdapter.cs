using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AeroGuard.Business.Analysis;
using AeroGuard.Models.Enums;

namespace AeroGuard.DataAccess.Integrations;

/// <summary>
/// REAL adapter for Kayal's FastAPI YOLO11 service: one image per call (POST multipart image + requestId → detections).
/// The wire shape is PROPOSED in docs/proposals/fastapi-inference-request-for-kayal-2026-11-19.md; when Kayal confirms or
/// changes it, only <see cref="WireResponse"/> and the mapping below change. Box validity is checked by the worker
/// (AnalysisRules.Validate), so a malformed box fails the attempt instead of being clamped here.
/// </summary>
public sealed class FastApiInferenceAdapter(HttpClient http, FastApiInferenceOptions options) : IAiInferenceAdapter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string EngineName => "fastapi-yolo11";
    public InferenceProvenance Provenance => InferenceProvenance.Real;
    public bool IsAvailable => true;

    public async Task<InferenceResult> InferAsync(InferenceRequest request, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var image = new ReadOnlyMemoryContent(request.Image);
        image.Headers.ContentType = new MediaTypeHeaderValue(request.ContentType);
        form.Add(image, "image", request.ContentType == "image/png" ? "frame.png" : "frame.jpg");
        form.Add(new StringContent(request.AnalysisAttemptId.ToString()), "requestId");

        using var message = new HttpRequestMessage(HttpMethod.Post, options.InferPath) { Content = form };
        var credential = string.IsNullOrWhiteSpace(options.ApiKeyScheme) ? options.ApiKey : $"{options.ApiKeyScheme.Trim()} {options.ApiKey}";
        message.Headers.TryAddWithoutValidation(options.ApiKeyHeader, credential);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new TransientInferenceException($"AI service unreachable: {ex.Message}");
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw new TransientInferenceException($"AI service busy ({(int)response.StatusCode}).");
            if (!response.IsSuccessStatusCode)
                throw new PermanentInferenceException($"AI service refused the image ({(int)response.StatusCode}{await ErrorCodeAsync(response, ct)}).");

            WireResponse? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync<WireResponse>(Json, ct);
            }
            catch (JsonException)
            {
                throw new PermanentInferenceException("AI service returned malformed JSON.");
            }
            if (body?.Detections is null)
                throw new PermanentInferenceException("AI service response has no detections array.");
            if (body.RequestId is { } echoed && echoed != request.AnalysisAttemptId.ToString())
                throw new PermanentInferenceException("AI service answered a different requestId.");
            // Boxes must be in the stored file's pixel grid; a different size means the engine rotated or resized.
            if (body.Image is { } size && (size.Width != request.ImageWidth || size.Height != request.ImageHeight))
                throw new PermanentInferenceException(
                    $"AI service measured {size.Width}x{size.Height}, stored file is {request.ImageWidth}x{request.ImageHeight} (EXIF rotation or resize applied).");

            var detections = body.Detections.Select(d => new InferenceDetection(
                d.Index, d.ClassId, d.ClassName ?? "", d.Confidence, d.XMin, d.YMin, d.XMax, d.YMax)).ToList();
            var checkpoint = Sha(body.Model?.CheckpointSha256, "checkpointSha256");
            var classMap = Sha(body.Model?.ClassMapSha256, "classMapSha256");
            if (!string.IsNullOrWhiteSpace(options.ExpectedCheckpointSha256) && checkpoint != options.ExpectedCheckpointSha256.Trim().ToLowerInvariant())
                throw new PermanentInferenceException("AI service reported another model checkpoint than the approved one (MODEL_CHECKPOINT_MISMATCH).");
            return new InferenceResult(detections, body.Model?.Name, body.Model?.Version, checkpoint, classMap);
        }
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var error = await response.Content.ReadFromJsonAsync<WireError>(Json, ct);
            // Only a short, safe code is kept; the detail text is never stored.
            return error?.Code is { Length: > 0 and <= 64 } code && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? ", " + code : "";
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return "";
        }
    }

    private sealed record WireResponse(string? RequestId, WireModel? Model, WireImage? Image, List<WireDetection>? Detections);
    private sealed record WireImage(int Width, int Height);
    private sealed record WireModel(string? Name, string? Version, string? CheckpointSha256, string? ClassMapSha256);

    /// <summary>Null when not reported; otherwise exactly 64 hex characters (stored lower-case), else the response is refused.</summary>
    private static string? Sha(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var v = value.Trim().ToLowerInvariant();
        return v.Length == 64 && v.All(char.IsAsciiHexDigitLower) ? v : throw new PermanentInferenceException($"AI service reported a malformed model.{field}.");
    }
    private sealed record WireDetection(int Index, int ClassId, string? ClassName, double Confidence, double XMin, double YMin, double XMax, double YMax);
    private sealed record WireError(string? Code);
}
