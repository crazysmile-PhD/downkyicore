using DownKyi.Application.Downloads;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Infrastructure.Time;
using DownKyi.Models;
using DownKyi.Platform;
using DownKyi.Services.Download;
using DownKyi.ViewModels.DownloadManager;
using Microsoft.Data.Sqlite;

namespace DownKyi.Tests;

public sealed class DownloadTaskAdmissionServiceTests : IDisposable
{
    [Fact]
    public async Task CoverReservationLeavesRoomForTheEntireTemporaryFileName()
    {
        Directory.CreateDirectory(_directory);
        var token = TestContext.Current.CancellationToken;
        var basePath = Path.Combine(_directory, new string('c', 250));
        var resolved = await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            basePath,
            static (_, _) => Task.FromResult(false),
            static _ => Task.FromResult<IReadOnlyList<string>>([]),
            token,
            new DownloadActionClaims(DownloadActionClaim.Cover | DownloadActionClaim.Media));
        var destination = DownloadOutputLayout.GetMainCoverPath(resolved, "cover.webp");
        await File.WriteAllTextAsync(destination + ".download", "image", token);
        File.Move(destination + ".download", destination);
        Assert.Equal("image", await File.ReadAllTextAsync(destination, token));
    }

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "downkyi-admission-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task BackgroundAdmissionPublishesListChangesThroughUiDispatcher()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var history = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, history, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, history, clock);
        var state = new DownloadListState();
        var dispatcher = new TrackingDispatcher();
        var queued = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(state, tasks, store, projections, queued, dispatcher: dispatcher);
        var observedOnDispatcher = false;
        ((System.Collections.Specialized.INotifyCollectionChanged)state.Downloading).CollectionChanged += (_, _) =>
            observedOnDispatcher = dispatcher.InDispatch;

        var item = CreateItem("ui-dispatch", Path.Combine(_directory, "item"), 42);
        Assert.True(await Task.Run(() => admission.AdmitAsync(item, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken));
        Assert.True(observedOnDispatcher);
        Assert.Single(state.Downloading);
        Assert.Single(queued.Enqueued);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("completed")]
    [InlineData("deleted")]
    [InlineData("shutdown")]
    [InlineData("admission-disposed")]
    public async Task CommittedTaskCanRunBeforeListPresentationWithoutRevivingRemovedItems(string outcome)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        var clock = new SystemClock();
        var history = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, history, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, history, clock);
        var state = new DownloadListState();
        var queue = new SignalingQueue();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new TestDispatcher(async action =>
        {
            await release.Task.ConfigureAwait(false);
            action();
        });
        using var admission = CreateAdmission(state, tasks, store, projections, queue, dispatcher: dispatcher);
        var item = CreateItem("delayed", Path.Combine(_directory, "item"));
        var admitting = admission.AdmitAsync(item, token);
        try
        {
            var id = await queue.Enqueued.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(DownloadPhase.Queued, projections.GetRequiredSnapshot(id).Phase);
            Assert.Empty(state.Downloading);
            Assert.False(admitting.IsCompleted);

            var writer = new DownloadTaskStateWriter(tasks);
            switch (outcome)
            {
                case "completed":
                    await writer.StartAsync(id, token);
                    await writer.CompleteAsync(id, new DownloadCompletion(1, "completed", null), token);
                    break;
                case "deleted":
                    await writer.CancelAsync(id, token);
                    await writer.DeleteAsync(id, token);
                    break;
                case "shutdown":
                    await projections.DisposeAsync();
                    break;
                case "admission-disposed":
                    admission.Dispose();
                    break;
            }
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.True(await admitting.WaitAsync(TimeSpan.FromSeconds(5), token));
        if (outcome == "queued") Assert.Equal(item.DownloadBase.Id, Assert.Single(state.Downloading).DownloadBase.Id);
        else Assert.Empty(state.Downloading);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PresentationFailureStillAwaitsCommittedDispatch(bool throwWhilePosting)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = CreateStore();
        var clock = new SystemClock();
        var history = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, history, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, history, clock);
        var state = new DownloadListState();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new SignalingQueue { Response = release.Task };
        var failure = new InvalidOperationException("Presentation failed.");
        var dispatcher = new TestDispatcher(_ => throwWhilePosting ? throw failure : Task.FromException(failure));
        using var admission = CreateAdmission(state, tasks, store, projections, queue, dispatcher: dispatcher);
        var item = CreateItem("failed-ui", Path.Combine(_directory, "item"));
        var admitting = admission.AdmitAsync(item, token);
        try
        {
            var id = await queue.Enqueued.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(DownloadPhase.Queued, projections.GetRequiredSnapshot(id).Phase);
            Assert.False(admitting.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => admitting));
        Assert.Empty(state.Downloading);
    }

    [Fact]
    public async Task ConcurrentAdmissionsPersistDistinctOutputPathsBeforeQueueing()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var listState = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(listState, tasks, store, projections, queue);
        var basePath = Path.Combine(_directory, "same-output");
        var first = CreateItem("first", basePath, cid: 1001);
        var second = CreateItem("second", basePath, cid: 2002);

        await Task.WhenAll(
            admission.AdmitAsync(first, TestContext.Current.CancellationToken),
            admission.AdmitAsync(second, TestContext.Current.CancellationToken)).ConfigureAwait(true);

        var persisted = await tasks
            .GetUnfinishedAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        var persistedPaths = persisted.Select(task => task.Output.BasePath).ToArray();
        Assert.Equal(2, persistedPaths.Distinct(DownloadOutputPathResolver.PlatformComparer).Count());
        Assert.Contains(basePath, persistedPaths);
        Assert.Contains($"{basePath}(1)", persistedPaths);
        Assert.Equal(2, listState.Downloading.Count);
        Assert.Equal(2, queue.Enqueued.Count);
    }

    [Fact]
    public async Task ConcurrentAdmissionsForSameCidPersistOnlyOneTask()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var listState = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(listState, tasks, store, projections, queue);
        var first = CreateItem("first", Path.Combine(_directory, "first"), cid: 1001);
        var second = CreateItem("second", Path.Combine(_directory, "second"), cid: 1001);
        first.DownloadBase.Resolution = new DownKyi.Core.BiliApi.BiliUtils.Quality
        {
            Id = 80,
            Name = "1080P"
        };
        first.DownloadBase.VideoCodecName = "H.264/AVC";
        second.DownloadBase.Resolution = new DownKyi.Core.BiliApi.BiliUtils.Quality
        {
            Id = 64,
            Name = "720P"
        };
        second.DownloadBase.VideoCodecName = "AV1";

        var admitted = await Task.WhenAll(
            admission.AdmitAsync(first, TestContext.Current.CancellationToken),
            admission.AdmitAsync(second, TestContext.Current.CancellationToken)).ConfigureAwait(true);

        Assert.Single(admitted, result => result);
        Assert.Single(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Single(listState.Downloading);
        Assert.Single(queue.Enqueued);
    }

    [Fact]
    public async Task AdmissionUsesOnlyCidAndTopLevelContentForCompletedHistory()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var list = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(list, tasks, store, projections, queue);
        const long cid = 1001;
        var completed = CreateItem("completed", Path.Combine(_directory, "completed"), cid);
        completed.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Video = true,
            Audio = true,
            Subtitle = true,
            SelectedSubtitleTrackIds = [11]
        };
        completed.DownloadBase.Resolution = new DownKyi.Core.BiliApi.BiliUtils.Quality
        {
            Id = 80,
            Name = "1080P"
        };
        completed.DownloadBase.VideoCodecName = "H.264/AVC";
        await CompleteItemAsync(projections, tasks, completed);

        var sameIdentity = CreateItem("same", Path.Combine(_directory, "same"), cid);
        sameIdentity.DownloadBase.NeedDownloadContent = completed.DownloadBase.NeedDownloadContent with
        {
            SelectedSubtitleTrackIds = [22]
        };
        sameIdentity.DownloadBase.Resolution = new DownKyi.Core.BiliApi.BiliUtils.Quality
        {
            Id = 64,
            Name = "720P"
        };
        sameIdentity.DownloadBase.VideoCodecName = "AV1";
        Assert.False(await admission.AdmitAsync(
            sameIdentity,
            TestContext.Current.CancellationToken));

        var audioOnly = CreateItem("audio", Path.Combine(_directory, "audio"), cid);
        audioOnly.DownloadBase.NeedDownloadContent =
            DownloadContentSelection.None with { Audio = true };
        Assert.True(await admission.AdmitAsync(
            audioOnly,
            TestContext.Current.CancellationToken));

        var redownload = CreateItem("redownload", Path.Combine(_directory, "redownload"), cid);
        redownload.DownloadBase.NeedDownloadContent = sameIdentity.DownloadBase.NeedDownloadContent;
        Assert.True(await admission.AdmitAsync(
            redownload,
            TestContext.Current.CancellationToken,
            redownloadCompleted: true));

        Assert.Equal(2, list.Downloading.Count);
        Assert.Equal(2, queue.Enqueued.Count);
        Assert.Single(await historyService.GetByCidAsync(
            cid,
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateChecksIgnoreMutableProjectionContent(bool reviewBatch)
    {
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var list = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(list, tasks, store, projections, queue);
        var existing = CreateItem("persisted", Path.Combine(_directory, "persisted"), cid: 1001);
        existing.DownloadBase.NeedDownloadContent = DownloadContentSelection.All;
        await projections.AddDownloadingAsync(existing, TestContext.Current.CancellationToken);
        existing.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with { Audio = true };
        var duplicate = CreateItem("duplicate", Path.Combine(_directory, "duplicate"), cid: 1001);
        duplicate.DownloadBase.NeedDownloadContent = DownloadContentSelection.All;

        if (reviewBatch)
        {
            var review = await admission.ReviewDuplicatesAsync([Candidate(duplicate)], TestContext.Current.CancellationToken);
            Assert.Equal(0, Assert.Single(review.ActiveDuplicateIndices));
            Assert.Empty(review.CompletedDuplicateIndices);
        }
        else
        {
            Assert.False(await admission.AdmitAsync(duplicate, TestContext.Current.CancellationToken));
        }

        Assert.Single(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Empty(list.Downloading);
        Assert.Empty(queue.Enqueued);
    }

    [Fact]
    public async Task DuplicateReviewPrioritizesActiveKeysWithoutLoadingCandidateRows()
    {
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var history = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, history, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, history, clock);
        using var admission = CreateAdmission(
            new DownloadListState(), tasks, store, projections, new RecordingDownloadTaskQueue());
        var token = TestContext.Current.CancellationToken;

        await CompleteItemAsync(projections, tasks, CreateItem("previous", Path.Combine(_directory, "previous"), 1));
        var completed = CreateItem("completed", Path.Combine(_directory, "completed"), 2);
        await CompleteItemAsync(projections, tasks, completed);
        var active = CreateItem("active", Path.Combine(_directory, "active"), 1);
        var audio = CreateItem("audio", Path.Combine(_directory, "audio"), 2);
        audio.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with { Audio = true };
        await projections.AddDownloadingAsync(active, token);
        await projections.AddDownloadingAsync(audio, token);

        var allActive = await admission.ReviewDuplicatesAsync([Candidate(active), Candidate(audio)], token);
        Assert.True(allActive.ActiveDuplicateIndices.SetEquals([0, 1]));
        Assert.Empty(allActive.CompletedDuplicateIndices);
        Assert.Equal(0, store.HistoryPageRequestCount);

        var first = CreateItem("first", Path.Combine(_directory, "first"), 2);
        var repeated = CreateItem("repeated", Path.Combine(_directory, "repeated"), 2);
        var mixed = await admission.ReviewDuplicatesAsync([Candidate(active), Candidate(audio), Candidate(first), Candidate(repeated)], token);
        Assert.True(mixed.ActiveDuplicateIndices.SetEquals([0, 1, 3]));
        Assert.Equal(2, Assert.Single(mixed.CompletedDuplicateIndices));
        Assert.Equal(0, store.GetUnfinishedCallCount);
        Assert.Equal(0, store.CidProbeCount);
        Assert.Equal(0, store.HistoryPageRequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyHistoryWithoutContentKeepsAllContentDuplicateIdentity(bool reviewBatch)
    {
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var list = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(list, tasks, store, projections, queue);
        var legacy = new DownloadHistoryRecord(
            new DownloadTaskId("legacy"), 1001, 1, 1, "Series", "Episode", "01:00", "AVC",
            80, "1080P", "AAC", "1 GB", [], 1_700_000_000, "finished", "25 MB/s");
        Assert.True((await historyService.AddAsync(legacy, TestContext.Current.CancellationToken)).IsSuccess);
        var duplicate = CreateItem("duplicate", Path.Combine(_directory, "duplicate"), cid: 1001);
        duplicate.DownloadBase.NeedDownloadContent = DownloadContentSelection.All;

        if (reviewBatch)
        {
            var review = await admission.ReviewDuplicatesAsync([Candidate(duplicate)], TestContext.Current.CancellationToken);
            Assert.Equal(0, Assert.Single(review.CompletedDuplicateIndices));
            Assert.Empty(review.ActiveDuplicateIndices);
        }
        else
        {
            Assert.False(await admission.AdmitAsync(duplicate, TestContext.Current.CancellationToken));
        }

        Assert.Equal(DownloadContentSelection.All,
            DownloadTaskProjectionMapper.ToDownloadedItem(legacy).DownloadBase.NeedDownloadContent);
        Assert.Empty(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Empty(list.Downloading);
        Assert.Empty(queue.Enqueued);
    }

    [Fact]
    public async Task DifferentCidDisjointActionGetsNumberedBasePathBeforeAnyOutputExists()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var list = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(list, tasks, store, projections, queue);
        var basePath = Path.Combine(_directory, "cross-cid-auto");
        var media = CreateItem("cross-cid-media", basePath, cid: 1001);
        media.DownloadBase.NeedDownloadContent =
            DownloadContentSelection.None with { Video = true };
        await admission.AdmitAsync(media, TestContext.Current.CancellationToken);
        var subtitle = CreateItem("cross-cid-subtitle", basePath, cid: 2002);
        subtitle.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Subtitle = true,
            SelectedSubtitleTrackIds = [11]
        };
        Assert.DoesNotContain(
            Directory.EnumerateFiles(_directory),
            path => Path.GetFileName(path).StartsWith(
                "cross-cid-auto",
                StringComparison.OrdinalIgnoreCase));

        await admission.AdmitAsync(
            subtitle,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(basePath, media.DownloadBase.FilePath);
        Assert.Equal(basePath + "(1)", subtitle.DownloadBase.FilePath);
        Assert.Equal(2, list.Downloading.Count);
        Assert.Equal(2, queue.Enqueued.Count);
        Assert.Equal(2, (await tasks.GetUnfinishedAsync(
            TestContext.Current.CancellationToken)).Count);
    }

    [Fact]
    public async Task DifferentCidDisjointActionAlwaysGetsANumberedPath()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var list = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(list, tasks, store, projections, queue);
        var basePath = Path.Combine(_directory, "cross-cid-reject");
        var media = CreateItem("cross-cid-existing", basePath, cid: 1001);
        media.DownloadBase.NeedDownloadContent =
            DownloadContentSelection.None with { Video = true };
        await admission.AdmitAsync(media, TestContext.Current.CancellationToken);
        var subtitle = CreateItem("cross-cid-rejected", basePath, cid: 2002);
        subtitle.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Subtitle = true,
            SelectedSubtitleTrackIds = [11]
        };

        Assert.True(await admission.AdmitAsync(
            subtitle,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(basePath + "(1)", subtitle.DownloadBase.FilePath);
        Assert.Equal(2, (await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken)).Count);
        Assert.Equal(2, list.Downloading.Count);
        Assert.Equal(2, queue.Enqueued.Count);
        Assert.Equal(2, store.AddCallCount);
    }

    [Fact]
    public async Task SameCidOverlappingActionsAreRejectedBeforeCollisionResolution()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "same-cid-overlap");
        var first = CreateItem("same-cid-first", basePath, cid: 1001);
        first.DownloadBase.NeedDownloadContent =
            DownloadContentSelection.None with { Video = true };
        var second = CreateItem("same-cid-second", basePath, cid: 1001);
        second.DownloadBase.NeedDownloadContent =
            DownloadContentSelection.None with { Video = true };

        Assert.True(await admission.AdmitAsync(
            first, TestContext.Current.CancellationToken));
        Assert.False(await admission.AdmitAsync(
            second, TestContext.Current.CancellationToken));

        Assert.Equal(basePath, second.DownloadBase.FilePath);
        Assert.Single(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FailedRetryableTaskRetainsItsOutputReservation()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "retryable-output");
        var first = CreateItem("failed", basePath);
        await admission.AdmitAsync(first, TestContext.Current.CancellationToken).ConfigureAwait(true);
        var taskId = new DownloadTaskId(first.DownloadBase.Id);
        Assert.True((await tasks
            .StartAsync(taskId, TestContext.Current.CancellationToken)
            .ConfigureAwait(true)).IsSuccess);
        Assert.True((await tasks
            .FailAsync(
                taskId,
                new DownloadFailure("download.failed", "Transfer failed.", true),
                TestContext.Current.CancellationToken)
            .ConfigureAwait(true)).IsSuccess);

        var second = CreateItem("second", basePath);
        await admission.AdmitAsync(second, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal($"{basePath}(1)", second.DownloadBase.FilePath);
    }

    [Fact]
    public async Task CanceledTaskRetainsItsOutputReservationUntilDeleted()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "canceled-output");
        var first = CreateItem("canceled", basePath);
        await admission.AdmitAsync(first, TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True((await tasks
            .CancelAsync(new DownloadTaskId(first.DownloadBase.Id), TestContext.Current.CancellationToken)
            .ConfigureAwait(true)).IsSuccess);

        var second = CreateItem("replacement", basePath);
        await admission.AdmitAsync(second, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal($"{basePath}(1)", second.DownloadBase.FilePath);

        Assert.True((await tasks
            .DeleteAsync(new DownloadTaskId(first.DownloadBase.Id), TestContext.Current.CancellationToken)
            .ConfigureAwait(true)).IsSuccess);
        var third = CreateItem("after-cleanup", basePath);
        await admission.AdmitAsync(third, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(Path.GetFullPath(basePath), third.DownloadBase.FilePath);
    }

    [Fact]
    public async Task AdmissionSkipsDiskCollisionCreatedAfterDraftConstruction()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "late-disk-collision");
        var draft = CreateItem("draft", basePath);
        await File.WriteAllTextAsync(
            $"{basePath}.mp4",
            "foreign output",
            TestContext.Current.CancellationToken);

        await admission.AdmitAsync(draft, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal($"{basePath}(1)", draft.DownloadBase.FilePath);
        Assert.Equal(0, store.ReservationProbeCount);
        Assert.Equal(1, store.ReservationSnapshotCount);
    }

    [Fact]
    public async Task DiskCollisionAlwaysRenamesBeforePersisting()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "no-auto-suffix");
        await File.WriteAllTextAsync(
            $"{basePath}.mp4",
            "occupied",
            TestContext.Current.CancellationToken);
        var item = CreateItem("rejected", basePath);

        Assert.True(await admission.AdmitAsync(
            item,
            TestContext.Current.CancellationToken));

        Assert.Equal(basePath + "(1)", item.DownloadBase.FilePath);
        Assert.Single(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, store.ReservationProbeCount);
        Assert.Equal(1, store.ReservationSnapshotCount);
        Assert.Equal(1, store.AddCallCount);
    }

    [Fact]
    public async Task DatabaseCollisionAlwaysRenamesBeforePersisting()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var list = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(list, tasks, store, projections, queue);
        var basePath = Path.Combine(_directory, "db-no-auto-suffix");
        await admission.AdmitAsync(CreateItem("first", basePath), TestContext.Current.CancellationToken);
        var rejected = CreateItem("rejected", basePath);

        Assert.True(await admission.AdmitAsync(
            rejected, TestContext.Current.CancellationToken));

        Assert.Equal(basePath + "(1)", rejected.DownloadBase.FilePath);
        Assert.Equal(2, list.Downloading.Count);
        Assert.Equal(2, queue.Enqueued.Count);
        Assert.Equal(2, store.ReservationProbeCount);
        Assert.Equal(1, store.ReservationSnapshotCount);
        Assert.Equal(2, store.AddCallCount);
    }

    [Fact]
    public async Task IndependentAdmissionsShareTheTemplateDirectoryAndRenameOnlyCollidingFiles()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var list = new DownloadListState();
        var queue = new AdmissionObservingQueue(list, projections);
        using var admission = CreateAdmission(list, tasks, store, projections, queue);
        var directory = Path.Combine(_directory, "series");
        var first = CreateItem("first-page", Path.Combine(directory, "section", "page-1"), cid: 1);
        var second = CreateItem("other-download", Path.Combine(directory, "section", "page-1"), cid: 2);
        await Task.WhenAll(
            admission.AdmitAsync(first, TestContext.Current.CancellationToken),
            admission.AdmitAsync(second, TestContext.Current.CancellationToken));
        var next = CreateItem("next-page", Path.Combine(directory, "section", "page-2"), cid: 3);
        await admission.AdmitAsync(next, TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(directory, "section", "page-1"), first.DownloadBase.FilePath);
        Assert.Equal(Path.Combine(directory, "section", "page-1(1)"), second.DownloadBase.FilePath);
        Assert.Equal(Path.Combine(directory, "section", "page-2"), next.DownloadBase.FilePath);
        Assert.Equal(3, queue.ObservedPaths.Count);
        Assert.False(Directory.Exists(directory));
        Assert.False(Directory.Exists(directory + "(1)"));
        Assert.Equal(1, store.ReservationSnapshotCount);
    }

    [Fact]
    public async Task DistinctTemplateOutputPathsDoNotReadGlobalReservationSnapshots()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(new DownloadListState(), tasks, store, projections, queue);
        const int count = 64;
        for (var index = 0; index < count; index++)
        {
            var directory = Path.Combine(_directory, $"package-{index}");
            var item = CreateItem($"package-task-{index}", Path.Combine(directory, "page"));
            Assert.True(await admission.AdmitAsync(item, TestContext.Current.CancellationToken));
        }

        Assert.Equal(count, queue.Enqueued.Count);
        Assert.Equal(count, store.ReservationProbeCount);
        Assert.Equal(0, store.ReservationSnapshotCount);
        Assert.Equal(0, store.GetUnfinishedCallCount);
    }

    [Fact]
    public async Task RedownloadKeepsTheTemplateDirectoryAndPreservesExistingFiles()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        using var admission = CreateAdmission(
            new DownloadListState(), tasks, store, projections, new RecordingDownloadTaskQueue());
        var directory = Path.Combine(_directory, "series");
        Directory.CreateDirectory(directory);
        var existingPath = Path.Combine(directory, "page.mp4");
        await File.WriteAllTextAsync(existingPath, "old-video", TestContext.Current.CancellationToken);
        var numberedPath = Path.Combine(directory, "page(1).mp4");
        await File.WriteAllTextAsync(numberedPath, "numbered-video", TestContext.Current.CancellationToken);
        var item = CreateItem("redownload", Path.Combine(directory, "page"));

        Assert.True(await admission.AdmitAsync(
            item, TestContext.Current.CancellationToken,
            redownloadCompleted: true));

        Assert.Equal(Path.Combine(directory, "page(2)"), item.DownloadBase.FilePath);
        Assert.Equal("old-video", await File.ReadAllTextAsync(existingPath, TestContext.Current.CancellationToken));
        Assert.Equal("numbered-video", await File.ReadAllTextAsync(numberedPath, TestContext.Current.CancellationToken));
        Assert.Single(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RejectedPersistenceDoesNotCreateATemplateDirectory()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore) { RejectAdds = true };
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(new DownloadListState(), tasks, store, projections, queue);
        var directory = Path.Combine(_directory, "failed-series");
        var item = CreateItem("failed-page", Path.Combine(directory, "page"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => admission.AdmitAsync(
            item, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(directory));
        Assert.Empty(queue.Enqueued);
        Assert.Empty(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SameCidDifferentSelectedContentIsAdmitted()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        var list = new DownloadListState();
        using var admission = CreateAdmission(
            list,
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "shared-residual-output");
        var media = CreateItem("media", basePath, cid: 1001);
        media.DownloadBase.NeedDownloadContent =
            DownloadContentSelection.None with { Video = true };
        await admission.AdmitAsync(media, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            basePath + ".mp4",
            "owned-media",
            TestContext.Current.CancellationToken);
        var subtitle = CreateItem("subtitle", basePath, cid: 1001);
        subtitle.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Subtitle = true,
            SelectedSubtitleTrackIds = [11]
        };

        var admitted = await admission.AdmitAsync(
            subtitle,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(admitted);
        Assert.Equal(2, list.Downloading.Count);
        Assert.Equal(2, (await tasks.GetUnfinishedAsync(
            TestContext.Current.CancellationToken)).Count);
    }

    [Fact]
    public async Task ResidualActionDoesNotOverwriteAnExistingMatchingSidecar()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "foreign-sidecar-output");
        await File.WriteAllTextAsync(
            basePath + "_English.srt",
            "foreign-subtitle",
            TestContext.Current.CancellationToken);
        var subtitle = CreateItem("subtitle-foreign", basePath);
        subtitle.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Subtitle = true,
            SelectedSubtitleTrackIds = [11]
        };

        await admission.AdmitAsync(
            subtitle,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(basePath + "(1)", subtitle.DownloadBase.FilePath);
    }

    [Fact]
    public async Task MetadataGeneratingMediaDoesNotOverwriteAnExistingNfo()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(tasks, historyService, clock);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "existing-nfo-output");
        await File.WriteAllTextAsync(
            basePath + ".nfo",
            "foreign-metadata",
            TestContext.Current.CancellationToken);
        var item = CreateItem("nfo-conflict", basePath);
        item.NfoRequest = new DownloadNfoRequest("new metadata", "", "", [], [], [], null, "", []);

        await admission.AdmitAsync(
            item,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(basePath + "(1)", item.DownloadBase.FilePath);
    }

    [Theory]
    [InlineData(DownloadActionClaim.Media, ".mp4")]
    [InlineData(DownloadActionClaim.Subtitle, "_English.srt")]
    [InlineData(DownloadActionClaim.DanmakuAss, ".ass")]
    [InlineData(DownloadActionClaim.DanmakuXml, ".xml")]
    [InlineData(DownloadActionClaim.Cover, ".Cover.png")]
    [InlineData(DownloadActionClaim.Nfo, ".nfo")]
    public async Task ExistingOutputClaimsUseCanonicalUnicodeNormalization(
        DownloadActionClaim claim,
        string outputSuffix)
    {
        Directory.CreateDirectory(_directory);
        var requestedBasePath = Path.Combine(_directory, "caf\u00e9-output");
        var existingBasePath = Path.Combine(_directory, "cafe\u0301-output");
        await File.WriteAllTextAsync(existingBasePath + outputSuffix, "occupied", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(existingBasePath + "(1)" + outputSuffix, "also occupied", TestContext.Current.CancellationToken);

        var resolved = await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            requestedBasePath,
            static (_, _) => Task.FromResult(false),
            static _ => Task.FromResult<IReadOnlyList<string>>([]),
            TestContext.Current.CancellationToken,
            new DownloadActionClaims(claim));

        Assert.Equal(requestedBasePath + "(2)", resolved);
    }

    [Fact]
    public async Task DirectoriesAtOutputDestinationsBlockOnlyMatchingArtifacts()
    {
        var basePath = Path.Combine(_directory, "episode");
        Directory.CreateDirectory(basePath + ".mp4");
        Directory.CreateDirectory(basePath + "(1)_English.srt");
        Directory.CreateDirectory(basePath + "(2).Cover.jpg");

        var resolved = await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            basePath,
            static (_, _) => Task.FromResult(false),
            static _ => Task.FromResult<IReadOnlyList<string>>([]),
            TestContext.Current.CancellationToken,
            new DownloadActionClaims(DownloadActionClaim.Media | DownloadActionClaim.Subtitle));

        Assert.Equal(basePath + "(2)", resolved);
    }

    [Fact]
    public async Task NumberedOutputFitsTheFileNameAndRechecksShortenedCandidates()
    {
        Directory.CreateDirectory(_directory);
        var token = TestContext.Current.CancellationToken;
        var prefix = Path.Combine(_directory, new string('a', 247));
        var basePath = prefix + "🎵";
        await File.WriteAllTextAsync(basePath + ".mp4", "original", token);
        await File.WriteAllTextAsync(prefix + "(1).mp4", "occupied", token);

        var resolved = await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            basePath,
            static (_, _) => Task.FromResult(false),
            _ => Task.FromResult<IReadOnlyList<string>>([prefix + "(2)"]),
            token,
            new DownloadActionClaims(DownloadActionClaim.Media));

        Assert.Equal(prefix + "(3)", resolved);
        await File.WriteAllTextAsync(DownloadOutputLayout.GetDurlMediaPath(resolved), "new", token);
        Assert.Equal("original", await File.ReadAllTextAsync(basePath + ".mp4", token));
        Assert.Equal("occupied", await File.ReadAllTextAsync(prefix + "(1).mp4", token));
    }

    [Fact]
    public async Task NumberedSidecarsAndReservationsUseTheFirstAvailableName()
    {
        Directory.CreateDirectory(_directory);
        var token = TestContext.Current.CancellationToken;
        var basePath = Path.Combine(_directory, "s01.ep(3)_part");
        foreach (var suffix in new[]
        {
            "_English (US).srt", "(1).Cover.jpg", "(3)_ZH.srt", "(4).other", "(5)_notes.txt",
            "(5).Cover.txt", "(5)(1).mp4", "(50).mp4", "(5)_subtitle.srt.bak"
        })
        {
            await File.WriteAllTextAsync(basePath + suffix, "existing", token);
        }

        var resolved = await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            basePath,
            static (_, _) => throw new InvalidOperationException("The original name is already occupied on disk."),
            _ => Task.FromResult<IReadOnlyList<string>>([basePath + "(2)"]),
            token,
            new DownloadActionClaims(DownloadActionClaim.Subtitle | DownloadActionClaim.Cover));

        Assert.Equal(basePath + "(5)", resolved);
    }

    [Fact]
    public async Task DiskSidecarsDoNotBlockUnrequestedActions()
    {
        Directory.CreateDirectory(_directory);
        var token = TestContext.Current.CancellationToken;
        var basePath = Path.Combine(_directory, "episode");
        await File.WriteAllTextAsync(basePath + "_English.srt", "subtitle", token);
        await File.WriteAllTextAsync(basePath + ".Cover.jpg", "cover", token);

        var resolved = await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            basePath,
            static (_, _) => Task.FromResult(false),
            static _ => throw new InvalidOperationException("A free basename requires no reservation snapshot."),
            token,
            new DownloadActionClaims(DownloadActionClaim.Media));

        Assert.Equal(basePath, resolved);
    }

    [Fact]
    public async Task CanceledReservationSnapshotCannotReleaseTheOriginalName()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
                Path.Combine(_directory, "canceled"),
                static (_, _) => Task.FromResult(true),
                async _ =>
                {
                    await cancellation.CancelAsync().ConfigureAwait(false);
                    return [];
                },
                cancellation.Token));
    }

    [Fact]
    public async Task CollisionResolutionPreservesRawCandidateSpelling()
    {
        var basePath = Path.Combine(_directory, "cafe\u0301-output");

        var resolved = await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            basePath,
            static (_, _) => Task.FromResult(false),
            static _ => Task.FromResult<IReadOnlyList<string>>([]),
            TestContext.Current.CancellationToken);

        Assert.Equal(Path.GetFullPath(basePath), resolved, ignoreCase: false);
    }

    [Fact]
    public async Task FallbackRechecksOriginalBasenameFromCurrentSnapshot()
    {
        var basePath = Path.Combine(_directory, "released-between-observations");
        var resolved = await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            basePath,
            static (_, _) => Task.FromResult(true),
            static _ => Task.FromResult<IReadOnlyList<string>>([]),
            TestContext.Current.CancellationToken);

        Assert.Equal(basePath, resolved);
    }

    [Fact]
    public async Task AdmissionFreezesPhysicalPathBeforeReservationPersistenceProjectionAndQueue()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var listState = new DownloadListState();
        var queue = new AdmissionObservingQueue(listState, projections);
        var logicalBasePath = Path.Combine(_directory, "logical-alias", "cafe\u0301-output");
        var frozenBasePath = Path.Combine(_directory, "physical-target", "cafe\u0301-output");
        var resolver = new RecordingPhysicalOutputPathResolver(_ => frozenBasePath);
        using var admission = CreateAdmission(listState, tasks, store, projections, queue, resolver);
        var item = CreateItem("frozen", logicalBasePath);

        await admission.AdmitAsync(item, TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        var persisted = Assert.Single(await tasks.GetUnfinishedAsync(
            TestContext.Current.CancellationToken));
        var taskId = new DownloadTaskId(item.DownloadBase.Id);
        Assert.Equal([logicalBasePath], resolver.Inputs);
        Assert.Equal(0, store.ReservationSnapshotCount);
        Assert.Equal(1, store.ReservationProbeCount);
        Assert.Equal(frozenBasePath, item.DownloadBase.FilePath, ignoreCase: false);
        Assert.Equal(frozenBasePath, persisted.Output.BasePath, ignoreCase: false);
        Assert.Equal(
            frozenBasePath,
            projections.GetRequiredSnapshot(taskId).Output.BasePath,
            ignoreCase: false);
        Assert.Equal(item.DownloadBase.Id, Assert.Single(listState.Downloading).DownloadBase.Id);
        Assert.Equal(taskId, Assert.Single(queue.Enqueued));
        Assert.Equal([frozenBasePath], queue.ObservedPaths);
        Assert.DoesNotContain(
            logicalBasePath,
            new[] { item.DownloadBase.FilePath, persisted.Output.BasePath },
            StringComparer.Ordinal);
    }

    [Fact]
    public async Task ResolverFailureHasNoPersistenceListOrQueueSideEffects()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var listState = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        var logicalBasePath = Path.Combine(_directory, "broken-alias", "output");
        var resolver = new RecordingPhysicalOutputPathResolver(
            _ => throw new IOException("Alias resolution failed."));
        using var admission = CreateAdmission(listState, tasks, store, projections, queue, resolver);
        var item = CreateItem("unresolved", logicalBasePath);

        await Assert.ThrowsAsync<IOException>(() => admission.AdmitAsync(
            item,
            TestContext.Current.CancellationToken));

        Assert.Equal([logicalBasePath], resolver.Inputs);
        Assert.Equal(logicalBasePath, item.DownloadBase.FilePath, ignoreCase: false);
        Assert.Empty(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Empty(listState.Downloading);
        Assert.Empty(queue.Enqueued);
    }

    [Fact]
    public async Task PersistenceFailureDoesNotPublishToListOrQueue()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore) { RejectAdds = true };
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var listState = new DownloadListState();
        var queue = new RecordingDownloadTaskQueue();
        using var admission = CreateAdmission(listState, tasks, store, projections, queue);
        var item = CreateItem("rejected", Path.Combine(_directory, "rejected-output"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => admission.AdmitAsync(
            item,
            TestContext.Current.CancellationToken));

        Assert.Empty(await innerStore.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Empty(listState.Downloading);
        Assert.Empty(queue.Enqueued);
    }

    [Fact]
    public async Task RuntimeUnavailableRejectsAdmissionBeforePersistence()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var listState = new DownloadListState();
        var gateway = new DownloadTaskQueueGateway();
        gateway.MarkFaulted(new InvalidOperationException("Synthetic bootstrap failure."));
        using var admission = CreateAdmission(
            listState,
            tasks,
            store,
            projections,
            gateway,
            runtimeAvailability: gateway);
        var item = CreateItem("runtime-unavailable", Path.Combine(_directory, "output"));

        await Assert.ThrowsAsync<DownloadRuntimeUnavailableException>(() => admission.AdmitAsync(
            item,
            TestContext.Current.CancellationToken));

        Assert.Empty(await tasks.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Empty(listState.Downloading);
    }

    [Fact]
    public async Task InitializingRuntimeOwnsAdmissionUntilBootstrapCompletes()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var listState = new DownloadListState();
        var gateway = new DownloadTaskQueueGateway();
        using var admission = CreateAdmission(
            listState,
            tasks,
            store,
            projections,
            gateway,
            runtimeAvailability: gateway);
        var item = CreateItem("runtime-initializing", Path.Combine(_directory, "output"));

        await admission.AdmitAsync(item, TestContext.Current.CancellationToken);

        var persisted = Assert.IsType<DownloadTask>(await tasks.FindAsync(
            new DownloadTaskId(item.DownloadBase.Id),
            TestContext.Current.CancellationToken));
        Assert.Equal(DownloadPhase.Queued, persisted.Phase);
        Assert.Equal(item.DownloadBase.Id, Assert.Single(listState.Downloading).DownloadBase.Id);
        Assert.Equal(
            persisted.Id,
            Assert.Single(gateway.MarkFaulted(
                new InvalidOperationException("Synthetic terminal bootstrap failure."))));
    }

    [Fact]
    public async Task RuntimeFailureAfterPersistenceMarksCommittedTaskFailed()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var listState = new DownloadListState();
        using var admission = CreateAdmission(
            listState,
            tasks,
            store,
            projections,
            new RuntimeUnavailableQueue());
        var item = CreateItem("runtime-failed-after-commit", Path.Combine(_directory, "output"));

        await Assert.ThrowsAsync<DownloadRuntimeUnavailableException>(() => admission.AdmitAsync(
            item,
            TestContext.Current.CancellationToken));

        var persisted = Assert.IsType<DownloadTask>(await tasks.FindAsync(
            new DownloadTaskId(item.DownloadBase.Id),
            TestContext.Current.CancellationToken));
        Assert.Equal(DownloadPhase.Failed, persisted.Phase);
        Assert.Equal("download.runtime.unavailable", persisted.Failure?.Code);
        Assert.Equal(DownloadStatus.DownloadFailed, Assert.Single(listState.Downloading).Downloading.DownloadStatus);
    }

    [Fact]
    public async Task AliasesSharePhysicalCollisionSequenceAndRemainFrozenAfterRetarget()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        var frozenBasePath = Path.Combine(_directory, "physical-target", "output");
        var currentTarget = frozenBasePath;
        var resolver = new RecordingPhysicalOutputPathResolver(_ => currentTarget);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue(),
            resolver);
        var first = CreateItem("first-alias", Path.Combine(_directory, "alias-a", "output"));
        var second = CreateItem("second-alias", Path.Combine(_directory, "alias-b", "output"));

        await admission.AdmitAsync(first, TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        currentTarget = Path.Combine(_directory, "retargeted", "output");
        Assert.Equal(frozenBasePath, first.DownloadBase.FilePath, ignoreCase: false);
        Assert.Equal(
            frozenBasePath,
            projections.GetRequiredSnapshot(new DownloadTaskId(first.DownloadBase.Id)).Output.BasePath,
            ignoreCase: false);
        currentTarget = frozenBasePath;
        await admission.AdmitAsync(second, TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        Assert.Equal(frozenBasePath, first.DownloadBase.FilePath, ignoreCase: false);
        Assert.Equal($"{frozenBasePath}(1)", second.DownloadBase.FilePath, ignoreCase: false);
        Assert.Equal(2, resolver.Inputs.Count);
    }

    [Fact]
    public void CaseInsensitivePathKeyTreatsMacStyleCaseVariantsAsOneOutput()
    {
        var first = Path.Combine(_directory, "Video");
        var second = Path.Combine(_directory, "video");

        Assert.Equal(
            DownloadOutputPathKey.Create(first, ignoreCase: true),
            DownloadOutputPathKey.Create(second, ignoreCase: true));
        Assert.NotEqual(
            DownloadOutputPathKey.Create(first, ignoreCase: false),
            DownloadOutputPathKey.Create(second, ignoreCase: false));
    }

    [Fact]
    public void PlatformComparisonIsCaseInsensitiveOnWindowsAndMacOS()
    {
        var expected = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        Assert.Same(expected, DownloadOutputPathResolver.PlatformComparer);
    }

    [Fact]
    public async Task ActiveReservationHoleUsesFirstFreeSuffix()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(), tasks, store, projections, new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "video");
        await AdmitThreeWithHoleAsync(admission, basePath);

        var next = CreateItem("hole", basePath);
        await admission.AdmitAsync(next, TestContext.Current.CancellationToken);

        Assert.Equal($"{basePath}(2)", next.DownloadBase.FilePath);
    }

    [Fact]
    public async Task DiskOccupantBlocksReservationHole()
    {
        Directory.CreateDirectory(_directory);
        using var store = CreateStore();
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(), tasks, store, projections, new RecordingDownloadTaskQueue());
        var basePath = Path.Combine(_directory, "video");
        await AdmitThreeWithHoleAsync(admission, basePath);
        await File.WriteAllTextAsync(
            $"{basePath}(2).mp4", "foreign output", TestContext.Current.CancellationToken);

        var next = CreateItem("disk-hole", basePath);
        await admission.AdmitAsync(next, TestContext.Current.CancellationToken);

        Assert.Equal($"{basePath}(4)", next.DownloadBase.FilePath);
    }

    [Fact]
    public async Task ReopenedStoreStillUsesFirstFreeReservationHole()
    {
        Directory.CreateDirectory(_directory);
        var basePath = Path.Combine(_directory, "video");
        using (var firstStore = CreateStore())
        {
            var clock = new SystemClock();
            var firstHistoryService = DownloadHistoryService.CreateForSharedStore(firstStore);
            using var firstTasks = new DownloadTaskApplicationService(firstStore, firstHistoryService, clock);
            using var firstProjections = new DownloadTaskProjectionStore(
                firstTasks,
                firstHistoryService,
                clock);
            using var firstAdmission = CreateAdmission(
                new DownloadListState(), firstTasks, firstStore, firstProjections, new RecordingDownloadTaskQueue());
            await AdmitThreeWithHoleAsync(firstAdmission, basePath);
        }

        using var reopenedStore = CreateStore();
        var reopenedClock = new SystemClock();
        var reopenedHistoryService = DownloadHistoryService.CreateForSharedStore(reopenedStore);
        using var reopenedTasks = new DownloadTaskApplicationService(reopenedStore, reopenedHistoryService, reopenedClock);
        using var reopenedProjections = new DownloadTaskProjectionStore(
            reopenedTasks,
            reopenedHistoryService,
            reopenedClock);
        using var reopenedAdmission = CreateAdmission(
            new DownloadListState(), reopenedTasks, reopenedStore, reopenedProjections, new RecordingDownloadTaskQueue());
        var next = CreateItem("after-reopen", basePath);
        await reopenedAdmission.AdmitAsync(next, TestContext.Current.CancellationToken);

        Assert.Equal($"{basePath}(2)", next.DownloadBase.FilePath);
    }

    [Fact]
    public async Task RepeatedAdmissionsUseOnePointProbeAndOnlyCollisionSnapshots()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(),
            tasks,
            store,
            projections,
            new RecordingDownloadTaskQueue());

        const int admissionCount = 64;
        var basePath = Path.Combine(_directory, "same-output");
        for (var index = 0; index < admissionCount; index++)
        {
            var item = CreateItem($"task-{index}", basePath);
            await admission.AdmitAsync(item, TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
            Assert.Equal(index == 0 ? basePath : $"{basePath}({index})", item.DownloadBase.FilePath);
        }

        Assert.Equal(0, store.GetUnfinishedCallCount);
        Assert.Equal(0, store.CidProbeCount);
        Assert.Equal(0, store.HistoryPageRequestCount);
        Assert.Equal(admissionCount - 1, store.ReservationSnapshotCount);
        Assert.Equal(admissionCount, store.ReservationProbeCount);
        Assert.Equal(admissionCount, store.AddCallCount);
    }

    [Fact]
    public async Task DistinctAdmissionsUseOnlyOriginalBasenamePointQueries()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(), tasks, store, projections, new RecordingDownloadTaskQueue());

        const int admissionCount = 64;
        for (var index = 0; index < admissionCount; index++)
        {
            var basePath = Path.Combine(_directory, $"distinct-{index:D3}");
            var item = CreateItem($"distinct-task-{index}", basePath);
            await admission.AdmitAsync(item, TestContext.Current.CancellationToken);
            Assert.Equal(basePath, item.DownloadBase.FilePath);
        }

        Assert.Equal(admissionCount, store.ReservationProbeCount);
        Assert.Equal(0, store.ReservationSnapshotCount);
        Assert.Equal(admissionCount, store.AddCallCount);
        Assert.Equal(0, store.GetUnfinishedCallCount);
        Assert.Equal(0, store.CidProbeCount);
        Assert.Equal(0, store.HistoryPageRequestCount);
    }

    [Fact]
    public async Task LegacyNullKeyWithAlternateUnicodeSpellingEntersSnapshotFallback()
    {
        Directory.CreateDirectory(_directory);
        using var innerStore = CreateStore();
        var store = new CountingDownloadTaskStore(innerStore);
        var clock = new SystemClock();
        var historyService = DownloadHistoryService.CreateForSharedStore(store);
        using var tasks = new DownloadTaskApplicationService(store, historyService, clock);
        using var projections = new DownloadTaskProjectionStore(
            tasks,
            historyService,
            clock);
        using var admission = CreateAdmission(
            new DownloadListState(), tasks, store, projections, new RecordingDownloadTaskQueue());
        var decomposed = Path.Combine(_directory, "cafe\u0301-legacy-admission");
        var composed = Path.Combine(_directory, "caf\u00e9-legacy-admission");
        await admission.AdmitAsync(
            CreateItem("legacy-first", decomposed), TestContext.Current.CancellationToken);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, "download.db"),
            Pooling = false
        }.ToString()))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE download_base SET output_reservation_key = NULL
                WHERE id = 'legacy-first'
                """;
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var next = CreateItem("legacy-next", composed);
        await admission.AdmitAsync(next, TestContext.Current.CancellationToken);

        Assert.Equal($"{composed}(1)", next.DownloadBase.FilePath);
        Assert.Equal(2, store.ReservationProbeCount);
        Assert.Equal(1, store.ReservationSnapshotCount);
        Assert.Equal(2, store.AddCallCount);
    }

    private static async Task AdmitThreeWithHoleAsync(
        DownloadTaskAdmissionService admission,
        string basePath)
    {
        foreach (var (id, path) in new[]
        {
            ("zero", basePath),
            ("one", $"{basePath}(1)"),
            ("three", $"{basePath}(3)")
        })
        {
            var item = CreateItem(id, path);
            await admission.AdmitAsync(item, TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
            Assert.Equal(path, item.DownloadBase.FilePath);
        }
    }

    private SqliteDownloadTaskStore CreateStore()
    {
        return new SqliteDownloadTaskStore(
            new SqliteDownloadTaskStoreOptions(Path.Combine(_directory, "download.db")),
            new SystemClock());
    }

    private static DownloadTaskAdmissionService CreateAdmission(
        DownloadListState listState,
        IDownloadTaskApplicationService tasks,
        IDownloadDuplicateLookup duplicates,
        DownloadTaskProjectionStore projections,
        IDownloadTaskQueue queue,
        IPhysicalOutputPathResolver? resolver = null,
        IDownloadRuntimeAvailability? runtimeAvailability = null,
        IUiDispatcher? dispatcher = null)
    {
        var stateWriter = new DownloadTaskStateWriter(tasks);
        return new DownloadTaskAdmissionService(
            listState,
            tasks,
            duplicates,
            projections,
            new DownloadCommittedTaskDispatcher(queue, stateWriter),
            runtimeAvailability ?? new ReadyDownloadRuntimeAvailability(),
            resolver ?? new RecordingPhysicalOutputPathResolver(static path => path),
            dispatcher);
    }

    private static async Task CompleteItemAsync(
        DownloadTaskProjectionStore projections,
        IDownloadTaskApplicationService tasks,
        DownloadTaskDraft item)
    {
        await projections.AddDownloadingAsync(item, TestContext.Current.CancellationToken).ConfigureAwait(true);
        var stateWriter = new DownloadTaskStateWriter(tasks);
        var taskId = new DownloadTaskId(item.DownloadBase.Id);
        await stateWriter.StartAsync(taskId, TestContext.Current.CancellationToken).ConfigureAwait(true);
        await stateWriter.CompleteAsync(
            taskId,
            new DownloadCompletion(1, "completed", null),
            TestContext.Current.CancellationToken).ConfigureAwait(true);
    }

    private static DownloadTaskDraft CreateItem(string id, string basePath, long? cid = null)
    {
        return new DownloadTaskDraft(new DownloadBase
        {
            Id = id,
            Bvid = $"BV-{id}",
            Cid = cid ?? CreateCid(id),
            MainTitle = id,
            Name = id,
            FilePath = basePath
        }, default);
    }

    private static DownloadDuplicateKey Candidate(DownloadTaskDraft item) =>
        DownloadDuplicateKey.From(item.DownloadBase.Cid, item.DownloadBase.NeedDownloadContent);

    private static long CreateCid(string id)
    {
        var value = 17L;
        foreach (var character in id)
        {
            value = unchecked((value * 31) + character);
        }

        return value & long.MaxValue;
    }

    private sealed class CountingDownloadTaskStore(IDownloadTaskStore inner) :
        IDownloadTaskStore,
        IDownloadHistoryStore,
        IDownloadCompletionStore,
        IDownloadDuplicateLookup
    {
        private readonly IDownloadHistoryStore _history = inner as IDownloadHistoryStore ??
            throw new ArgumentException("The inner store must provide history storage.", nameof(inner));
        private readonly IDownloadCompletionStore _completion = inner as IDownloadCompletionStore ??
            throw new ArgumentException("The inner store must provide completion storage.", nameof(inner));
        private readonly IDownloadDuplicateLookup _duplicates = inner as IDownloadDuplicateLookup ??
            throw new ArgumentException("The inner store must support duplicate lookup.", nameof(inner));

        public bool RejectAdds { get; init; }

        public int GetUnfinishedCallCount { get; private set; }

        public int CidProbeCount { get; private set; }

        public int HistoryPageRequestCount { get; private set; }

        public int ReservationProbeCount { get; private set; }

        public int ReservationSnapshotCount { get; private set; }

        public int AddCallCount { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            inner.InitializeAsync(cancellationToken);

        public Task<OperationResult> AddAsync(
            DownloadTask task,
            CancellationToken cancellationToken)
        {
            AddCallCount++;
            return RejectAdds
                ? Task.FromResult(OperationResult.Failure(new OperationError(
                    "test.persistence_rejected",
                    "Persistence rejected the task.")))
                : inner.AddAsync(task, cancellationToken);
        }

        public Task<OperationResult> AddHistoryAsync(
            DownloadHistoryRecord history,
            CancellationToken cancellationToken) =>
            _history.AddHistoryAsync(history, cancellationToken);

        public Task<OperationResult> UpdateAsync(
            DownloadTask task,
            long expectedVersion,
            CancellationToken cancellationToken) =>
            inner.UpdateAsync(task, expectedVersion, cancellationToken);

        public Task<IReadOnlyList<DownloadStagingCleanup>> GetPendingStagingCleanupAsync(
            CancellationToken cancellationToken) =>
            _completion.GetPendingStagingCleanupAsync(cancellationToken);

        public Task<OperationResult> CompleteStagingCleanupAsync(
            DownloadStagingCleanup cleanup,
            CancellationToken cancellationToken) =>
            _completion.CompleteStagingCleanupAsync(cleanup, cancellationToken);
        public Task<OperationResult> CompleteAsync(
            DownloadTask task,
            DownloadHistoryRecord history,
            long expectedVersion,
            CancellationToken cancellationToken) =>
            _completion.CompleteAsync(task, history, expectedVersion, cancellationToken);

        public Task<DownloadTask?> FindAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken) => inner.FindAsync(taskId, cancellationToken);

        public Task<IReadOnlyList<DownloadTask>> GetUnfinishedAsync(
            CancellationToken cancellationToken)
        {
            GetUnfinishedCallCount++;
            return inner.GetUnfinishedAsync(cancellationToken);
        }

        public Task<IReadOnlyList<DownloadTask>> GetUnfinishedByCidAsync(
            long cid,
            CancellationToken cancellationToken)
        {
            CidProbeCount++;
            return inner.GetUnfinishedByCidAsync(cid, cancellationToken);
        }

        public Task<bool> IsOutputPathReservedAsync(
            string basePath,
            bool ignoreCase,
            CancellationToken cancellationToken)
        {
            ReservationProbeCount++;
            return inner.IsOutputPathReservedAsync(basePath, ignoreCase, cancellationToken);
        }

        public Task<IReadOnlyList<string>> GetActiveOutputReservationKeysAsync(
            bool ignoreCase,
            CancellationToken cancellationToken)
        {
            ReservationSnapshotCount++;
            return inner.GetActiveOutputReservationKeysAsync(ignoreCase, cancellationToken);
        }

        public Task<bool> HasOutputClaimConflictAsync(
            string basePath,
            long requestedCid,
            DownloadActionClaims requestedClaims,
            bool ignoreCase,
            CancellationToken cancellationToken)
        {
            ReservationProbeCount++;
            return inner.HasOutputClaimConflictAsync(
                basePath,
                requestedCid,
                requestedClaims,
                ignoreCase,
                cancellationToken);
        }

        public Task WarmHistoryAsync(CancellationToken cancellationToken) =>
            _duplicates.WarmHistoryAsync(cancellationToken);

        public ValueTask<DownloadDuplicateKind> FindDuplicateAsync(
            DownloadDuplicateKey key,
            CancellationToken cancellationToken) =>
            _duplicates.FindDuplicateAsync(key, cancellationToken);

        public Task<DownloadHistoryPage> GetHistoryPageAsync(
            DownloadHistoryCursor? cursor,
            int pageSize,
            CancellationToken cancellationToken,
            DownloadFinishedSort sort = DownloadFinishedSort.DownloadDesc)
        {
            HistoryPageRequestCount++;
            return _history.GetHistoryPageAsync(cursor, pageSize, cancellationToken, sort);
        }

        public Task<OperationResult> DeleteAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken) => inner.DeleteAsync(taskId, cancellationToken);

        public Task<OperationResult> DeleteHistoryAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken) =>
            _history.DeleteHistoryAsync(taskId, cancellationToken);

        public Task<OperationResult> ClearHistoryAsync(CancellationToken cancellationToken) =>
            _history.ClearHistoryAsync(cancellationToken);

        public Task<IReadOnlyList<QuarantinedDownloadRecord>> GetQuarantinedRecordsAsync(
            CancellationToken cancellationToken) => inner.GetQuarantinedRecordsAsync(cancellationToken);
    }

    private sealed class RecordingPhysicalOutputPathResolver(Func<string, string> resolve)
        : IPhysicalOutputPathResolver
    {
        public List<string> Inputs { get; } = [];

        public string ResolvePhysicalBasePath(string logicalBasePath)
        {
            Inputs.Add(logicalBasePath);
            return resolve(logicalBasePath);
        }
    }

    private sealed class TestDispatcher(Func<Action, Task> invoke) : IUiDispatcher
    {
        public Task InvokeAsync(Action action) => invoke(action);
    }

    private sealed class SignalingQueue : IDownloadTaskQueue
    {
        public TaskCompletionSource<DownloadTaskId> Enqueued { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Response { get; init; } = Task.CompletedTask;

        public Task EnqueueAsync(DownloadTaskId taskId, CancellationToken cancellationToken = default)
        {
            Enqueued.SetResult(taskId);
            return Response;
        }

        public Task<bool> CancelAsync(DownloadTaskId taskId) => Task.FromResult(false);
    }

    private sealed class TrackingDispatcher : IUiDispatcher
    {
        public bool InDispatch { get; private set; }
        public Task InvokeAsync(Action action)
        {
            InDispatch = true;
            try { action(); }
            finally { InDispatch = false; }
            return Task.CompletedTask;
        }
    }

    private sealed class AdmissionObservingQueue(
        DownloadListState listState,
        DownloadTaskProjectionStore projections) : IDownloadTaskQueue
    {
        public List<DownloadTaskId> Enqueued { get; } = [];

        public List<string> ObservedPaths { get; } = [];

        public Task EnqueueAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var listItem = Assert.Single(
                listState.Downloading,
                item => item.DownloadBase.Id == taskId.Value);
            Assert.Equal(
                listItem.DownloadBase.FilePath,
                projections.GetRequiredSnapshot(taskId).Output.BasePath,
                ignoreCase: false);
            Enqueued.Add(taskId);
            ObservedPaths.Add(listItem.DownloadBase.FilePath);
            return Task.CompletedTask;
        }

        public Task<bool> CancelAsync(DownloadTaskId taskId) => Task.FromResult(true);
    }

    private sealed class RuntimeUnavailableQueue : IDownloadTaskQueue
    {
        public Task EnqueueAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            throw new DownloadRuntimeUnavailableException("Synthetic runtime failure.");
        }

        public Task<bool> CancelAsync(DownloadTaskId taskId) => Task.FromResult(false);
    }

    public void Dispose()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, "download.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString());
        SqliteConnection.ClearPool(connection);

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
