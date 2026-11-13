using System.Security.Cryptography;
using AeroGuard.Business.Analysis;
using AeroGuard.Models.Enums;

namespace AeroGuard.DataAccess.Integrations;

/// <summary>
/// MOCK, deterministic, synthetic boxes derived from the image hash. This is NOT AI inference and says nothing
/// about mosquito breeding risk. Allowed only with AiInference:Mode=Mock in Development; every result is
/// persisted with provenance MOCK.
/// </summary>
public sealed class MockInferenceAdapter : IAiInferenceAdapter
{
    public string EngineName => "MOCK-synthetic-not-ai";
    public InferenceProvenance Provenance => InferenceProvenance.Mock;
    public bool IsAvailable => true;

    public Task<InferenceResult> InferAsync(InferenceRequest request, CancellationToken ct)
    {
        var h = SHA256.HashData(request.Image.Span);
        double w = request.ImageWidth, ht = request.ImageHeight;
        var detections = new List<InferenceDetection>();
        for (var i = 0; i < 1 + h[0] % 3; i++)
        {
            var b = 1 + i * 5;
            var x1 = w * (h[b] % 50) / 100.0;
            var y1 = ht * (h[b + 1] % 50) / 100.0;
            detections.Add(new InferenceDetection(
                i, 0, "MOCK_CLASS_0", Math.Round(0.05 + h[b + 4] % 90 / 100.0, 2),
                x1, y1, x1 + w * (10 + h[b + 2] % 40) / 100.0, y1 + ht * (10 + h[b + 3] % 40) / 100.0));
        }
        // No model exists behind MOCK: name/version stay null rather than being invented.
        return Task.FromResult(new InferenceResult(detections, null, null));
    }
}

/// <summary>Registered when no engine is configured: attempts become Blocked (AI_ENGINE_UNAVAILABLE), nothing is synthesized.</summary>
public sealed class UnavailableInferenceAdapter : IAiInferenceAdapter
{
    public string EngineName => "none";
    public InferenceProvenance Provenance => InferenceProvenance.Real;
    public bool IsAvailable => false;

    public Task<InferenceResult> InferAsync(InferenceRequest request, CancellationToken ct) =>
        throw new InvalidOperationException("No AI inference engine is configured.");
}
