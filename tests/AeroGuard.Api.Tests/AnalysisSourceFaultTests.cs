using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AeroGuard.Api.Tests;

/// <summary>Pass-through storage; a test may intercept OpenRead for one key to simulate a storage fault.</summary>
public sealed class FaultInjectingMediaStorage(IMediaStorage inner) : IMediaStorage
{
    public IMediaStorage Inner => inner;
    /// <summary>Returns a stream to use, null to fall through to the real storage, or throws to simulate a fault.</summary>
    public Func<string, Stream?>? OnOpenRead { get; set; }

    public Stream OpenRead(string key) => OnOpenRead?.Invoke(key) ?? inner.OpenRead(key);
    public Task<StagedUpload> StageAsync(Stream source, long maxBytes, CancellationToken ct) => inner.StageAsync(source, maxBytes, ct);
    public Stream OpenStaged(StagedUpload staged) => inner.OpenStaged(staged);
    /// <summary>Runs after the real promote (B-1 tests: record the final key, or abort the request at that point).</summary>
    public Func<string, Task>? OnPromoted { get; set; }

    public async Task PromoteAsync(StagedUpload staged, string finalKey, CancellationToken ct)
    {
        await inner.PromoteAsync(staged, finalKey, ct);
        if (OnPromoted is { } hook)
            await hook(finalKey);
    }
    public void DiscardStaged(StagedUpload staged) => inner.DiscardStaged(staged);
    public Task<(long Size, byte[] Sha256)> ImportFileAsync(string localPath, string finalKey, CancellationToken ct) => inner.ImportFileAsync(localPath, finalKey, ct);
    public string GetLocalPath(string key) => inner.GetLocalPath(key);
    public string CreateWorkDirectory() => inner.CreateWorkDirectory();
    public void Delete(string key) => inner.Delete(key);
}

/// <summary>MOCK engine plus the fault-injecting storage decorator around the real file-system storage.</summary>
public class FaultyStorageFactory : MockAiFactory
{
    private FaultInjectingMediaStorage? _storage;

    public FaultInjectingMediaStorage Storage
    {
        get { _ = Services; return _storage!; } // building the host creates the decorator
    }

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);
        var real = (IMediaStorage)services.Single(d => d.ServiceType == typeof(IMediaStorage)).ImplementationInstance!;
        _storage = new FaultInjectingMediaStorage(real);
        services.Replace(ServiceDescriptor.Singleton<IMediaStorage>(_storage));
    }
}

/// <summary>
/// S-6: a stored source that cannot be read fails its item at once with SOURCE_UNREADABLE (no detections, no lease-expiry
/// wait). The invalid-key case runs through the real path-traversal guard; access-denied and I/O faults are simulated.
/// The missing-row case is not reachable here: AiJobItems has foreign keys to MediaAssets/VideoFrames and MediaAssets
/// cannot be deleted (trigger; see MediaIntakeTests), so LoadSourceAsync's null-row branch stays defensive only.
/// </summary>
public class AnalysisSourceFaultTests(FaultyStorageFactory factory) : AnalysisTestBase(factory), IClassFixture<FaultyStorageFactory>
{
    private FaultInjectingMediaStorage Storage => ((FaultyStorageFactory)Factory).Storage;

    [Theory]
    [InlineData("access-denied")]
    [InlineData("invalid-key")]
    [InlineData("io-error")]
    public async Task Unreadable_source_fails_the_item_at_once_with_SOURCE_UNREADABLE(string fault)
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var image = await UploadPngAsync(owner, flight.Code, 121);
        var job = await CreateJobAsync(owner, flight.Code, All);
        var key = WithDb(db => db.MediaAssets.Single(a => a.Id == image.Id).StorageKey);

        Storage.OnOpenRead = k => k != key ? null : fault switch
        {
            "access-denied" => throw new UnauthorizedAccessException("simulated access denial"),
            "invalid-key" => Storage.Inner.OpenRead("../" + k), // the real storage guard rejects it
            _ => throw new IOException("simulated read failure"),
        };
        try
        {
            Assert.Equal(AnalysisOutcome.Failed, await ProcessOnceAsync(job.Id));
        }
        finally
        {
            Storage.OnOpenRead = null;
        }

        var attempt = Assert.Single((await GetJobAsync(owner, job.Id)).Items![0].Attempts);
        Assert.Equal(("Failed", "SOURCE_UNREADABLE", 1), (attempt.State, attempt.FailureCode, attempt.DeliveryCount));
        Assert.Empty(await DetectionsAsync(owner, job.Id));
        Assert.Equal(AnalysisOutcome.NothingToDo, await ProcessOnceAsync(job.Id)); // settled now, not left Processing
    }
}
