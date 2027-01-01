using System.Collections.Immutable;
using DownKyi.Application.Downloads;
using DownKyi.Application.Time;
using DownKyi.Domain.Downloads;
using DownKyi.Infrastructure.Downloads;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Tests;

public sealed class SqliteDownloadStoreStateTests : IDisposable
{
    private readonly SqliteDownloadStoreFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task PausedTaskPreservesResumeStateAcrossReopen()
    {
        var expected = _fixture.CreatePausedTask("resume-01");
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(expected, TestContext.Current.CancellationToken)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        var restored = Assert.Single(
            await reopened.GetUnfinishedAsync(TestContext.Current.CancellationToken));

        Assert.Equal(expected.Id, restored.Id);
        Assert.Equal(expected.Version, restored.Version);
        Assert.Equal(expected.Phase, restored.Phase);
        Assert.Equal(expected.Transfer.BackendIdentity, restored.Transfer.BackendIdentity);
        Assert.Equal(expected.Transfer.CompletedFileKeys, restored.Transfer.CompletedFileKeys);
        Assert.Equal(expected.Output.StagingToken, restored.Output.StagingToken);
        Assert.Equal(expected.Plan.RequestedContent, restored.Plan.RequestedContent);
        Assert.Equal(expected.Plan.TransferFiles, restored.Plan.TransferFiles);
        Assert.Equal(expected.Progress, restored.Progress);
    }

    [Fact]
    public async Task UnfinishedCandidateQueryReturnsOnlyTheRequestedCid()
    {
        using var store = _fixture.CreateStore();
        var expected = _fixture.CreateQueuedTask(
            "cid-match",
            Path.Combine(_fixture.TempDirectory, "cid-match"),
            cid: 101);
        var unrelated = _fixture.CreateQueuedTask(
            "cid-other",
            Path.Combine(_fixture.TempDirectory, "cid-other"),
            cid: 202);
        Assert.True((await store.AddAsync(
            expected,
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await store.AddAsync(
            unrelated,
            TestContext.Current.CancellationToken)).IsSuccess);

        var candidates = await store.GetUnfinishedByCidAsync(
            101,
            TestContext.Current.CancellationToken);

        Assert.Equal(expected.Id, Assert.Single(candidates).Id);
    }

    [Fact]
    public async Task UnfinishedBatchQueryReturnsAllRequestedCidsOnly()
    {
        using var store = _fixture.CreateStore();
        foreach (var cid in new long[] { 101, 202, 303 })
        {
            Assert.True((await store.AddAsync(
                _fixture.CreateQueuedTask(
                    $"cid-{cid}",
                    Path.Combine(_fixture.TempDirectory, $"cid-{cid}"),
                    cid: cid),
                TestContext.Current.CancellationToken)).IsSuccess);
        }

        var candidates = await store.GetUnfinishedByCidsAsync(
            [101, 303],
            TestContext.Current.CancellationToken);

        Assert.Equal([101L, 303L], candidates.Select(task => task.Metadata.Media.Cid).Order().ToArray());
        foreach (var task in candidates)
        {
            var key = DownloadDuplicateKey.From(task.Metadata.Media.Cid, task.Plan.RequestedContent);
            Assert.Equal(DownloadDuplicateKind.Active, await store.FindDuplicateAsync(key, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task StartupLoadsDuplicateKeysWithoutRequeryingTasksOrHistory()
    {
        var token = TestContext.Current.CancellationToken;
        var paused = _fixture.CreatePausedTask("paused", cid: 101);
        var history = DownloadHistoryRecord.FromCompletedTask(_fixture.CreateCompletedTask("completed", 1, cid: 202));
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(paused, token)).IsSuccess);
            Assert.True((await store.AddHistoryAsync(history, token)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        Assert.Equal(paused.Id, Assert.Single(await reopened.GetUnfinishedAsync(token)).Id);
        await reopened.WarmHistoryAsync(token);
        using var connection = await _fixture.OpenConnectionAsync(readOnly: false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE download_base RENAME TO offline_tasks;
            ALTER TABLE download_history RENAME TO offline_history;
            """;
        await command.ExecuteNonQueryAsync(token);
        try
        {
            var key = DownloadDuplicateKey.From(paused.Metadata.Media.Cid, paused.Plan.RequestedContent);
            Assert.Equal(1, await reopened.GetHistoryPreviewCountAsync(101, token));
            Assert.Equal(DownloadDuplicateKind.Active, await reopened.FindDuplicateAsync(key, token));
            Assert.Equal(DownloadDuplicateKind.Completed, await reopened.FindDuplicateAsync(key with { Cid = history.Cid }, token));
            Assert.Equal(DownloadDuplicateKind.None, await reopened.FindDuplicateAsync(key with { Audio = true }, token));
        }
        finally
        {
            command.CommandText = """
                ALTER TABLE offline_tasks RENAME TO download_base;
                ALTER TABLE offline_history RENAME TO download_history;
                """;
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DuplicateLookupTracksActiveOwnersAndIgnoresRejectedInsertions()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = _fixture.CreateStore();
        var first = _fixture.CreateQueuedTask("first", Path.Combine(_fixture.TempDirectory, "first"), cid: 101);
        var second = _fixture.CreateQueuedTask("second", Path.Combine(_fixture.TempDirectory, "second"), cid: 101);
        var conflict = _fixture.CreateQueuedTask("conflict", first.Output.BasePath, cid: 202);
        var key = DownloadDuplicateKey.From(first.Metadata.Media.Cid, first.Plan.RequestedContent);
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key, token));
        Assert.True((await store.AddAsync(first, token)).IsSuccess);
        Assert.True((await store.AddAsync(second, token)).IsSuccess);
        Assert.False((await store.AddAsync(conflict, token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key with { Cid = 202 }, token));
        Assert.True((await store.DeleteAsync(first.Id, token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.Active, await store.FindDuplicateAsync(key, token));
        var canceled = second.Cancel(second.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        Assert.True((await store.UpdateFromAsync(second, canceled, token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.Active, await store.FindDuplicateAsync(key, token));
        var deleted = canceled.Delete(canceled.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        Assert.True((await store.UpdateFromAsync(canceled, deleted, token)).IsSuccess);
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key, token));
    }

    [Fact]
    public async Task UnreadableTransferFilesDoNotBlockTheFirstDuplicateCheck()
    {
        using var store = _fixture.CreateStore();
        var token = TestContext.Current.CancellationToken;
        var task = _fixture.CreateQueuedTask("bad-files", Path.Combine(_fixture.TempDirectory, "video"), cid: 101);
        Assert.True((await store.AddAsync(task, token)).IsSuccess);
        using (var connection = await _fixture.OpenConnectionAsync(readOnly: false))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE downloading SET download_files = 'invalid' WHERE id = 'bad-files'";
            await command.ExecuteNonQueryAsync(token);
        }

        var key = DownloadDuplicateKey.From(task.Metadata.Media.Cid, task.Plan.RequestedContent);
        Assert.Equal(DownloadDuplicateKind.None, await store.FindDuplicateAsync(key, token));
        Assert.Equal("bad-files", Assert.Single(await store.GetQuarantinedRecordsAsync(token)).RecordId);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("""{"video":true,"video":false}""")]
    public async Task UnfinishedCandidateQueryQuarantinesCorruptMatchingRecords(string payload)
    {
        using var store = _fixture.CreateStore();
        var valid = _fixture.CreateQueuedTask(
            "cid-valid",
            Path.Combine(_fixture.TempDirectory, "cid-valid"),
            cid: 101);
        var corrupt = _fixture.CreateQueuedTask(
            "cid-corrupt",
            Path.Combine(_fixture.TempDirectory, "cid-corrupt"),
            cid: 101);
        Assert.True((await store.AddAsync(
            valid,
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await store.AddAsync(
            corrupt,
            TestContext.Current.CancellationToken)).IsSuccess);
        await _fixture.CorruptRequestedAssetsAsync("cid-corrupt", payload);

        var key = DownloadDuplicateKey.From(valid.Metadata.Media.Cid, valid.Plan.RequestedContent);
        Assert.Equal(DownloadDuplicateKind.Active, await store.FindDuplicateAsync(key, TestContext.Current.CancellationToken));

        var candidates = await store.GetUnfinishedByCidAsync(
            101,
            TestContext.Current.CancellationToken);

        Assert.Equal(valid.Id, Assert.Single(candidates).Id);
        var quarantine = Assert.Single(
            await store.GetQuarantinedRecordsAsync(TestContext.Current.CancellationToken));
        Assert.Equal("cid-corrupt", quarantine.RecordId);
    }

    [Fact]
    public async Task PendingPublicationSurvivesDatabaseReopenWithoutBecomingPublished()
    {
        var task = DownloadTask.Create(
            new DownloadTaskId("publishing-reopen"),
            SqliteDownloadStoreFixture.CreateMetadata("publishing-reopen"),
            SqliteDownloadStoreFixture.CreatePlan(),
            new DownloadOutput(Path.Combine(_fixture.TempDirectory, "output"), null),
            _fixture.Clock.UtcNow);
        task = task.Start(_fixture.Clock.UtcNow.AddSeconds(1)).RequireValue();
        var publishing = new DownloadPublishingArtifact(
            "media", "output.mp4", 3, new string('A', 64));
        task = task.BeginPublishingArtifact(publishing, _fixture.Clock.UtcNow.AddSeconds(2))
            .RequireValue();
        Assert.False(task.Complete(new DownloadCompletion(123, "finished", null),
            _fixture.Clock.UtcNow.AddSeconds(3)).IsSuccess);
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(task, TestContext.Current.CancellationToken)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        var restored = Assert.Single(
            await reopened.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Equal(publishing, restored.Output.PublishingArtifact);
        Assert.Empty(restored.Output.PublishedArtifacts);
        var canceled = restored.Cancel(restored.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        var publishedAfterCancel = canceled.RecordPublishedArtifact(publishing,
            Path.Combine(_fixture.TempDirectory, publishing.FileName),
            canceled.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        Assert.Equal(DownloadPhase.Canceled, publishedAfterCancel.Phase);
        Assert.Null(publishedAfterCancel.Output.PublishingArtifact);
    }

    [Fact]
    public async Task TypedNfoRequestRoundTripsAcrossReopen()
    {
        var expected = _fixture.CreatePausedTask("nfo-resume", nfoRequest: SqliteDownloadStoreFixture.CreateNfoRequest());
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(expected, TestContext.Current.CancellationToken)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        var restored = Assert.Single(
            await reopened.GetUnfinishedAsync(TestContext.Current.CancellationToken));

        var request = Assert.IsType<DownloadNfoRequest>(restored.Plan.NfoRequest);
        Assert.Equal("Saved title", request.Title);
        Assert.Equal("Saved plot", request.Plot);
        Assert.Equal("2026", request.Year);
        Assert.Equal(["genre", "genre"], request.Genres);
        Assert.Equal(["tag"], request.Tags);
        Assert.Equal([new DownloadNfoActor("actor", "role")], request.Actors);
        Assert.Equal(new DownloadNfoUniqueId("bilibili", "BV1NFO"), request.BilibiliId);
        Assert.Equal("2026-09-09", request.Premiered);
        Assert.Equal([new DownloadNfoRating("bilibili", 9.5f, 10, true)], request.Ratings);
    }

    [Fact]
    public async Task TypedRequestedContentAndSubtitleSelectionRoundTripAcrossReopen()
    {
        var expected = new DownloadContentSelection(
            Audio: true,
            Video: false,
            Danmaku: true,
            Subtitle: true,
            Cover: true) with
        {
            MediaKind = DownloadMediaKind.Dash,
            SelectedSubtitleTrackIds = ImmutableArray.Create(11L, 22L),
            DefaultSubtitleTrackId = 22,
            PreferredSubtitleLanguage = SubtitleLanguagePreference.ChineseTraditional,
            PreferredSubtitleType = SubtitleTypePreference.Ai,
            DanmakuOutputFormat = DownloadDanmakuOutputFormat.Ass |
                                  DownloadDanmakuOutputFormat.Xml
        };
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(
                _fixture.CreatePausedTask("typed-content", requestedContent: expected),
                TestContext.Current.CancellationToken)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        var restored = Assert.Single(
            await reopened.GetUnfinishedAsync(TestContext.Current.CancellationToken));

        var actual = restored.Plan.RequestedContent;
        Assert.Equal(expected.Audio, actual.Audio);
        Assert.Equal(expected.Video, actual.Video);
        Assert.Equal(expected.Danmaku, actual.Danmaku);
        Assert.Equal(expected.Subtitle, actual.Subtitle);
        Assert.Equal(expected.Cover, actual.Cover);
        Assert.Equal(expected.MediaKind, actual.MediaKind);
        Assert.True(expected.SelectedSubtitleTrackIds.HasValue);
        Assert.True(actual.SelectedSubtitleTrackIds.HasValue);
        Assert.Equal(
            expected.SelectedSubtitleTrackIds.GetValueOrDefault().ToArray(),
            actual.SelectedSubtitleTrackIds.GetValueOrDefault().ToArray());
        Assert.Equal(expected.DefaultSubtitleTrackId, actual.DefaultSubtitleTrackId);
        Assert.Equal(expected.PreferredSubtitleLanguage, actual.PreferredSubtitleLanguage);
        Assert.Equal(expected.PreferredSubtitleType, actual.PreferredSubtitleType);
        Assert.Equal(expected.DanmakuOutputFormat, actual.DanmakuOutputFormat);
        using var connection = await _fixture.OpenReadOnlyConnectionAsync().ConfigureAwait(true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT need_download_content FROM download_base WHERE id = 'typed-content'";
        var json = Assert.IsType<string>(
            await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        using var payload = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(11, payload.RootElement.EnumerateObject().Count());
        Assert.Equal("dash", payload.RootElement.GetProperty("mediaKind").GetString());
        Assert.Equal(3, payload.RootElement.GetProperty("danmakuOutputFormat").GetInt32());
        Assert.True(payload.RootElement.GetProperty("downloadAudio").GetBoolean());
        Assert.False(payload.RootElement.GetProperty("downloadVideo").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("downloadDanmaku").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("downloadSubtitle").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("downloadCover").GetBoolean());
        Assert.Equal([11L, 22L], payload.RootElement.GetProperty("selectedSubtitleTrackIds")
            .EnumerateArray().Select(item => item.GetInt64()));
        Assert.Equal(22, payload.RootElement.GetProperty("defaultSubtitleTrackId").GetInt64());
        Assert.Equal(2, payload.RootElement.GetProperty("preferredSubtitleLanguage").GetInt32());
        Assert.Equal(1, payload.RootElement.GetProperty("preferredSubtitleType").GetInt32());
    }

    [Fact]
    public async Task UpdateRejectsAStaleVersion()
    {
        var original = DownloadTask.Create(
            new DownloadTaskId("versioned"),
            SqliteDownloadStoreFixture.CreateMetadata("Versioned"),
            SqliteDownloadStoreFixture.CreatePlan(),
            new DownloadOutput("output", null),
            _fixture.Clock.UtcNow);
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(original, TestContext.Current.CancellationToken)).IsSuccess);
        var started = original.Start(_fixture.Clock.UtcNow.AddSeconds(1)).RequireValue();
        Assert.True((await store.UpdateAsync(started, original.Version, TestContext.Current.CancellationToken)).IsSuccess);
        var paused = started.Pause(_fixture.Clock.UtcNow.AddSeconds(2)).RequireValue();

        var stale = await store.UpdateAsync(paused, original.Version, TestContext.Current.CancellationToken);

        Assert.False(stale.IsSuccess);
        Assert.Equal("download.store.conflict", stale.Error?.Code);
    }

    [Fact]
    public async Task PhaseChangesPreserveResumePayloadWithoutRewritingIt()
    {
        var token = TestContext.Current.CancellationToken;
        var paused = _fixture.CreatePausedTask("phase-only", nfoRequest: SqliteDownloadStoreFixture.CreateNfoRequest())
            .UpdateTransferState(new DownloadTransferState(null, ["cover"], "video", "Paused", 4_000_000),
                _fixture.Clock.UtcNow.AddSeconds(6)).RequireValue();
        var clock = new SqliteDownloadStoreFixture.TestClock(paused.UpdatedAtUtc.AddSeconds(1));
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(paused, token)).IsSuccess);
            using var connection = await _fixture.OpenConnectionAsync(readOnly: false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_base_rewrite BEFORE UPDATE OF nfo_request, file_path ON download_base
                BEGIN SELECT RAISE(ABORT, 'Unexpected metadata rewrite'); END;
                CREATE TRIGGER reject_transfer_rewrite BEFORE UPDATE OF download_files, progress ON downloading
                BEGIN SELECT RAISE(ABORT, 'Unexpected transfer rewrite'); END;
                """;
            await command.ExecuteNonQueryAsync(token);
            using var tasks = new DownloadTaskApplicationService(
                store, DownloadHistoryService.CreateForSharedStore(store), clock);
            command.CommandText = "SELECT download_status FROM downloading";

            Assert.True((await tasks.ResumeAsync(paused.Id, token)).IsSuccess);
            Assert.Equal(1L, await command.ExecuteScalarAsync(token));
            Assert.True((await tasks.StartAsync(paused.Id, token)).IsSuccess);
            Assert.Equal(4L, await command.ExecuteScalarAsync(token));
            Assert.True((await tasks.PauseAsync(paused.Id, token)).IsSuccess);
            Assert.Equal(2L, await command.ExecuteScalarAsync(token));
            Assert.True((await tasks.ConfirmPausedAsync(paused.Id, token)).IsSuccess);
            Assert.Equal(3L, await command.ExecuteScalarAsync(token));
        }

        using var reopened = _fixture.CreateStore();
        var saved = Assert.IsType<DownloadTask>(await reopened.FindAsync(paused.Id, token));
        Assert.Equal(DownloadPhase.Paused, saved.Phase);
        Assert.Equal(paused.Version + 4, saved.Version);
        Assert.Equal(clock.UtcNow, saved.UpdatedAtUtc);
        Assert.Equal(paused.CreatedAtUtc, saved.CreatedAtUtc);
        Assert.Equal(paused.Output.StagingToken, saved.Output.StagingToken);
        Assert.Equal(paused.Plan.TransferFiles, saved.Plan.TransferFiles);
        Assert.Equal(paused.Plan.NfoRequest?.Title, saved.Plan.NfoRequest?.Title);
        Assert.Equal(paused.Transfer.CompletedFileKeys, saved.Transfer.CompletedFileKeys);
        Assert.Equal(paused.Progress, saved.Progress);
        Assert.Empty(await reopened.GetPendingStagingCleanupAsync(token));
    }

    [Fact]
    public async Task PhaseUpdateRejectsAnUnrelatedTaskOrStaleVersion()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = _fixture.CreateStore();
        var queued = _fixture.CreateQueuedTask("version-guard", Path.Combine(_fixture.TempDirectory, "video"));
        var unrelated = _fixture.CreateQueuedTask("other", Path.Combine(_fixture.TempDirectory, "other"));
        Assert.True((await store.AddAsync(queued, token)).IsSuccess);
        var started = queued.Start(queued.UpdatedAtUtc.AddSeconds(1)).RequireValue();
        var paused = queued.Pause(queued.UpdatedAtUtc.AddSeconds(2)).RequireValue();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.UpdateFromAsync(unrelated, started, token));
        Assert.True((await store.UpdateFromAsync(queued, started, token)).IsSuccess);
        var stale = await store.UpdateFromAsync(queued, paused, token);

        Assert.Equal("download.store.conflict", stale.Error?.Code);
        var saved = Assert.IsType<DownloadTask>(await store.FindAsync(queued.Id, token));
        Assert.Equal(started.Version, saved.Version);
        Assert.Equal(started.Phase, saved.Phase);
        Assert.Equal(started.UpdatedAtUtc, saved.UpdatedAtUtc);
    }

    [Fact]
    public async Task RepeatedCommitsWithAnOpenReaderPreserveTheLatestVersionAfterReopen()
    {
        var token = TestContext.Current.CancellationToken;
        var first = _fixture.CreateQueuedTask("long-reader", Path.Combine(_fixture.TempDirectory, "long-reader"));
        var task = first;
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(first, token)).IsSuccess);
            using var reader = await _fixture.OpenConnectionAsync(readOnly: true);
            using var query = reader.CreateCommand();
            query.CommandText = "SELECT version FROM download_base";
            using var snapshot = await query.ExecuteReaderAsync(token);
            Assert.True(await snapshot.ReadAsync(token));
            for (var index = 0; index < 260; index++)
            {
                var now = task.UpdatedAtUtc.AddSeconds(1);
                var next = (task.Phase == DownloadPhase.Queued ? task.Pause(now) : task.Resume(now)).RequireValue();
                Assert.True((await store.UpdateFromAsync(task, next, token)).IsSuccess);
                task = next;
            }

            Assert.Equal(first.Version, snapshot.GetInt64(0));
            var stale = await store.UpdateFromAsync(first, first.Pause(task.UpdatedAtUtc).RequireValue(), token);
            Assert.Equal("download.store.conflict", stale.Error?.Code);
        }

        using var reopened = _fixture.CreateStore();
        var latest = Assert.IsType<DownloadTask>(await reopened.FindAsync(first.Id, token));
        Assert.Equal(first.Version + 260, latest.Version);
        Assert.Equal(first.Output.StagingToken, latest.Output.StagingToken);
        Assert.Equal(DownloadPhase.Queued, latest.Phase);
    }

    [Fact]
    public async Task CheckpointBeforeResumePreservesProgressWithoutUpdatingMediaOrPathIndexes()
    {
        var token = TestContext.Current.CancellationToken;
        var progress = new DownloadProgress(40, 40, 100, 17, "40 B", "17 B/s");
        var task = _fixture.CreateQueuedTask("checkpoint", Path.Combine(_fixture.TempDirectory, "clip"))
            .Start(_fixture.Clock.UtcNow).RequireValue();
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(task, token)).IsSuccess);
            using var connection = await _fixture.OpenConnectionAsync(readOnly: false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_base_rewrite BEFORE UPDATE OF nfo_request, file_path, cid ON download_base
                BEGIN SELECT RAISE(ABORT, 'Unexpected metadata rewrite at checkpoint'); END;
                CREATE TRIGGER reject_status_rewrite BEFORE UPDATE OF phase, download_status, download_files ON downloading
                WHEN NEW.progress <> OLD.progress
                BEGIN SELECT RAISE(ABORT, 'Unexpected status rewrite at checkpoint'); END;
                """;
            await command.ExecuteNonQueryAsync(token);
            using var tasks = new DownloadTaskApplicationService(
                store, DownloadHistoryService.CreateForSharedStore(store), _fixture.Clock);
            Assert.True((await tasks.PauseAsync(task.Id, token)).IsSuccess);
            Assert.True((await tasks.UpdateProgressAsync(task.Id, progress, token)).IsSuccess);
            Assert.True((await tasks.ConfirmPausedAsync(task.Id, token)).IsSuccess);
            Assert.True((await tasks.ResumeAsync(task.Id, token)).IsSuccess);
            Assert.True((await tasks.StartAsync(task.Id, token)).IsSuccess);
        }

        using var reopened = _fixture.CreateStore();
        var saved = Assert.IsType<DownloadTask>(await reopened.FindAsync(task.Id, token));
        Assert.Equal(DownloadPhase.Downloading, saved.Phase);
        Assert.Equal(task.Version + 5, saved.Version);
        Assert.Equal(progress, saved.Progress);
        Assert.Equal(17L, saved.Transfer.MaximumBytesPerSecond);
        Assert.Equal(task.Output.StagingToken, saved.Output.StagingToken);
    }

    [Fact]
    public async Task ResumeAndStartCommitsOnceAndRecoversAfterReopen()
    {
        var token = TestContext.Current.CancellationToken;
        var paused = _fixture.CreatePausedTask("direct-resume")
            .UpdateTransferState(new DownloadTransferState(null, ["cover"]),
                _fixture.Clock.UtcNow.AddSeconds(6)).RequireValue();
        var clock = new SqliteDownloadStoreFixture.TestClock(paused.UpdatedAtUtc.AddSeconds(1));
        using (var store = _fixture.CreateStore())
        {
            Assert.True((await store.AddAsync(paused, token)).IsSuccess);
            using var tasks = new DownloadTaskApplicationService(
                store, DownloadHistoryService.CreateForSharedStore(store), clock);
            var changes = new List<DownloadTaskChangedEventArgs>();
            tasks.TaskChanged += (_, args) => changes.Add(args);

            var results = await Task.WhenAll(
                tasks.ResumeAndStartAsync(paused.Id, token),
                tasks.ResumeAndStartAsync(paused.Id, token));

            var running = Assert.Single(results, result => result.IsSuccess).RequireValue();
            Assert.Equal(DownloadPhase.Downloading, running.Phase);
            Assert.Equal(paused.Version + 1, running.Version);
            Assert.Same(running, Assert.Single(changes).Snapshot);
            Assert.Equal("download.transition.invalid", Assert.Single(results, result => !result.IsSuccess).Error?.Code);
        }

        using var reopened = _fixture.CreateStore();
        var saved = Assert.Single(await reopened.GetUnfinishedAsync(token));
        Assert.Equal(DownloadPhase.Downloading, saved.Phase);
        Assert.Equal(paused.Version + 1, saved.Version);
        Assert.Equal(clock.UtcNow, saved.UpdatedAtUtc);
        using var recovery = new DownloadTaskApplicationService(
            reopened, DownloadHistoryService.CreateForSharedStore(reopened), clock);
        var queued = (await recovery.ReconcileInterruptedAsync(saved.Id, saved.Version, token)).RequireValue();
        Assert.Equal(DownloadPhase.Queued, queued.Phase);
        Assert.Equal(paused.Output.StagingToken, queued.Output.StagingToken);
        Assert.Equal(paused.Plan.TransferFiles, queued.Plan.TransferFiles);
        Assert.Equal(paused.Transfer.CompletedFileKeys, queued.Transfer.CompletedFileKeys);
        Assert.Equal(paused.Progress, queued.Progress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkippedPhaseWriteRollsBackVersionWithoutPublishing(bool resume)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = _fixture.CreateStore();
        var queued = _fixture.CreateQueuedTask("phase-rollback", Path.Combine(_fixture.TempDirectory, "video"));
        var original = resume ? queued.Pause(_fixture.Clock.UtcNow).RequireValue() : queued;
        Assert.True((await store.AddAsync(original, token)).IsSuccess);
        using var connection = await _fixture.OpenConnectionAsync(readOnly: false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER skip_phase BEFORE UPDATE OF phase ON downloading
            BEGIN SELECT RAISE(IGNORE); END;
            """;
        await command.ExecuteNonQueryAsync(token);
        var clock = new SqliteDownloadStoreFixture.TestClock(original.UpdatedAtUtc.AddSeconds(1));
        using var tasks = new DownloadTaskApplicationService(
            store, DownloadHistoryService.CreateForSharedStore(store), clock);
        var changes = 0;
        tasks.TaskChanged += (_, _) => changes++;

        var result = resume
            ? await tasks.ResumeAndStartAsync(original.Id, token)
            : await tasks.StartAsync(original.Id, token);

        Assert.Equal("download.store.conflict", result.Error?.Code);
        Assert.Equal(0, changes);
        var saved = Assert.IsType<DownloadTask>(await store.FindAsync(original.Id, token));
        Assert.Equal(original.Version, saved.Version);
        Assert.Equal(original.UpdatedAtUtc, saved.UpdatedAtUtc);
        Assert.Equal(original.Phase, saved.Phase);
    }

    [Fact]
    public async Task ResumingFailureStillReplacesStagingAndClearsTransferData()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = _fixture.CreateStore();
        using var tasks = new DownloadTaskApplicationService(
            store, DownloadHistoryService.CreateForSharedStore(store), _fixture.Clock);
        var running = _fixture.CreateQueuedTask("retry", Path.Combine(_fixture.TempDirectory, "video"))
            .Start(_fixture.Clock.UtcNow).RequireValue()
            .UpdateProgressAndTransfer(new DownloadProgress(40, 40, 100),
                new DownloadTransferState(null, ["cover"]), _fixture.Clock.UtcNow).RequireValue();
        Assert.True((await store.AddAsync(running, token)).IsSuccess);
        var failure = new DownloadFailure("network.timeout", "Timed out", true);
        Assert.True((await tasks.FailAsync(running.Id, failure, token)).IsSuccess);

        var resumed = (await tasks.ResumeAsync(running.Id, token)).RequireValue();

        var saved = Assert.IsType<DownloadTask>(await store.FindAsync(running.Id, token));
        Assert.Equal(DownloadPhase.Queued, saved.Phase);
        Assert.Equal(running.Version + 2, saved.Version);
        Assert.Null(saved.Failure);
        Assert.Empty(saved.Plan.TransferFiles);
        Assert.Empty(saved.Transfer.CompletedFileKeys);
        Assert.Equal(DownloadProgress.None, saved.Progress);
        Assert.NotEqual(running.Output.StagingToken, saved.Output.StagingToken);
        Assert.Equal(resumed.Output.StagingToken, saved.Output.StagingToken);
        Assert.Equal(new DownloadStagingCleanup(running.Id, running.Output.BasePath, running.Output.StagingToken),
            Assert.Single(await store.GetPendingStagingCleanupAsync(token)));
    }

    [Fact]
    public async Task DeletionChecksTheVersionWithoutRewritingTheRow()
    {
        var token = TestContext.Current.CancellationToken;
        var task = _fixture.CreatePausedTask("delete-version");
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(task, token)).IsSuccess);
        using var connection = await _fixture.OpenConnectionAsync(readOnly: false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_rewrite BEFORE UPDATE ON download_base
            BEGIN SELECT RAISE(ABORT, 'Unexpected update before deletion'); END;
            """;
        await command.ExecuteNonQueryAsync(token);
        var deleted = task.Delete(task.UpdatedAtUtc.AddSeconds(1)).RequireValue();

        var stale = await store.UpdateAsync(deleted, task.Version - 1, token);
        Assert.Equal("download.store.conflict", stale.Error?.Code);
        Assert.Equal(task.Version, (await store.FindAsync(task.Id, token))?.Version);

        Assert.True((await store.UpdateAsync(deleted, task.Version, token)).IsSuccess);
        Assert.Null(await store.FindAsync(task.Id, token));
        command.CommandText = "SELECT COUNT(*) FROM downloading";
        Assert.Equal(0L, await command.ExecuteScalarAsync(token));
    }

    [Fact]
    public async Task ContendedForegroundWriteReturnsAnIncompleteTaskBeforeTheWriterIsReleased()
    {
        var original = DownloadTask.Create(new DownloadTaskId("background-write"),
            SqliteDownloadStoreFixture.CreateMetadata("Background"), SqliteDownloadStoreFixture.CreatePlan(),
            new DownloadOutput("output", null), _fixture.Clock.UtcNow);
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(original, TestContext.Current.CancellationToken)).IsSuccess);
        var started = original.Start(_fixture.Clock.UtcNow.AddSeconds(1)).RequireValue();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_fixture.TempDirectory, "download.db"),
            Pooling = false
        }.ToString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        var returned = new TaskCompletionSource<Task<DownKyi.Domain.Results.OperationResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var invocation = Task.Factory.StartNew(() => returned.SetResult(
            store.UpdateAsync(started, original.Version, TestContext.Current.CancellationToken)),
            TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<DownKyi.Domain.Results.OperationResult>? update = null;
        try
        {
            update = await returned.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(update.IsCompleted);
        }
        finally
        {
            await transaction.RollbackAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            await invocation.ConfigureAwait(true);
            if (update != null)
            {
                Assert.True((await update.ConfigureAwait(true)).IsSuccess);
            }
        }

        Assert.Equal(DownloadPhase.Downloading,
            (await store.FindAsync(original.Id, TestContext.Current.CancellationToken))?.Phase);
    }

    [Fact]
    public async Task ProgressTransitionPersistsVersionAndPayloadAtomically()
    {
        var original = DownloadTask.Create(
            new DownloadTaskId("progress"),
            SqliteDownloadStoreFixture.CreateMetadata("Progress"),
            SqliteDownloadStoreFixture.CreatePlan(),
            new DownloadOutput("output", null),
            _fixture.Clock.UtcNow).Start(_fixture.Clock.UtcNow.AddSeconds(1)).RequireValue();
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(original, TestContext.Current.CancellationToken)).IsSuccess);
        var progress = new DownloadProgress(75, 750, 1000, 5_000_000, "750 B", "40 Mbps");

        using var tasks = new DownKyi.Application.Downloads.DownloadTaskApplicationService(
            store,
            DownKyi.Application.Downloads.DownloadHistoryService.CreateForSharedStore(store),
            _fixture.Clock);
        var result = await tasks.UpdateProgressAsync(
            original.Id,
            progress,
            TestContext.Current.CancellationToken);
        var restored = await store.FindAsync(original.Id, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.NotNull(restored);
        Assert.Equal(original.Version + 1, restored.Version);
        Assert.Equal(progress, restored.Progress);
    }
}
