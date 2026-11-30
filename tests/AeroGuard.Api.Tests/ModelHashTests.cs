using AeroGuard.Business.Analysis;
using AeroGuard.Models.Enums;

namespace AeroGuard.Api.Tests;

/// <summary>Exp05 provenance: the checkpoint and class-map hashes the engine reports are stored per attempt and returned.</summary>
public class ModelHashTests : AnalysisTestBase, IClassFixture<ScriptedAiFactory>
{
    private const string Checkpoint = "d9502908fd0eb73a61286692666dc04293c5802fbe9ed864485938d380ede390";
    private const string ClassMap = "b7443b823eed259ac2d9cdebe327fb63bd1601a599b092d99669c079c482887b";

    public ModelHashTests(ScriptedAiFactory factory) : base(factory)
    {
        factory.Adapter.Provenance = InferenceProvenance.Real; // a SYNTHETIC scripted double, not model inference
        factory.Adapter.Behavior = _ => Task.FromResult(new InferenceResult([], "aeroguard-exp05-personal", "exp05-test", Checkpoint, ClassMap));
    }

    [Fact]
    public async Task The_attempt_keeps_the_reported_checkpoint_and_class_map_hashes()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        await UploadPngAsync(owner, flight.Code, 33, 64, 48);
        var job = await CreateJobAsync(owner, flight.Code, All);
        await DrainAsync(job.Id);
        var attempt = Assert.Single(Assert.Single((await GetJobAsync(owner, job.Id)).Items!).Attempts);
        Assert.Equal(("Completed", "REAL", "exp05-test", Checkpoint, ClassMap),
            (attempt.State, attempt.Provenance, attempt.ModelVersion, attempt.CheckpointSha256, attempt.ClassMapSha256));
    }
}
