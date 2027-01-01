using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;
using DownKyi.Infrastructure.Downloads;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class SqliteDownloadHistoryWarmupTests : IDisposable
{
    private readonly SqliteDownloadStoreFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyDuplicateLookupsWaitWhileRecoveryAndHistoryChangesCommit(bool clear)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var database = CreateDatabase();
        var pause = new ScanPause();
        var queries = new SqliteDownloadStoreQueries(database, _fixture.Clock, pause.WaitAsync);
        var commands = new SqliteDownloadStoreCommands(database);
        var reservations = new SqliteDownloadStoreOutputReservations(database);
        var old = History("old", 101);
        var retained = History("retained", 102);
        Assert.True((await commands.AddHistoryAsync(old, token)).IsSuccess);
        Assert.True((await commands.AddHistoryAsync(retained, token)).IsSuccess);
        var queued = _fixture.CreateQueuedTask("interrupted", Path.Combine(_fixture.TempDirectory, "video"), cid: 103);
        var interrupted = queued.Start(queued.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        Assert.True((await reservations.AddAsync(interrupted, token)).IsSuccess);

        var warm = queries.WarmHistoryAsync(token);
        Task<DownloadDuplicateKind> pending;
        try
        {
            await pause.Opened.Task.WaitAsync(token);
            var restored = Assert.Single(await queries.GetUnfinishedAsync(token));
            var recovered = restored.RecoverInterrupted(restored.UpdatedAtUtc.AddSeconds(1)).RequireValue();
            Assert.True((await commands.UpdateFromAsync(restored, recovered, token)).IsSuccess);
            Assert.Equal(DownloadPhase.Queued, (await queries.FindAsync(restored.Id, token))?.Phase);

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var canceled = queries.FindDuplicateAsync(Key(102), cancel.Token).AsTask();
            pending = queries.FindDuplicateAsync(Key(101), token).AsTask();
            Assert.False(canceled.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(token));
            Assert.False(pending.IsCompleted);
            Assert.False(warm.IsCompleted);
            Assert.Equal(2, await queries.GetHistoryPreviewCountAsync(101, token));

            Assert.True((await commands.DeleteHistoryAsync(old.Id, token)).IsSuccess);
            if (clear) Assert.True((await commands.ClearHistoryAsync(token)).IsSuccess);
            Assert.True((await commands.AddHistoryAsync(History("old", 104), token)).IsSuccess);
            Assert.True((await commands.AddHistoryAsync(History("copy", 104), token)).IsSuccess);
            var running = recovered.Start(recovered.UpdatedAtUtc.AddSeconds(1)).RequireValue();
            Assert.True((await commands.UpdateFromAsync(recovered, running, token)).IsSuccess);
            var completed = running.Complete(new DownloadCompletion(1, "finished", null),
                running.UpdatedAtUtc.AddSeconds(1)).RequireValue();
            Assert.True((await commands.CompleteAsync(completed, DownloadHistoryRecord.FromCompletedTask(completed),
                running.Version, token)).IsSuccess);
            Assert.True((await reservations.AddAsync(_fixture.CreatePausedTask("paused", cid: 105), token)).IsSuccess);
            Assert.True((await reservations.AddAsync(_fixture.CreatePausedTask("deleted", cid: 106), token)).IsSuccess);
            Assert.True((await commands.DeleteAsync(new DownloadTaskId("deleted"), token)).IsSuccess);
        }
        finally
        {
            pause.Release.TrySetResult();
            await warm.ConfigureAwait(true);
        }

        Assert.Equal(DownloadDuplicateKind.None, await pending.WaitAsync(token));
        Assert.Equal(clear ? DownloadDuplicateKind.None : DownloadDuplicateKind.Completed,
            await queries.FindDuplicateAsync(Key(102), token));
        Assert.Equal(DownloadDuplicateKind.Completed, await queries.FindDuplicateAsync(Key(103), token));
        Assert.Equal(DownloadDuplicateKind.Active, await queries.FindDuplicateAsync(Key(105), token));
        Assert.Equal(DownloadDuplicateKind.None, await queries.FindDuplicateAsync(Key(106), token));
        Assert.Equal(clear ? 3 : 4, await queries.GetHistoryPreviewCountAsync(101, token));
        Assert.True((await commands.DeleteHistoryAsync(old.Id, token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.Completed, await queries.FindDuplicateAsync(Key(104), token));
        Assert.True((await commands.DeleteHistoryAsync(new DownloadTaskId("copy"), token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.None, await queries.FindDuplicateAsync(Key(104), token));
    }

    [Fact]
    public async Task DeletingCorruptCopyDuringScanPreservesValidCopyAndReimport()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var database = CreateDatabase();
        var pause = new ScanPause();
        var queries = new SqliteDownloadStoreQueries(database, _fixture.Clock, pause.WaitAsync);
        var commands = new SqliteDownloadStoreCommands(database);
        var corrupt = History("bad", 101);
        Assert.True((await commands.AddHistoryAsync(History("valid", 101), token)).IsSuccess);
        Assert.True((await commands.AddHistoryAsync(corrupt, token)).IsSuccess);
        await _fixture.CorruptHistoryPublishedArtifactsAsync(corrupt.Id.Value);

        var warm = queries.WarmHistoryAsync(token);
        try
        {
            await pause.Opened.Task.WaitAsync(token);
            Assert.True((await commands.DeleteHistoryAsync(corrupt.Id, token)).IsSuccess);
            Assert.True((await commands.AddHistoryAsync(History("bad", 202), token)).IsSuccess);
        }
        finally
        {
            pause.Release.TrySetResult();
            await warm.ConfigureAwait(true);
        }

        Assert.Equal(DownloadDuplicateKind.Completed, await queries.FindDuplicateAsync(Key(101), token));
        Assert.Equal(DownloadDuplicateKind.Completed, await queries.FindDuplicateAsync(Key(202), token));
        Assert.Equal(2, await queries.GetHistoryPreviewCountAsync(101, token));
        Assert.Empty(await new SqliteDownloadStoreQuarantine(database).GetRecordsAsync(token));
    }

    [Fact]
    public async Task ColdPreviewCountsReadableRowsUpToLimitWithoutStartingWarmup()
    {
        var token = TestContext.Current.CancellationToken;
        using var database = CreateDatabase();
        var queries = new SqliteDownloadStoreQueries(database, _fixture.Clock,
            _ => throw new InvalidOperationException("Preview unexpectedly started a full history scan."));
        var commands = new SqliteDownloadStoreCommands(database);
        Assert.True((await commands.AddHistoryAsync(History("bad", 303), token)).IsSuccess);
        Assert.True((await commands.AddHistoryAsync(History("first", 101), token)).IsSuccess);
        Assert.True((await commands.AddHistoryAsync(History("second", 202), token)).IsSuccess);
        await _fixture.CorruptHistoryPublishedArtifactsAsync("bad");

        Assert.Equal(1, await queries.GetHistoryPreviewCountAsync(1, token));
        Assert.Equal(2, await queries.GetHistoryPreviewCountAsync(101, token));
        var quarantine = new SqliteDownloadStoreQuarantine(database);
        Assert.Equal("bad", Assert.Single(await quarantine.GetRecordsAsync(token)).RecordId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedWarmupCanBeRetried(bool cancel)
    {
        var token = TestContext.Current.CancellationToken;
        using var database = CreateDatabase();
        var commands = new SqliteDownloadStoreCommands(database);
        Assert.True((await commands.AddHistoryAsync(History("before", 101), token)).IsSuccess);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var attempts = 0;
        var queries = new SqliteDownloadStoreQueries(database, _fixture.Clock, async scanToken =>
        {
            if (++attempts == 1)
            {
                if (!cancel) throw new IOException("Injected scan failure.");
                await stop.CancelAsync().ConfigureAwait(true);
                scanToken.ThrowIfCancellationRequested();
            }
        });
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queries.WarmHistoryAsync(stop.Token));
        else await Assert.ThrowsAsync<IOException>(() => queries.WarmHistoryAsync(stop.Token));

        Assert.True((await commands.AddHistoryAsync(History("after", 202), token)).IsSuccess);
        await queries.WarmHistoryAsync(token);
        Assert.Equal(DownloadDuplicateKind.Completed, await queries.FindDuplicateAsync(Key(101), token));
        Assert.Equal(DownloadDuplicateKind.Completed, await queries.FindDuplicateAsync(Key(202), token));
        Assert.Equal(2, await queries.GetHistoryPreviewCountAsync(101, token));
    }

    private SqliteDownloadStoreDatabase CreateDatabase() => new(
        new SqliteDownloadTaskStoreOptions(Path.Combine(_fixture.TempDirectory, "download.db")),
        _fixture.Clock, NullLogger.Instance, typeof(SqliteDownloadTaskStore));

    private DownloadHistoryRecord History(string id, long cid) =>
        DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask(id, cid, cid: cid));

    private static DownloadDuplicateKey Key(long cid) =>
        DownloadDuplicateKey.From(cid, DownloadContentSelection.None with { Video = true });

    private sealed class ScanPause
    {
        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync(CancellationToken token)
        {
            Opened.TrySetResult();
            return Release.Task.WaitAsync(token);
        }
    }
}
