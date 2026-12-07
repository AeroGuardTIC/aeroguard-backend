using System.Collections.Concurrent;
using System.Data.Common;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Common;
using AeroGuard.Business.Media;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AeroGuard.Api.Tests;

/// <summary>Fails SaveChanges before anything is written (a database failure before the commit).</summary>
public sealed class SaveFaultInterceptor : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("simulated database failure before the commit");
}

/// <summary>Fails the commit either before it happens (not committed) or after it (committed, but the caller sees an error).</summary>
public sealed class CommitFaultInterceptor(bool afterCommit) : DbTransactionInterceptor
{
    /// <summary>Optional: from the fault on, every read fails too (the commit outcome cannot be checked).</summary>
    public ReadFaultInterceptor? ThenFailReads { get; init; }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (afterCommit)
            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        Arm();
        throw new InvalidOperationException("simulated commit failure: not committed");
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (!afterCommit)
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        Arm();
        throw new InvalidOperationException("simulated lost commit acknowledgement: committed");
    }

    private void Arm()
    {
        if (ThenFailReads is not null)
            ThenFailReads.Armed = true;
    }
}

/// <summary>When armed, every query fails (the database cannot be read).</summary>
public sealed class ReadFaultInterceptor : DbCommandInterceptor
{
    public bool Armed { get; set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
        Armed ? throw new InvalidOperationException("simulated read failure") : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) =>
        Armed ? throw new InvalidOperationException("simulated read failure") : base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
}

/// <summary>
/// B-1: once an original is promoted to its final key, a client abort or a database failure must never leave the file without
/// a row (orphan), and a file whose row may exist is never deleted. The service runs on the ISO-1 catalog with the real file
/// storage behind the fault-injecting decorator; database faults are injected with EF interceptors on the service's own context.
/// </summary>
public class UploadCommitSafetyTests(FaultyStorageFactory factory) : AnalysisTestBase(factory), IClassFixture<FaultyStorageFactory>, IDisposable
{
    private FaultInjectingMediaStorage Storage => ((FaultyStorageFactory)Factory).Storage;
    private readonly ConcurrentQueue<string> _promoted = new();

    public void Dispose()
    {
        Storage.OnPromoted = null;
        GC.SuppressFinalize(this);
    }

    private void TrackPromotes(Action? afterPromote = null) =>
        Storage.OnPromoted = key =>
        {
            _promoted.Enqueue(key);
            afterPromote?.Invoke();
            return Task.CompletedTask;
        };

    private async Task<(ServiceResult<Created<MediaDto>>? Result, Exception? Error)> UploadDirectAsync(
        Guid actorId, string flightCode, byte[] bytes, string? idempotencyKey = null, CancellationToken ct = default, params IInterceptor[] interceptors)
    {
        using var scope = Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        await using var db = new AeroGuardDbContext(new DbContextOptionsBuilder<AeroGuardDbContext>()
            .UseSqlServer(TestEnvironment.ConnectionString).AddInterceptors(interceptors).Options);
        var service = new MediaService(db, Storage, sp.GetRequiredService<IOptions<MediaOptions>>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<FlightProgress>());
        try
        {
            return (await service.UploadAsync(actorId, flightCode, new UploadCommand(new MemoryStream(bytes), "b1.png", idempotencyKey), ct), null);
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    private bool FileStored(string key) => File.Exists(Storage.GetLocalPath(key));
    private bool RowStored(string key) => WithDb(db => db.MediaAssets.Any(a => a.StorageKey == key));

    [Fact]
    public async Task Client_abort_after_promote_still_commits_and_leaves_no_orphan_file()
    {
        var (_, user, _, flight) = await ArrangeFlightAsync();
        using var cts = new CancellationTokenSource();
        TrackPromotes(cts.Cancel); // the client goes away right after the file reached its final key
        var png = SyntheticMedia.Png(201);

        var (result, error) = await UploadDirectAsync(user.Id, flight.Code, png, ct: cts.Token);

        Assert.True(result?.Succeeded == true || error is OperationCanceledException, $"unexpected outcome: {error}");
        var key = Assert.Single(_promoted);
        Assert.True(RowStored(key), "the row must be committed");
        Assert.True(FileStored(key), "the accepted original must stay");
        Assert.Equal(Sha(png), Sha(await File.ReadAllBytesAsync(Storage.GetLocalPath(key))));
    }

    [Fact]
    public async Task Abort_before_promote_stores_nothing()
    {
        var (_, user, _, flight) = await ArrangeFlightAsync();
        TrackPromotes();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var (_, error) = await UploadDirectAsync(user.Id, flight.Code, SyntheticMedia.Png(202), ct: cts.Token);

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Empty(_promoted);
    }

    [Fact]
    public async Task Database_failure_before_the_commit_removes_the_new_file()
    {
        var (_, user, _, flight) = await ArrangeFlightAsync();
        TrackPromotes();

        var (_, error) = await UploadDirectAsync(user.Id, flight.Code, SyntheticMedia.Png(203), interceptors: new SaveFaultInterceptor());

        Assert.IsType<InvalidOperationException>(error);
        var key = Assert.Single(_promoted);
        Assert.False(RowStored(key));
        Assert.False(FileStored(key), "a file whose row was never written must not stay behind");
    }

    [Fact]
    public async Task Failed_commit_that_did_not_commit_removes_the_new_file()
    {
        var (_, user, _, flight) = await ArrangeFlightAsync();
        TrackPromotes();

        var (_, error) = await UploadDirectAsync(user.Id, flight.Code, SyntheticMedia.Png(204), interceptors: new CommitFaultInterceptor(afterCommit: false));

        Assert.IsType<InvalidOperationException>(error);
        var key = Assert.Single(_promoted);
        Assert.False(RowStored(key));
        Assert.False(FileStored(key), "the read after the failed commit proved the row absent");
    }

    [Fact]
    public async Task Lost_commit_acknowledgement_keeps_the_accepted_original()
    {
        var (_, user, _, flight) = await ArrangeFlightAsync();
        TrackPromotes();
        var png = SyntheticMedia.Png(205);

        var (_, error) = await UploadDirectAsync(user.Id, flight.Code, png, interceptors: new CommitFaultInterceptor(afterCommit: true));

        Assert.IsType<InvalidOperationException>(error);
        var key = Assert.Single(_promoted);
        Assert.True(RowStored(key), "the commit happened");
        Assert.True(FileStored(key), "an accepted original is never deleted");
        Assert.Equal(Sha(png), Sha(await File.ReadAllBytesAsync(Storage.GetLocalPath(key))));
    }

    [Fact]
    public async Task Unknown_commit_outcome_never_deletes_the_file()
    {
        var (_, user, _, flight) = await ArrangeFlightAsync();
        TrackPromotes();
        var reads = new ReadFaultInterceptor();

        var (_, error) = await UploadDirectAsync(user.Id, flight.Code, SyntheticMedia.Png(206),
            interceptors: [new CommitFaultInterceptor(afterCommit: false) { ThenFailReads = reads }, reads]);

        Assert.IsType<InvalidOperationException>(error);
        var key = Assert.Single(_promoted);
        Assert.False(RowStored(key)); // in truth not committed, but the service could not prove it
        Assert.True(FileStored(key), "when the outcome cannot be checked, the file is kept (never deleted on a guess)");
        Storage.Delete(key); // test clean-up of the deliberately kept file
    }

    [Fact]
    public async Task Retry_with_the_same_key_after_a_failure_recovers_cleanly()
    {
        var (_, user, _, flight) = await ArrangeFlightAsync();
        TrackPromotes();
        var png = SyntheticMedia.Png(209);
        var key = $"b1r-{Guid.NewGuid():N}";

        var (_, firstError) = await UploadDirectAsync(user.Id, flight.Code, png, key, interceptors: new SaveFaultInterceptor());
        var (retry, retryError) = await UploadDirectAsync(user.Id, flight.Code, png, key);

        Assert.IsType<InvalidOperationException>(firstError);
        Assert.Null(retryError);
        Assert.True(retry!.Succeeded);
        Assert.False(retry.Value!.Replayed); // the failed attempt left no receipt, so the retry stores the file anew
        Assert.Equal(2, _promoted.Count);
        var (failedKey, storedKey) = (_promoted.First(), _promoted.Last());
        Assert.False(RowStored(failedKey) || FileStored(failedKey), "the failed attempt left nothing behind");
        Assert.True(RowStored(storedKey) && FileStored(storedKey));
        Assert.Equal(Sha(png), retry.Value.Value.Sha256);
        Assert.Equal(1, WithDb(db => db.IdempotencyRecords.Count(r => r.Key == key)));
    }

    /// <summary>
    /// A cancelled request is a cancellation whichever layer reports it: SqlClient surfaces a token cancelled during a running
    /// query as SqlException "Operation cancelled by user" (EF may wrap it, e.g. as a "transient failure"
    /// InvalidOperationException) instead of OperationCanceledException. Only accepted once the test itself cancelled the
    /// token; every evidence invariant below is still asserted.
    /// </summary>
    private static bool IsCancellation(Exception? e, CancellationTokenSource cts)
    {
        if (e is OperationCanceledException) return true;
        for (var x = e; cts.IsCancellationRequested && x is not null; x = x.InnerException)
            if (x is Microsoft.Data.SqlClient.SqlException sql && sql.Message.Contains("Operation cancelled by user", StringComparison.Ordinal))
                return true;
        return false;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_same_key_uploads_leave_one_original_and_no_orphan_files(bool abortAfterFirstPromote)
    {
        var (_, user, _, flight) = await ArrangeFlightAsync();
        using var cts = new CancellationTokenSource();
        TrackPromotes(abortAfterFirstPromote ? cts.Cancel : null);
        var png = SyntheticMedia.Png(abortAfterFirstPromote ? (byte)207 : (byte)208);
        var key = $"b1-{Guid.NewGuid():N}";

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => UploadDirectAsync(user.Id, flight.Code, png, key, cts.Token)));

        Assert.All(outcomes, o => Assert.True(o.Result?.Succeeded == true || IsCancellation(o.Error, cts), $"unexpected outcome: {o.Error}"));
        Assert.NotEmpty(_promoted);
        Assert.All(_promoted, k => Assert.Equal(RowStored(k), FileStored(k))); // no orphan file, no row without its file
        Assert.Single(_promoted, RowStored);
        Assert.Equal(1, WithDb(db => db.IdempotencyRecords.Count(r => r.Key == key)));
        if (!abortAfterFirstPromote)
            Assert.Single(outcomes.Select(o => o.Result!.Value!.Value.Id).Distinct());
    }
}
