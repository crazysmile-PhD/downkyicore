using System.Collections.Immutable;
using DownKyi.Application.Downloads;
using DownKyi.Application.Settings;
using DownKyi.Application.Time;
using DownKyi.Domain.Downloads;
using DownKyi.Infrastructure.Downloads;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Tests;

public sealed class SqliteDownloadStoreHistoryTests : IDisposable
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReimportedHistoryDoesNotInheritThePreviousRowsQuarantine(bool quarantine, bool individual)
    {
        var token = TestContext.Current.CancellationToken;
        const string id = "review-history-id";
        var old = DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask(id, 101, cid: 101));
        var replacement = DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask(id, 202, cid: 202));
        using (var store = _fixture.CreateStore())
        {
            var service = DownloadHistoryService.CreateForSharedStore(store);
            Assert.True((await service.AddAsync(old, token)).IsSuccess);
            if (quarantine)
            {
                await _fixture.CorruptHistoryPublishedArtifactsAsync(id);
                Assert.Empty(await service.GetByCidAsync(101, token));
                Assert.Equal(id, Assert.Single(await store.GetQuarantinedRecordsAsync(token)).RecordId);
            }
            Assert.True((individual ? await service.DeleteAsync(old.Id, token) : await service.ClearAsync(token)).IsSuccess);
            Assert.True((await service.AddAsync(replacement, token)).IsSuccess);
        }
        using var reopened = _fixture.CreateStore();
        using var connection = await _fixture.OpenConnectionAsync(readOnly: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM download_history WHERE id=@id AND cid=202";
        command.Parameters.AddWithValue("@id", id);
        Assert.Equal(1L, Assert.IsType<long>(await command.ExecuteScalarAsync(token)));
        var read = DownloadHistoryService.CreateForSharedStore(reopened);
        var page = await read.GetPageAsync(null, 10, token);
        Assert.Single(page.Items);
        Assert.Single(await read.GetByCidAsync(202, token));
        Assert.Single(await read.GetByCidsAsync([101, 202], token));
        Assert.Empty(await reopened.GetQuarantinedRecordsAsync(token));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyMigrationKeepsPreviouslyImportedDatabaseAndItsNewerHistory(
        bool leaveLegacyWal, bool interruptedBeforeDatabaseMove)
    {
        var token = TestContext.Current.CancellationToken;
        var oldRoot = Path.Combine(_fixture.TempDirectory, "old", "Storage");
        var newRoot = Path.Combine(_fixture.TempDirectory, "new", "Storage");
        var legacyDb = Path.Combine(oldRoot, "Data.db");
        var migratedDb = Path.Combine(newRoot, "Data.db");
        var file = Path.Combine(_fixture.TempDirectory, "download.db");
        Directory.CreateDirectory(oldRoot);
        using var store = _fixture.CreateStore();
        var old = DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask("prior", 101, cid: 202));
        await store.InitializeAsync(token);
        using (var live = await _fixture.OpenConnectionAsync(readOnly: false))
        {
            using var command = live.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await command.ExecuteNonQueryAsync(token);
            Assert.True((await store.AddHistoryAsync(old, token)).IsSuccess);
            File.Copy(file, legacyDb);
            File.Copy(file + "-wal", legacyDb + "-wal");
        }

        async Task<long> ReadAsync(bool clear)
        {
            using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = migratedDb,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            await reader.OpenAsync(token).ConfigureAwait(false);
            using var cmd = reader.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(cid), 0) FROM download_history";
            var cid = Assert.IsType<long>(await cmd.ExecuteScalarAsync(token).ConfigureAwait(false));
            if (clear)
            {
                cmd.CommandText = "DELETE FROM download_history";
                Assert.Equal(1, await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false));
            }
            return cid;
        }

        if (interruptedBeforeDatabaseMove)
        {
            Directory.CreateDirectory(newRoot);
            var wal = await File.ReadAllBytesAsync(legacyDb + "-wal", token);
            wal[^1] ^= 1;
            await File.WriteAllBytesAsync(migratedDb + "-wal", wal, token);
            Storage.ApplicationDataPaths.CopyDirectoryIfMissing(oldRoot, newRoot);
            Assert.False(File.Exists(migratedDb));
            Assert.Equal(wal, await File.ReadAllBytesAsync(migratedDb + "-wal", token));
            Assert.Empty(Directory.GetFiles(newRoot, "*.tmp"));
            File.Copy(legacyDb + "-wal", migratedDb + "-wal", overwrite: true);
        }

        Storage.ApplicationDataPaths.CopyDirectoryIfMissing(oldRoot, newRoot);
        Assert.True(File.Exists(migratedDb));
        Assert.Equal(202, await ReadAsync(true));
        Assert.Equal(0, await ReadAsync(false));
        using (var next = new SqliteDownloadTaskStore(new SqliteDownloadTaskStoreOptions(migratedDb), _fixture.Clock))
        {
            var recent = DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask("recent", 303, cid: 303));
            Assert.True((await next.AddHistoryAsync(recent, token)).IsSuccess);
            Assert.Equal("recent", Assert.Single((await next.GetHistoryPageAsync(null, 10, token)).Items).Id.Value);
        }
        using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = migratedDb,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString());
        SqliteConnection.ClearPool(pool);
        Assert.Equal(303, await ReadAsync(false));
        Assert.False(File.Exists(migratedDb + "-wal"));
        if (!leaveLegacyWal) File.Move(legacyDb + "-wal", Path.Combine(_fixture.TempDirectory, "saved-wal"));
        Storage.ApplicationDataPaths.CopyDirectoryIfMissing(oldRoot, newRoot);
        Assert.Equal(303, await ReadAsync(false));
        using (var final = new SqliteDownloadTaskStore(new SqliteDownloadTaskStoreOptions(migratedDb), _fixture.Clock))
        {
            var rows = (await final.GetHistoryPageAsync(null, 10, token)).Items;
            Assert.Equal("recent", Assert.Single(rows).Id.Value);
        }
        SqliteConnection.ClearPool(pool);
    }

    private static readonly string[] PagingTitles = ["alpha", "alpha", "\U00010000", "\uE000", "omega", "alpha"];
    private readonly SqliteDownloadStoreFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task ReopeningAfterRetryKeepsOnlyThePreviousAttemptPendingForCleanup()
    {
        var token = TestContext.Current.CancellationToken;
        DownloadTask failed;
        DownloadTask retried;
        using (var store = _fixture.CreateStore())
        {
            var running = await AddRunningCleanupTaskAsync(store);
            failed = running.Fail(new DownloadFailure("download.transfer.network", "Network failure", true),
                running.UpdatedAtUtc.AddSeconds(1)).RequireValue();
            Assert.True((await store.UpdateAsync(failed, running.Version, token)).IsSuccess);
            retried = failed.Retry(failed.UpdatedAtUtc.AddSeconds(1)).RequireValue();
            Assert.False((await store.UpdateAsync(retried, running.Version, token)).IsSuccess);
            Assert.Empty(await store.GetPendingStagingCleanupAsync(token));
            Assert.True((await store.UpdateAsync(retried, failed.Version, token)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        var queued = Assert.IsType<DownloadTask>(await reopened.FindAsync(failed.Id, token));
        Assert.Equal(DownloadPhase.Queued, queued.Phase);
        Assert.NotEqual(failed.Output.StagingToken, queued.Output.StagingToken);
        Assert.Equal(retried.Output.StagingToken, queued.Output.StagingToken);
        Assert.Equal(new DownloadStagingCleanup(failed.Id, failed.Output.BasePath, failed.Output.StagingToken),
            Assert.Single(await reopened.GetPendingStagingCleanupAsync(token)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionTransfersStagingOwnershipAtomically(bool failCleanupWrite)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = _fixture.CreateStore();
        var running = await AddRunningCleanupTaskAsync(store);
        var key = DownloadDuplicateKey.From(running.Metadata.Media.Cid, running.Plan.RequestedContent);
        Assert.Equal(DownloadDuplicateKind.Active, await store.FindDuplicateAsync(key, token));
        var completed = running.Complete(new DownloadCompletion(1, "finished", "0 B/s"),
            running.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        if (failCleanupWrite)
        {
            using var connection = await _fixture.OpenConnectionAsync(readOnly: false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_cleanup_ownership BEFORE INSERT ON download_staging_cleanup
                BEGIN SELECT RAISE(ABORT, 'injected cleanup ownership failure'); END;
                """;
            await command.ExecuteNonQueryAsync(token);
            await Assert.ThrowsAsync<SqliteException>(() => store.CompleteAsync(
                completed, DownloadHistoryRecord.FromCompletedTask(completed), running.Version, token));

            Assert.Equal(DownloadDuplicateKind.Active, await store.FindDuplicateAsync(key, token));
            Assert.Equal(DownloadPhase.Downloading, (await store.FindAsync(running.Id, token))?.Phase);
            Assert.Empty((await store.GetHistoryPageAsync(null, 10, token)).Items);
            Assert.Empty(await store.GetPendingStagingCleanupAsync(token));
            Assert.True((await store.DeleteAsync(running.Id, token)).IsSuccess);
            Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key, token));
        }
        else
        {
            Assert.True((await store.CompleteAsync(completed,
                DownloadHistoryRecord.FromCompletedTask(completed), running.Version, token)).IsSuccess);

            Assert.Equal(DownloadDuplicateKind.Completed, await store.FindDuplicateAsync(key, token));
            Assert.Null(await store.FindAsync(running.Id, token));
            Assert.Single((await store.GetHistoryPageAsync(null, 10, token)).Items);
            var cleanup = Assert.Single(await store.GetPendingStagingCleanupAsync(token));
            Assert.Equal(running.Id, cleanup.TaskId);
            Assert.Equal(running.Output.BasePath, cleanup.OutputBasePath);
            Assert.Equal(running.Output.StagingToken, cleanup.StagingToken);
        }
    }

    [Fact]
    public async Task DuplicateLookupKeepsEachCompletedCopyWhenRedownloading()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = _fixture.CreateStore();
        var key = DownloadDuplicateKey.From(101, DownloadContentSelection.None with { Video = true });
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key, token));
        foreach (var id in new[] { "first", "redownload" })
        {
            var queued = _fixture.CreateQueuedTask(id, Path.Combine(_fixture.TempDirectory, id), cid: key.Cid);
            Assert.True((await store.AddAsync(queued, token)).IsSuccess);
            Assert.Equal(DownloadDuplicateKind.Active, await store.FindDuplicateAsync(key, token));
            var running = queued.Start(queued.UpdatedAtUtc.AddSeconds(1)).RequireValue();
            Assert.True((await store.UpdateFromAsync(queued, running, token)).IsSuccess);
            var completed = running.Complete(new DownloadCompletion(1, "finished", null),
                running.UpdatedAtUtc.AddSeconds(1)).RequireValue();
            Assert.True((await store.CompleteAsync(completed, DownloadHistoryRecord.FromCompletedTask(completed),
                running.Version, token)).IsSuccess);
            Assert.Equal(DownloadDuplicateKind.Completed, await store.FindDuplicateAsync(key, token));
        }

        Assert.True((await store.DeleteHistoryAsync(new DownloadTaskId("first"), token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.Completed, await store.FindDuplicateAsync(key, token));
        Assert.True((await store.ClearHistoryAsync(token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key, token));
    }

    [Fact]
    public async Task ReimportingExistingHistoryKeepsOnlyTheStoredSelection()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = _fixture.CreateStore();
        var history = DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask("import", 1));
        var key = DownloadDuplicateKey.From(history.Cid, history.EffectiveRequestedContent);
        var legacy = new DownloadHistoryRecord(history.Id, history.Cid, 0, 1, "title", "episode", "00:10",
            "AVC", 80, "1080P", "AAC", null, [], 1, "finished", null);
        Assert.Empty(await store.GetUnfinishedAsync(token));
        Assert.True((await store.AddHistoryAsync(history, token)).IsSuccess);
        Assert.True((await store.AddHistoryAsync(history, token)).IsSuccess);
        Assert.True((await store.AddHistoryAsync(legacy, token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.Completed, await store.FindDuplicateAsync(key, token));
        var legacyKey = DownloadDuplicateKey.From(history.Cid, legacy.EffectiveRequestedContent);
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(legacyKey, token));
        Assert.True((await store.DeleteHistoryAsync(history.Id, token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key, token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagingOwnershipSurvivesHistoryRemovalAndAcknowledgesOnlyExactIdentity(bool clearAll)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = _fixture.CreateStore();
        var running = await AddRunningCleanupTaskAsync(store);
        var completed = running.Complete(new DownloadCompletion(1, "finished", "0 B/s"),
            running.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        Assert.True((await store.CompleteAsync(completed,
            DownloadHistoryRecord.FromCompletedTask(completed), running.Version, token)).IsSuccess);
        if (clearAll)
        {
            await store.ClearHistoryAsync(token);
        }
        else
        {
            await store.DeleteHistoryAsync(running.Id, token);
        }
        Assert.Empty((await store.GetHistoryPageAsync(null, 10, token)).Items);
        var cleanup = Assert.Single(await store.GetPendingStagingCleanupAsync(token));

        await store.CompleteStagingCleanupAsync(cleanup with { StagingToken = Guid.NewGuid().ToString("N") }, token);
        await store.CompleteStagingCleanupAsync(cleanup with { OutputBasePath = cleanup.OutputBasePath + "-other" }, token);
        Assert.Single(await store.GetPendingStagingCleanupAsync(token));
        Assert.True((await store.CompleteStagingCleanupAsync(cleanup, token)).IsSuccess);
        Assert.True((await store.CompleteStagingCleanupAsync(cleanup, token)).IsSuccess);
        Assert.Empty(await store.GetPendingStagingCleanupAsync(token));
    }

    private async Task<DownloadTask> AddRunningCleanupTaskAsync(SqliteDownloadTaskStore store)
    {
        var token = TestContext.Current.CancellationToken;
        var queued = _fixture.CreateQueuedTask("cleanup-transaction", Path.Combine(_fixture.TempDirectory, "output"));
        Assert.True((await store.AddAsync(queued, token).ConfigureAwait(false)).IsSuccess);
        var running = queued.Start(queued.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        Assert.True((await store.UpdateAsync(running, queued.Version, token).ConfigureAwait(false)).IsSuccess);
        return running;
    }

    [Fact]
    public async Task CompletedHistoryRetainsFinalizedRequestedContentAcrossRestart()
    {
        var expected = DownloadHistoryRecord.FromCompletedTask(
            _fixture.CreateCompletedTask("video-only-history", 123));
        using (var first = _fixture.CreateStore())
        {
            Assert.True((await first.AddHistoryAsync(
                expected,
                TestContext.Current.CancellationToken)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        var key = DownloadDuplicateKey.From(expected.Cid, expected.EffectiveRequestedContent);
        Assert.Equal(DownloadDuplicateKind.Completed, await reopened.FindDuplicateAsync(key, TestContext.Current.CancellationToken));
        var restored = Assert.Single((await reopened.GetHistoryPageAsync(
            null,
            10,
            TestContext.Current.CancellationToken)).Items);

        Assert.Equal(expected.RequestedContent, restored.RequestedContent);
        Assert.True(restored.RequestedContent?.Video);
        Assert.False(restored.RequestedContent?.Audio);
    }

    [Fact]
    public async Task HistoryCandidateQueryReturnsOnlyTheRequestedCid()
    {
        using var store = _fixture.CreateStore();
        var expected = DownloadHistoryRecord.FromCompletedTask(
            _fixture.CreateCompletedTask("history-cid-match", 200, cid: 101));
        var unrelated = DownloadHistoryRecord.FromCompletedTask(
            _fixture.CreateCompletedTask("history-cid-other", 100, cid: 202));
        Assert.True((await store.AddHistoryAsync(
            expected,
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await store.AddHistoryAsync(
            unrelated,
            TestContext.Current.CancellationToken)).IsSuccess);

        var candidates = await store.GetHistoryByCidAsync(
            101,
            TestContext.Current.CancellationToken);

        Assert.Equal(expected.Id, Assert.Single(candidates).Id);
    }

    [Fact]
    public async Task HistoryBatchQueryReturnsAllRequestedCidsOnly()
    {
        using var store = _fixture.CreateStore();
        foreach (var cid in new long[] { 101, 202, 303 })
        {
            Assert.True((await store.AddHistoryAsync(
                DownloadHistoryRecord.FromCompletedTask(
                    _fixture.CreateCompletedTask($"history-{cid}", cid, cid: cid)),
                TestContext.Current.CancellationToken)).IsSuccess);
        }

        var candidates = await store.GetHistoryByCidsAsync(
            [101, 303],
            TestContext.Current.CancellationToken);

        Assert.Equal([101L, 303L], candidates.Select(record => record.Cid).Order().ToArray());
        foreach (var record in candidates)
        {
            var key = DownloadDuplicateKey.From(record.Cid, record.EffectiveRequestedContent);
            Assert.Equal(DownloadDuplicateKind.Completed, await store.FindDuplicateAsync(key, TestContext.Current.CancellationToken));
        }
        Assert.Equal(2, await store.GetHistoryPreviewCountAsync(2, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task HistoryScanKeepsDifferentSelectionsAndQualitiesForTheSameCid()
    {
        using var store = _fixture.CreateStore();
        var token = TestContext.Current.CancellationToken;
        var video = DownloadContentSelection.None with { Video = true };
        var audio = DownloadContentSelection.None with { Audio = true };
        DownloadContentSelection?[] selections = [video, video, audio, null, video];
        for (var i = 0; i < selections.Length; i++)
        {
            var record = new DownloadHistoryRecord(new DownloadTaskId($"selection-{i}"), 101, 0, i,
                "Title", "Episode", "01:00", "AVC", i, $"quality-{i}", $"codec-{i}", null, [],
                i + 1, "finished", null, selections[i]);
            Assert.True((await store.AddHistoryAsync(record, token)).IsSuccess);
        }

        Assert.Empty(await store.GetUnfinishedAsync(token));
        var page = await store.GetHistoryPageAsync(null, 100, token, DownloadFinishedSort.DownloadAsc);
        Assert.Equal(selections.Length, page.Items.Count);
        for (var i = 0; i < selections.Length; i++)
        {
            var record = page.Items[i];
            Assert.Equal(selections[i], record.RequestedContent);
            Assert.Equal($"quality-{i}", record.ResolutionName);
            Assert.Equal($"codec-{i}", record.AudioCodecName);
            var key = DownloadDuplicateKey.From(record.Cid, record.EffectiveRequestedContent);
            Assert.Equal(DownloadDuplicateKind.Completed, await store.FindDuplicateAsync(key, token));
            Assert.True((await store.DeleteHistoryAsync(record.Id, token)).IsSuccess);
            var remaining = selections.Skip(i + 1).Contains(selections[i]);
            Assert.Equal(remaining ? DownloadDuplicateKind.Completed : DownloadDuplicateKind.None,
                await store.FindDuplicateAsync(key, token));
        }

        Assert.Equal(0, await store.GetHistoryPreviewCountAsync(101, token));
    }

    [Fact]
    public async Task DuplicateKeysUseLegacyDefaultsAndQuarantineMalformedSelections()
    {
        using var store = _fixture.CreateStore();
        var token = TestContext.Current.CancellationToken;
        foreach (var id in new[] { "legacy", "malformed" })
        {
            var record = DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask(id, 123, cid: 101));
            Assert.True((await store.AddHistoryAsync(record, token)).IsSuccess);
        }
        using (var connection = await _fixture.OpenConnectionAsync(readOnly: false))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE download_history SET requested_content = CASE id WHEN 'legacy' THEN NULL ELSE 'invalid' END
                """;
            await command.ExecuteNonQueryAsync(token);
        }

        var key = DownloadDuplicateKey.From(101, DownloadContentSelection.All);
        Assert.Equal(DownloadDuplicateKind.Completed, await store.FindDuplicateAsync(key, token));
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key with { Cover = false }, token));
        Assert.Equal("malformed", Assert.Single(await store.GetQuarantinedRecordsAsync(token)).RecordId);
        Assert.Equal(1, await store.GetHistoryPreviewCountAsync(101, token));
    }

    [Fact]
    public async Task UnreadableHistoryDoesNotBlockTheFirstDownloadBeforeOpeningHistory()
    {
        using var store = _fixture.CreateStore();
        var token = TestContext.Current.CancellationToken;
        var history = DownloadHistoryRecord.FromCompletedTask(
            _fixture.CreateCompletedTask("bad-history", 200, cid: 101));
        Assert.True((await store.AddHistoryAsync(history, token)).IsSuccess);
        await _fixture.CorruptHistoryPublishedArtifactsAsync("bad-history");

        var key = DownloadDuplicateKey.From(history.Cid, history.EffectiveRequestedContent);
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key, token));
        Assert.Equal("bad-history", Assert.Single(await store.GetQuarantinedRecordsAsync(token)).RecordId);
        Assert.Equal(0, await store.GetHistoryPreviewCountAsync(101, token));
    }

    [Fact]
    public async Task HistoryCandidateQueryQuarantinesCorruptMatchingRecords()
    {
        using var store = _fixture.CreateStore();
        var valid = DownloadHistoryRecord.FromCompletedTask(
            _fixture.CreateCompletedTask("history-cid-valid", 200, cid: 101));
        var corrupt = DownloadHistoryRecord.FromCompletedTask(
            _fixture.CreateCompletedTask("history-cid-corrupt", 100, cid: 101));
        Assert.True((await store.AddHistoryAsync(
            valid,
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await store.AddHistoryAsync(
            corrupt,
            TestContext.Current.CancellationToken)).IsSuccess);
        await _fixture.CorruptHistoryPublishedArtifactsAsync("history-cid-corrupt");

        var candidates = await store.GetHistoryByCidAsync(
            101,
            TestContext.Current.CancellationToken);

        Assert.Equal(valid.Id, Assert.Single(candidates).Id);
        var quarantine = Assert.Single(
            await store.GetQuarantinedRecordsAsync(TestContext.Current.CancellationToken));
        Assert.Equal("history-cid-corrupt", quarantine.RecordId);
        var key = DownloadDuplicateKey.From(valid.Cid, valid.EffectiveRequestedContent);
        Assert.Equal(DownloadDuplicateKind.Completed, await store.FindDuplicateAsync(key, TestContext.Current.CancellationToken));
        Assert.Equal(1, await store.GetHistoryPreviewCountAsync(101, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CompletedHistoryRecordRoundTripsEveryFieldAcrossDatabaseReopen()
    {
        var media = Path.Combine(_fixture.TempDirectory, "published.flv");
        var subtitle = Path.Combine(_fixture.TempDirectory, "published.zh-Hant.srt");
        var task = DownloadTask.Create(
            new DownloadTaskId("published-reopen"),
            SqliteDownloadStoreFixture.CreateMetadata("published-reopen"),
            SqliteDownloadStoreFixture.CreatePlan(),
            new DownloadOutput(Path.Combine(_fixture.TempDirectory, "base-without-matching-suffix"), "1.25 GiB"),
            _fixture.Clock.UtcNow);
        task = task.Start(_fixture.Clock.UtcNow.AddSeconds(1)).RequireValue();
        var mediaPublishing = new DownloadPublishingArtifact(
            "media", Path.GetFileName(media), 3, new string('A', 64));
        task = task.BeginPublishingArtifact(mediaPublishing,
            _fixture.Clock.UtcNow.AddSeconds(2)).RequireValue();
        task = task.RecordPublishedArtifact(mediaPublishing, media,
            _fixture.Clock.UtcNow.AddSeconds(3)).RequireValue();
        var subtitlePublishing = new DownloadPublishingArtifact(
            "subtitle:zh-Hant", Path.GetFileName(subtitle), 3, new string('B', 64));
        task = task.BeginPublishingArtifact(subtitlePublishing,
            _fixture.Clock.UtcNow.AddSeconds(4)).RequireValue();
        task = task.RecordPublishedArtifact(subtitlePublishing, subtitle,
            _fixture.Clock.UtcNow.AddSeconds(5)).RequireValue();
        var active = task;
        var completed = task.Complete(
            new DownloadCompletion(123, "finished", "24 Mbps"),
            _fixture.Clock.UtcNow.AddSeconds(6)).RequireValue();
        var expected = DownloadHistoryRecord.FromCompletedTask(completed);
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(
                active,
                TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await store.CompleteAsync(
                completed,
                expected,
                active.Version,
                TestContext.Current.CancellationToken)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        var restored = Assert.Single((await reopened.GetHistoryPageAsync(
            null, 10, TestContext.Current.CancellationToken)).Items);

        Assert.Equivalent(expected, restored, strict: true);
        Assert.Null(await reopened.FindAsync(completed.Id, TestContext.Current.CancellationToken));
        Assert.Equal(0, await _fixture.CountDownloadBaseRecordAsync(completed.Id.Value));
        Assert.Equal(1, await _fixture.CountHistoryRecordAsync(completed.Id.Value));
    }

    [Fact]
    public async Task HistoryConflictRollsBackCompletedTransitionAndKeepsRecoverableTask()
    {
        var active = _fixture.CreateQueuedTask("completion-conflict", Path.Combine(_fixture.TempDirectory, "conflict"));
        active = active.Start(_fixture.Clock.UtcNow.AddSeconds(1)).RequireValue();
        var completed = active.Complete(
            new DownloadCompletion(123, "finished", null),
            _fixture.Clock.UtcNow.AddSeconds(2)).RequireValue();
        var history = DownloadHistoryRecord.FromCompletedTask(completed);
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(
            active,
            TestContext.Current.CancellationToken)).IsSuccess);
        await _fixture.InsertHistoryBypassingOwnershipCheckAsync(history);

        var result = await store.CompleteAsync(
            completed,
            history,
            active.Version,
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.store.conflict", result.Error?.Code);
        var restored = await store.FindAsync(active.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(restored);
        Assert.Equal(active.Version, restored.Version);
        Assert.Equal(active.Phase, restored.Phase);
        Assert.Equal(1, await _fixture.CountDownloadBaseRecordAsync(active.Id.Value));
        Assert.Equal(1, await _fixture.CountHistoryRecordAsync(active.Id.Value));
    }

    [Fact]
    public async Task HistoryInsertFailureRollsBackCompletedTransitionAndKeepsRecoverableTask()
    {
        var active = _fixture.CreateQueuedTask("completion-write-failure", Path.Combine(_fixture.TempDirectory, "failure"));
        active = active.Start(_fixture.Clock.UtcNow.AddSeconds(1)).RequireValue();
        var completed = active.Complete(
            new DownloadCompletion(123, "finished", null),
            _fixture.Clock.UtcNow.AddSeconds(2)).RequireValue();
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(
            active,
            TestContext.Current.CancellationToken)).IsSuccess);
        await _fixture.CreateHistoryInsertFailureTriggerAsync();

        await Assert.ThrowsAsync<SqliteException>(() => store.CompleteAsync(
            completed,
            DownloadHistoryRecord.FromCompletedTask(completed),
            active.Version,
            TestContext.Current.CancellationToken));

        var restored = await store.FindAsync(active.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(restored);
        Assert.Equal(active.Version, restored.Version);
        Assert.Equal(active.Phase, restored.Phase);
        Assert.Equal(1, await _fixture.CountDownloadBaseRecordAsync(active.Id.Value));
        Assert.Equal(0, await _fixture.CountHistoryRecordAsync(active.Id.Value));
    }

    [Fact]
    public async Task HistoryUsesStableKeysetPagination()
    {
        using var store = _fixture.CreateStore();
        foreach (var (id, timestamp) in new[]
        {
            ("history-a", 100L),
            ("history-b", 300L),
            ("history-c", 200L)
        })
        {
            Assert.True((await store.AddHistoryAsync(
                DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask(id, timestamp)),
                TestContext.Current.CancellationToken)).IsSuccess);
        }

        var first = await store.GetHistoryPageAsync(null, 2, TestContext.Current.CancellationToken);
        var second = await store.GetHistoryPageAsync(
            first.NextCursor,
            2,
            TestContext.Current.CancellationToken);

        Assert.Equal(["history-b", "history-c"], first.Items.Select(task => task.Id.Value));
        Assert.Equal("history-a", Assert.Single(second.Items).Id.Value);
        Assert.Null(second.NextCursor);
    }

    [Theory]
    [InlineData(DownloadFinishedSort.DownloadAsc)]
    [InlineData(DownloadFinishedSort.DownloadDesc)]
    [InlineData(DownloadFinishedSort.Number)]
    public async Task EveryHistoryOrderPagesThroughTiesUnicodeAndCorruptRows(DownloadFinishedSort sort)
    {
        using var store = _fixture.CreateStore();
        var records = PagingTitles
            .Select((title, index) => new DownloadHistoryRecord(
                new DownloadTaskId($"ordered-{index}"), index + 1, 0, index % 2, title, "part", "00:01", "avc1",
                80, "1080P", "AAC", null, [], 100 + index % 2, "finished", null)).ToArray();
        foreach (var record in records)
            Assert.True((await store.AddHistoryAsync(record, TestContext.Current.CancellationToken)).IsSuccess);
        await _fixture.CorruptHistoryPublishedArtifactsAsync("ordered-5");
        var valid = records.Where(record => record.Id.Value != "ordered-5");
        var expected = sort switch
        {
            DownloadFinishedSort.DownloadAsc => valid.OrderBy(record => record.FinishedTimestamp)
                .ThenBy(record => record.Id.Value, StringComparer.Ordinal),
            DownloadFinishedSort.DownloadDesc => valid.OrderByDescending(record => record.FinishedTimestamp)
                .ThenByDescending(record => record.Id.Value, StringComparer.Ordinal),
            _ => valid.OrderBy(record => record.MainTitle, StringComparer.Ordinal).ThenBy(record => record.Order)
                .ThenBy(record => record.Id.Value, StringComparer.Ordinal)
        };
        var actual = new List<DownloadHistoryRecord>();
        DownloadHistoryCursor? cursor = null;
        do
        {
            var page = await store.GetHistoryPageAsync(cursor, 2, TestContext.Current.CancellationToken, sort);
            Assert.InRange(page.Items.Count, 0, 2);
            actual.AddRange(page.Items);
            Assert.InRange(actual.Count, 0, records.Length);
            cursor = page.NextCursor;
        } while (cursor != null);

        Assert.Equal(expected.Select(record => record.Id), actual.Select(record => record.Id));
        Assert.Equal("ordered-5", Assert.Single(await store.GetQuarantinedRecordsAsync(
            TestContext.Current.CancellationToken)).RecordId);
    }

    [Fact]
    public async Task CorruptHistoryDoesNotTruncateLaterKeysetPages()
    {
        using var store = _fixture.CreateStore();
        foreach (var (id, timestamp) in new[]
        {
            ("history-a", 400L),
            ("history-b", 300L),
            ("history-corrupt", 200L),
            ("history-c", 100L)
        })
        {
            Assert.True((await store.AddHistoryAsync(
                DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask(id, timestamp)),
                TestContext.Current.CancellationToken)).IsSuccess);
        }

        await _fixture.CorruptHistoryPublishedArtifactsAsync("history-corrupt");

        var first = await store.GetHistoryPageAsync(null, 2, TestContext.Current.CancellationToken);
        Assert.NotNull(first.NextCursor);
        var second = await store.GetHistoryPageAsync(
            first.NextCursor,
            2,
            TestContext.Current.CancellationToken);

        Assert.Equal(["history-a", "history-b"], first.Items.Select(item => item.Id.Value));
        Assert.Equal("history-c", Assert.Single(second.Items).Id.Value);
        Assert.Null(second.NextCursor);
        var quarantine = Assert.Single(
            await store.GetQuarantinedRecordsAsync(TestContext.Current.CancellationToken));
        Assert.Equal("download_history", quarantine.SourceTable);
        Assert.Equal("history-corrupt", quarantine.RecordId);
        Assert.Equal("published_artifacts", quarantine.FieldName);
    }
}
