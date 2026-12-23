using DownKyi.Application.Downloads;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.Utils;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Infrastructure.Time;
using DownKyi.Models;
using DownKyi.Services.Download;
using DownKyi.ViewModels.DownloadManager;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class DownloadTaskFileServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "downkyi-file-lifecycle-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InteractivePackagePublicationRecoversOnlyUnchangedDirectory(bool changePublishedFile)
    {
        Directory.CreateDirectory(_directory);
        var token = TestContext.Current.CancellationToken;
        var databasePath = Path.Combine(_directory, "download.db");
        var outputBase = Path.Combine(_directory, "output");
        var taskId = new DownloadTaskId("interactive-package-publication");
        var downloadBase = new DownloadBase { Id = taskId.Value, FilePath = outputBase };
        var item = new DownloadingItem
        {
            DownloadBase = downloadBase,
            Downloading = new Downloading
            {
                Id = taskId.Value,
                DownloadBase = downloadBase,
                DownloadStatus = DownloadStatus.WaitForDownload
            }
        };
        using var store = CreateStore(databasePath);
        await store.InitializeAsync(token);
        var history = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, history, new SystemClock());
        using var projections = new DownloadTaskProjectionStore(tasks, history, new SystemClock());
        using var settings = new DownKyi.Infrastructure.Settings.SettingsStore(Path.Combine(_directory, "settings.json"));
        var writer = new DownloadTaskStateWriter(tasks);
        var staging = new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance);
        try
        {
            await projections.AddDownloadingAsync(item, token);
            await writer.StartAsync(taskId, token);
            var context = new DownloadExecutionContextFactory(projections, settings, staging).Create(taskId);
            var package = Path.Combine(context.StagingDirectory!, "story");
            Directory.CreateDirectory(Path.Combine(package, "videos"));
            await File.WriteAllTextAsync(Path.Combine(package, "index.html"), "player", token);
            await File.WriteAllBytesAsync(Path.Combine(package, "videos", "10.mp4"), [1, 2, 3], token);
            context.ValidatedOutput = DownloadActionExecutionSummary.InteractivePackage(package, alreadyPublished: false);
            var service = new DownloadTaskFileService(NullLogger<DownloadTaskFileService>.Instance, staging, writer, history);
            using (var connection = CreateConnection(databasePath))
            {
                await connection.OpenAsync(token);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER fail_package_ack BEFORE UPDATE OF publishing_key ON download_base
                    WHEN OLD.publishing_key IS NOT NULL AND NEW.publishing_key IS NULL
                    BEGIN SELECT RAISE(ABORT, 'injected acknowledgement failure'); END;
                    """;
                await command.ExecuteNonQueryAsync(token);
            }

            await Assert.ThrowsAnyAsync<Exception>(() => service.PublishAsync(context, token));
            var destination = Path.Combine(_directory, "story");
            Assert.False(Directory.Exists(package));
            Assert.True(File.Exists(Path.Combine(destination, "index.html")));
            Assert.True(File.Exists(Path.Combine(destination, "videos", "10.mp4")));
            var pending = projections.GetRequiredSnapshot(taskId);
            Assert.NotNull(pending.Output.PublishingArtifact);

            using (var connection = CreateConnection(databasePath))
            {
                await connection.OpenAsync(token);
                using var command = connection.CreateCommand();
                command.CommandText = "DROP TRIGGER fail_package_ack;";
                await command.ExecuteNonQueryAsync(token);
            }
            if (changePublishedFile)
            {
                await File.WriteAllBytesAsync(Path.Combine(destination, "videos", "10.mp4"), [9, 9, 9], token);
            }
            var (reconciled, canRun) = await service.ReconcilePublishingAsync(pending, token);
            Assert.Equal(!changePublishedFile, canRun);
            if (changePublishedFile)
            {
                Assert.NotNull(reconciled.Output.PublishingArtifact);
                Assert.Empty(reconciled.Output.PublishedArtifacts);
            }
            else
            {
                Assert.Null(reconciled.Output.PublishingArtifact);
                Assert.Equal(destination, reconciled.Output.PublishedArtifacts[DownloadArtifactIdentity.InteractivePackageKey]);
            }
        }
        finally
        {
            staging.CleanupCurrentSession();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingPublishReopensAndReconcilesOnlyMatchingDestination(
        bool replaceDestination)
    {
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, "download.db");
        var outputBase = Path.Combine(_directory, "output");
        var destination = outputBase + ".mp4";
        var taskId = new DownloadTaskId("failed-publish-commit");
        var downloadBase = new DownloadBase
        {
            Id = taskId.Value,
            FilePath = outputBase,
            NeedDownloadContent = DownloadContentSelection.None with { Video = true }
        };
        var item = new DownloadingItem
        {
            DownloadBase = downloadBase,
            Downloading = new Downloading
            {
                Id = taskId.Value,
                DownloadBase = downloadBase,
                DownloadStatus = DownloadStatus.WaitForDownload
            }
        };
        var originalBytes = new byte[] { 7, 8, 9 };
        string stagedFile;
        using (var store = CreateStore(databasePath))
        {
            await store.InitializeAsync(TestContext.Current.CancellationToken);
            var historyService = DownloadHistoryService.CreateForSharedStore(store);
            using var tasks = new DownloadTaskApplicationService(store, historyService, new SystemClock());
            using var projections = new DownloadTaskProjectionStore(
                tasks,
                historyService,
                new SystemClock());
            await projections.AddDownloadingAsync(item, TestContext.Current.CancellationToken);
            var writer = new DownloadTaskStateWriter(tasks);
            await writer.StartAsync(taskId, TestContext.Current.CancellationToken);
            var staging = new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance);
            using var settings = new DownKyi.Infrastructure.Settings.SettingsStore(
                Path.Combine(_directory, "settings.json"));
            var context = DownloadExecutionContextTestFactory.Create(item, settings.Current);
            context.StagingDirectory = staging.GetDirectory(taskId, outputBase,
                projections.GetRequiredSnapshot(taskId).Output.StagingToken);
            stagedFile = context.WorkingBasePath + ".mp4";
            await File.WriteAllBytesAsync(stagedFile, originalBytes,
                TestContext.Current.CancellationToken);
            context.OutputMedia = stagedFile;
            var validation = await new ValidateStage().ExecuteAsync(context, TestContext.Current.CancellationToken);
            Assert.True(validation.IsSuccess, validation.Error?.Message);
            using (var connection = CreateConnection(databasePath))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER fail_publication_commit
                    BEFORE UPDATE OF publishing_key ON download_base
                    WHEN OLD.publishing_key IS NOT NULL AND NEW.publishing_key IS NULL
                    BEGIN SELECT RAISE(ABORT, 'injected final publication failure'); END;
                    """;
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var service = new DownloadTaskFileService(
                NullLogger<DownloadTaskFileService>.Instance, staging, writer);

            var error = await Assert.ThrowsAsync<SqliteException>(() => service.PublishAsync(
                context, TestContext.Current.CancellationToken));
            Assert.Contains("injected final publication failure", error.Message, StringComparison.Ordinal);
            await writer.FailAsync(taskId, new DownloadFailure(
                    "download.publish.failed", "Synthetic worker failure.", true),
                TestContext.Current.CancellationToken);
            Assert.False(File.Exists(stagedFile));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(destination,
                TestContext.Current.CancellationToken));
            var pending = await tasks.FindAsync(taskId, TestContext.Current.CancellationToken);
            Assert.NotNull(pending?.Output.PublishingArtifact);
            Assert.Equal(DownloadPhase.Failed, pending.Phase);
            Assert.Empty(pending.Output.PublishedArtifacts);
            staging.CleanupCurrentSession();
        }

        using (var connection = CreateConnection(databasePath))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER fail_publication_commit;";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var foreignBytes = new byte[] { 91, 0, 255, 17 };
        if (replaceDestination)
        {
            File.Delete(destination);
            await File.WriteAllBytesAsync(destination, foreignBytes,
                TestContext.Current.CancellationToken);
        }

        using var reopenedStore = CreateStore(databasePath);
        await reopenedStore.InitializeAsync(TestContext.Current.CancellationToken);
        using var reopenedTasks = new DownloadTaskApplicationService(reopenedStore, DownloadHistoryService.CreateForSharedStore(reopenedStore), new SystemClock());
        var reopenedWriter = new DownloadTaskStateWriter(reopenedTasks);
        var reopenedStaging = new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance);
        var reopenedService = new DownloadTaskFileService(
            NullLogger<DownloadTaskFileService>.Instance, reopenedStaging, reopenedWriter);
        var restored = Assert.IsType<DownloadTask>(
            await reopenedTasks.FindAsync(taskId, TestContext.Current.CancellationToken));
        Assert.NotNull(restored.Output.PublishingArtifact);

        var (reconciled, canRun) = await reopenedService.ReconcilePublishingAsync(
            restored, TestContext.Current.CancellationToken);

        Assert.Equal(!replaceDestination, canRun);
        Assert.Equal(DownloadPhase.Failed, reconciled.Phase);
        Assert.Equal(replaceDestination ? foreignBytes : originalBytes,
            await File.ReadAllBytesAsync(destination, TestContext.Current.CancellationToken));
        if (replaceDestination)
        {
            Assert.NotNull(reconciled.Output.PublishingArtifact);
            Assert.Empty(reconciled.Output.PublishedArtifacts);
        }
        else
        {
            Assert.Null(reconciled.Output.PublishingArtifact);
            Assert.Equal(destination, reconciled.Output.PublishedArtifacts["media"]);
        }

        reopenedStaging.CleanupCurrentSession();
    }

    [Theory]
    [InlineData(DownloadMediaKind.Dash, false, false, false)]
    [InlineData(DownloadMediaKind.Dash, true, false, false)]
    [InlineData(DownloadMediaKind.Dash, false, true, false)]
    [InlineData(DownloadMediaKind.Dash, false, false, true)]
    [InlineData(DownloadMediaKind.Dash, false, true, true)]
    [InlineData(DownloadMediaKind.Durl, false, false, false)]
    [InlineData(DownloadMediaKind.Durl, false, true, false)]
    public async Task SameSessionRetryRecognizesMovedPublication(
        DownloadMediaKind mediaKind, bool reconcileFirst, bool replaceDestination, bool regeneratedStaging)
    {
        Directory.CreateDirectory(_directory);
        var token = TestContext.Current.CancellationToken;
        var databasePath = Path.Combine(_directory, "download.db");
        var outputBase = Path.Combine(_directory, "output");
        var taskId = new DownloadTaskId("same-session-publish-retry");
        var downloadBase = new DownloadBase
        {
            Id = taskId.Value,
            Avid = 1,
            Bvid = "BV1fixture",
            Cid = 2,
            VideoCodecName = "H.264/AVC",
            FilePath = outputBase,
            NeedDownloadContent = DownloadContentSelection.None with
            {
                Audio = true,
                Video = true,
                MediaKind = mediaKind
            }
        };
        downloadBase.Resolution.Id = 80;
        downloadBase.AudioCodec.Id = 30280;
        var item = new DownloadingItem
        {
            DownloadBase = downloadBase,
            Downloading = new Downloading
            {
                Id = taskId.Value,
                DownloadBase = downloadBase,
                PlayStreamType = PlayStreamType.Video,
                DownloadStatus = DownloadStatus.WaitForDownload
            }
        };
        using var store = CreateStore(databasePath);
        await store.InitializeAsync(token);
        var history = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, history, new SystemClock());
        using var projections = new DownloadTaskProjectionStore(tasks, history, new SystemClock());
        using var settings = new DownKyi.Infrastructure.Settings.SettingsStore(
            Path.Combine(_directory, "settings.json"));
        var writer = new DownloadTaskStateWriter(tasks);
        var staging = new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance);
        try
        {
            await projections.AddDownloadingAsync(item, token);
            await writer.StartAsync(taskId, token);
            var factory = new DownloadExecutionContextFactory(projections, settings, staging);
            var context = factory.Create(taskId);
            var stagedFile = context.WorkingBasePath + ".mp4";
            var bytes = new byte[] { 7, 8, 9 };
            await File.WriteAllBytesAsync(stagedFile, bytes, token);
            context.OutputMedia = stagedFile;
            var validation = await new ValidateStage().ExecuteAsync(context, token);
            Assert.True(validation.IsSuccess, validation.Error?.Message);
            var service = new DownloadTaskFileService(
                NullLogger<DownloadTaskFileService>.Instance, staging, writer, history);
            using (var connection = CreateConnection(databasePath))
            {
                await connection.OpenAsync(token);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER fail_retry_publication_commit
                    BEFORE UPDATE OF publishing_key ON download_base
                    WHEN OLD.publishing_key IS NOT NULL AND NEW.publishing_key IS NULL
                    BEGIN SELECT RAISE(ABORT, 'injected publication acknowledgement failure'); END;
                    """;
                await command.ExecuteNonQueryAsync(token);
            }

            var error = await Assert.ThrowsAsync<SqliteException>(() =>
                service.PublishAsync(context, token));
            Assert.Contains("injected publication acknowledgement failure", error.Message, StringComparison.Ordinal);
            await writer.FailIfRunnableAsync(taskId,
                new DownloadFailure("download.publish.failed", "Injected database failure.", true), token);
            Assert.False(File.Exists(stagedFile));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(outputBase + ".mp4", token));
            var pending = projections.GetRequiredSnapshot(taskId);
            Assert.NotNull(pending.Output.PublishingArtifact);
            Assert.Empty(pending.Output.PublishedArtifacts);

            using (var connection = CreateConnection(databasePath))
            {
                await connection.OpenAsync(token);
                using var command = connection.CreateCommand();
                command.CommandText = "DROP TRIGGER fail_retry_publication_commit;";
                await command.ExecuteNonQueryAsync(token);
            }

            var expectedBytes = bytes;
            if (replaceDestination)
            {
                var stamp = File.GetLastWriteTimeUtc(outputBase + ".mp4");
                expectedBytes = [91, 0, 255];
                await File.WriteAllBytesAsync(outputBase + ".mp4", expectedBytes, token);
                File.SetLastWriteTimeUtc(outputBase + ".mp4", stamp);
            }

            // Compare explicit recovery with the production pipeline's initialization.
            if (reconcileFirst)
            {
                var (_, canRun) = await service.ReconcilePublishingAsync(pending, token);
                Assert.True(canRun);
            }
            await service.RestartFailedAsync(pending, token);
            Assert.False(Directory.Exists(context.StagingDirectory));
            await writer.StartAsync(taskId, token);
            stagedFile = factory.Create(taskId).WorkingBasePath + ".mp4";
            if (regeneratedStaging)
            {
                await File.WriteAllBytesAsync(stagedFile, [8, 9, 10], token);
            }
            var lists = new DownloadListState();
            lists.AddDownloading(item);

            await DownloadPipelineTestSupport.RunRecoveryWithoutMediaSourceAsync(
                taskId, tasks, lists, projections, writer, settings, staging, service);

            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(outputBase + ".mp4", token));
            if (replaceDestination)
            {
                var failed = projections.GetRequiredSnapshot(taskId);
                Assert.Equal(DownloadPhase.Failed, failed.Phase);
                Assert.Equal("download.publish.reconcile", failed.Failure?.Code);
                Assert.False(failed.Failure?.IsTransient);
                Assert.Equal(pending.Output.PublishingArtifact, failed.Output.PublishingArtifact);
                Assert.Empty(failed.Output.PublishedArtifacts);
                Assert.Empty(lists.Downloaded);
                Assert.Empty(await history.GetByCidAsync(2, token));
                Assert.Equal(regeneratedStaging, File.Exists(stagedFile));
            }
            else
            {
                Assert.Single(lists.Downloaded);
                Assert.Null(await tasks.FindAsync(taskId, token));
                var completed = Assert.Single(await history.GetByCidAsync(2, token));
                Assert.Equal(taskId, completed.Id);
                Assert.Equal(outputBase + ".mp4", completed.PublishedArtifacts["media"]);
                Assert.Equal(Format.FormatFileSize(bytes.Length), completed.FileSizeText);
                Assert.Empty(await history.GetPendingStagingCleanupAsync(token));
            }
        }
        finally
        {
            staging.CleanupCurrentSession();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedCleanupFailureKeepsOwnershipUntilSuccessfulRetry(bool failAcknowledgement)
    {
        Directory.CreateDirectory(_directory);
        var token = TestContext.Current.CancellationToken;
        var databasePath = Path.Combine(_directory, "download.db");
        var outputBase = Path.Combine(_directory, "output");
        var taskId = new DownloadTaskId("retry-completed-cleanup");
        using var store = CreateStore(databasePath);
        await store.InitializeAsync(token);
        var history = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, history, new SystemClock());
        var writer = new DownloadTaskStateWriter(tasks);
        var staging = new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance);
        try
        {
            var task = CreateTask(taskId, outputBase, Guid.NewGuid().ToString("N"));
            Assert.True((await tasks.AddAsync(task, token)).IsSuccess);
            await writer.StartAsync(taskId, token);
            var dataDirectory = staging.GetDirectory(taskId, outputBase, task.Output.StagingToken);
            var source = Path.Combine(dataDirectory, "source.m4s");
            await writer.ClaimTransferFileAsync(taskId, "source", "source.m4s", token);
            await File.WriteAllBytesAsync(source, [1, 2, 3], token);
            var sentinel = outputBase + ".mp4";
            var sentinelBytes = new byte[] { 91, 0, 255, 17 };
            await File.WriteAllBytesAsync(sentinel, sentinelBytes, token);
            var completed = await writer.CompleteAsync(taskId,
                new DownloadCompletion(1, "finished", "0 B/s"), token);
            Assert.Single(await history.GetPendingStagingCleanupAsync(token));
            var marker = Path.Combine(Path.GetDirectoryName(dataDirectory)!, ".session-lock");
            if (failAcknowledgement)
            {
                using var connection = CreateConnection(databasePath);
                await connection.OpenAsync(token);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER fail_cleanup_ack BEFORE DELETE ON download_staging_cleanup
                    BEGIN SELECT RAISE(ABORT, 'injected cleanup acknowledgement failure'); END;
                    """;
                await command.ExecuteNonQueryAsync(token);
            }
            else
            {
                staging.CleanupCurrentSession();
                File.Delete(marker);
            }
            var service = new DownloadTaskFileService(
                NullLogger<DownloadTaskFileService>.Instance, staging, writer, history);

            await service.CleanupStagingAsync(completed);

            Assert.Single(await history.GetPendingStagingCleanupAsync(token));
            Assert.Equal(!failAcknowledgement, File.Exists(source));
            Assert.Single(await history.GetByCidAsync(2, token));
            if (failAcknowledgement)
            {
                using var connection = CreateConnection(databasePath);
                await connection.OpenAsync(token);
                using var command = connection.CreateCommand();
                command.CommandText = "DROP TRIGGER fail_cleanup_ack;";
                await command.ExecuteNonQueryAsync(token);
            }
            else
            {
                await File.WriteAllBytesAsync(marker, [], token);
            }

            await service.RecoverStagingCleanupAsync(token);
            await service.RecoverStagingCleanupAsync(token);

            Assert.Empty(await history.GetPendingStagingCleanupAsync(token));
            Assert.False(File.Exists(source));
            Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(sentinel, token));
        }
        finally
        {
            staging.CleanupCurrentSession();
        }
    }

    private static SqliteDownloadTaskStore CreateStore(string databasePath) =>
        new(new SqliteDownloadTaskStoreOptions(databasePath), new SystemClock());

    private static SqliteConnection CreateConnection(string databasePath) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());

    [Fact]
    public async Task BackgroundDeletionUsesTaskStagingNotPersistedPublishedOrTransferPaths()
    {
        Directory.CreateDirectory(_directory);
        var taskId = new DownloadTaskId("delete-owned-staging");
        var stagingToken = Guid.NewGuid().ToString("N");
        var staging = new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance);
        var stagedDirectory = staging.GetDirectory(
            taskId, Path.Combine(_directory, "output"), stagingToken);
        Directory.CreateDirectory(stagedDirectory);
        var staged = Path.Combine(stagedDirectory, "partial.m4s");
        var published = Path.Combine(_directory, "output.mp4");
        var foreignSidecar = published + ".legacy-partial";
        await File.WriteAllBytesAsync(staged, [1], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(published, [91, 0, 255, 17], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(foreignSidecar, [4], TestContext.Current.CancellationToken);
        var downloadBase = new DownloadBase { Id = taskId.Value, FilePath = Path.Combine(_directory, "output") };
        var item = new DownloadingItem
        {
            DownloadBase = downloadBase,
            Downloading = new Downloading
            {
                Id = taskId.Value,
                DownloadBase = downloadBase,
                DownloadFiles = new Dictionary<string, string> { ["media"] = published }
            }
        };
        var service = new DownloadTaskFileService(
            NullLogger<DownloadTaskFileService>.Instance, staging);

        var task = CreateTask(taskId, downloadBase.FilePath, stagingToken);
        var result = await service.DeleteGeneratedFilesAsync(item, task,
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.False(Directory.Exists(stagedDirectory));
        Assert.Equal(new byte[] { 91, 0, 255, 17 },
            await File.ReadAllBytesAsync(published, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(foreignSidecar));
        staging.CleanupCurrentSession();
    }

    [Fact]
    public async Task FailedOwnedStagingCleanupDoesNotReportSuccessfulDeletion()
    {
        Directory.CreateDirectory(_directory);
        var taskId = new DownloadTaskId("cleanup-failure");
        var outputBase = Path.Combine(_directory, "output");
        var task = CreateTask(taskId, outputBase, Guid.NewGuid().ToString("N"));
        var stagingRoot = Path.Combine(_directory, ".downkyi", "staging");
        var outside = Path.Combine(_directory, "user-files");
        Directory.CreateDirectory(stagingRoot);
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "sentinel.mp4");
        await File.WriteAllBytesAsync(sentinel, [91, 0, 255, 17],
            TestContext.Current.CancellationToken);
        Directory.CreateSymbolicLink(Path.Combine(stagingRoot, task.Output.StagingToken), outside);
        var downloadBase = new DownloadBase { Id = taskId.Value, FilePath = outputBase };
        var item = new DownloadingItem
        {
            DownloadBase = downloadBase,
            Downloading = new Downloading { Id = taskId.Value, DownloadBase = downloadBase }
        };
        var service = new DownloadTaskFileService(
            NullLogger<DownloadTaskFileService>.Instance,
            new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance));

        var result = await service.DeleteGeneratedFilesAsync(item, task,
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(new byte[] { 91, 0, 255, 17 },
            await File.ReadAllBytesAsync(sentinel, TestContext.Current.CancellationToken));
    }

    private static DownloadTask CreateTask(
        DownloadTaskId taskId, string outputBase, string stagingToken) =>
        DownloadTask.Create(taskId,
            new DownloadTaskMetadata(
                new DownloadMediaIdentity("BV1TEST", 1, 2, 3, 1, 1),
                "Collection", "Task", "00:01", "avc1",
                new DownloadQuality(80, "1080P"),
                new DownloadQuality(30280, "AAC"),
                string.Empty, string.Empty, 0),
            new DownloadPlan(DownloadContentSelection.None, [], 0, nfoRequest: null),
            new DownloadOutput(outputBase, null, stagingToken: stagingToken),
            DateTimeOffset.UnixEpoch);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            using var pooled = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_directory, "download.db"),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                DefaultTimeout = 5
            }.ToString());
            SqliteConnection.ClearPool(pooled);
            Directory.Delete(_directory, recursive: true);
        }
    }
}
