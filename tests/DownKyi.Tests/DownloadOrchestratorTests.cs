using System.Collections.Concurrent;
using DownKyi.Application.Downloads;
using DownKyi.Application.Settings;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Images;
using DownKyi.Infrastructure.Time;
using DownKyi.Models;
using DownKyi.Services.Download;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class DownloadOrchestratorTests
{
    [Fact]
    public async Task ClosingWhilePauseIsPersistedLetsTheWorkerFinishPausing()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var id = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var runtime = context.CreateOrchestrator(new RecordingExecutor((_, cancellation) =>
        {
            started.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        }), workerCount: 1);
        context.Tasks.TaskChanged += (_, change) =>
        {
            if (change.Snapshot?.Phase == DownloadPhase.Pausing) runtime.Dispose();
            if (change.Snapshot?.Phase == DownloadPhase.Paused) paused.TrySetResult();
        };

        await runtime.StartAsync(token);
        await runtime.EnqueueAsync(id, token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        try
        {
            await runtime.PauseAllAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        Assert.Equal(DownloadPhase.Paused, (await GetTaskAsync(context, id)).Phase);
    }

    [Fact]
    public async Task ManualPauseAfterRequeueSupersedesEarlierGroupPause()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var id = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var runtime = context.CreateOrchestrator(new RecordingExecutor(async (_, cancellation) =>
        {
            if (started.TrySetResult())
            {
                await WaitForPhaseAsync(context, id, DownloadPhase.Pausing).ConfigureAwait(false);
                return;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
        }), workerCount: 1);
        await runtime.StartAsync(token);
        try
        {
            await runtime.EnqueueAsync(id, token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await runtime.PauseAllAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(DownloadPhase.Paused, (await GetTaskAsync(context, id)).Phase);
            Assert.True(await context.StateWriter.TryQueueResumeAsync(id, token));
            await runtime.EnqueueAsync(id, token);
            var manual = await context.StateWriter.PauseAsync(id, token);
            Assert.Equal(DownloadPhase.Paused, manual.Phase);
            await runtime.ResumeAllAsync(token);
            Assert.Equal(DownloadPhase.Paused, (await GetTaskAsync(context, id)).Phase);
        }
        finally
        {
            await runtime.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task IdleWorkerResumesOnceAndOwnsTheExecutionAfterTheCallerCancels()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var id = Assert.Single(await context.AddQueuedTasksAsync(1));
        var paused = await context.StateWriter.PauseAsync(id, token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        using var orchestrator = context.CreateOrchestrator(new RecordingExecutor(async (_, executionToken) =>
        {
            Interlocked.Increment(ref executions);
            started.TrySetResult(executionToken);
            await hold.Task.WaitAsync(executionToken).ConfigureAwait(false);
        }), workerCount: 2);
        await orchestrator.StartAsync(token);
        await orchestrator.PauseAllAsync(token);
        Assert.False(await orchestrator.TryResumeAsync(id, token));
        await orchestrator.ResumeAllAsync(token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            orchestrator.TryResumeAsync(id, new CancellationToken(canceled: true)));
        Assert.Same(paused, await GetTaskAsync(context, id));

        Assert.True(await orchestrator.TryResumeAsync(id, caller.Token));
        var active = await GetTaskAsync(context, id);
        Assert.Equal(DownloadPhase.Downloading, active.Phase);
        Assert.Equal(paused.Version + 1, active.Version);
        Assert.Equal(paused.Output.StagingToken, active.Output.StagingToken);
        var execution = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await caller.CancelAsync();
        Assert.False(execution.IsCancellationRequested);
        Assert.False(await orchestrator.TryResumeAsync(id, token));
        Assert.True(await orchestrator.CancelAsync(id));
        Assert.True(execution.IsCancellationRequested);
        await orchestrator.StopAsync(token);
        Assert.Equal(1, executions);
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("cancel")]
    [InlineData("stop")]
    public async Task InterruptedResumeWriteReleasesPauseAllWithoutStarting(string interrupt)
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var id = Assert.Single(await context.AddQueuedTasksAsync(1));
        var paused = await context.StateWriter.PauseAsync(id, token);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.InterceptNextStart(writeToken =>
        {
            writing.TrySetResult();
            return pending.Task.WaitAsync(writeToken);
        });
        var executions = 0;
        using var orchestrator = context.CreateOrchestrator(new RecordingExecutor((_, _) =>
        {
            Interlocked.Increment(ref executions);
            return Task.CompletedTask;
        }), workerCount: 1);
        await orchestrator.StartAsync(token);
        var resume = orchestrator.TryResumeAsync(id, caller.Token);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var duplicate = orchestrator.TryResumeAsync(id, token);
        Assert.False(duplicate.IsCompleted);
        var pause = orchestrator.PauseAllAsync(token);
        Assert.False(pause.IsCompleted);
        switch (interrupt)
        {
            case "caller": await caller.CancelAsync(); break;
            case "cancel": Assert.True(await orchestrator.CancelAsync(id)); break;
            case "stop": await orchestrator.StopAsync(token); break;
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resume.WaitAsync(TimeSpan.FromSeconds(5), token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => duplicate.WaitAsync(TimeSpan.FromSeconds(5), token));
        await pause.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.StopAsync(token);
        Assert.Equal(0, executions);
        Assert.Same(paused, await GetTaskAsync(context, id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedResumeLeavesTheTaskAloneAndReleasesTheWorker(bool rejectWrite)
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var ids = await context.AddQueuedTasksAsync(2);
        var before = await context.StateWriter.PauseAsync(ids[0], token);
        if (rejectWrite)
        {
            context.InterceptNextStart(_ => Task.FromResult(OperationResult.Failure(
                new OperationError("download.store.conflict", "Synthetic write conflict."))));
        }
        else
        {
            before = await context.StateWriter.CancelAsync(ids[0], token);
        }

        var started = new TaskCompletionSource<DownloadTaskId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = 0;
        using var orchestrator = context.CreateOrchestrator(new RecordingExecutor((id, _) =>
        {
            started.TrySetResult(id);
            return Task.CompletedTask;
        }, markFailed: (_, _) =>
        {
            Interlocked.Increment(ref failures);
            return Task.CompletedTask;
        }), workerCount: 1);
        await orchestrator.StartAsync(token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.TryResumeAsync(ids[0], token));
        await orchestrator.EnqueueAsync(ids[1], token);
        Assert.Equal(ids[1], await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token));
        await orchestrator.StopAsync(token);
        Assert.Same(before, await GetTaskAsync(context, ids[0]));
        Assert.Equal(0, failures);
    }

    [Fact]
    public async Task PauseAllKeepsResumedWorkBehindTheExistingQueue()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var ids = await context.AddQueuedTasksAsync(3);
        var paused = await context.StateWriter.PauseAsync(ids[2], token);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Tasks.TaskChanged += (_, change) =>
        {
            if (change.Snapshot?.Phase == DownloadPhase.Pausing) pausing.TrySetResult();
        };
        var order = new ConcurrentQueue<DownloadTaskId>();
        using var orchestrator = context.CreateOrchestrator(new RecordingExecutor(async (id, executionToken) =>
        {
            order.Enqueue(id);
            if (first.TrySetResult()) await pausing.Task.WaitAsync(executionToken).ConfigureAwait(false);
            if (id == ids[2]) last.TrySetResult();
        }), workerCount: 1);
        await orchestrator.StartAsync(token);
        await orchestrator.EnqueueAsync(ids[0], token);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.False(await orchestrator.TryResumeAsync(ids[2], token));
        await orchestrator.EnqueueAsync(ids[1], token);
        Assert.False(await orchestrator.TryResumeAsync(ids[2], token));
        await orchestrator.PauseAllAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.False(await orchestrator.TryResumeAsync(ids[2], token));
        Assert.Same(paused, await GetTaskAsync(context, ids[2]));
        await context.StateWriter.ResumeAsync(ids[2], token);
        await orchestrator.EnqueueAsync(ids[2], token);
        Assert.Equal(ids[0], Assert.Single(order));

        await orchestrator.ResumeAllAsync(token);
        await last.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.StopAsync(token);
        Assert.Equal([ids[0], ids[0], ids[1], ids[2]], order.ToArray());
    }

    [Fact]
    public async Task WorkerUsesOneStoreReadToClaimAQueuedTaskAndSkipsStaleEntries()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var ids = await context.AddQueuedTasksAsync(2);
        await context.StateWriter.PauseAsync(ids[0], token);
        var readsBeforeStart = context.QueuedReads;
        var started = new TaskCompletionSource<DownloadTaskId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor((id, _) =>
        {
            started.TrySetResult(id);
            return Task.CompletedTask;
        });
        using var orchestrator = context.CreateOrchestrator(executor, 1);
        await orchestrator.StartAsync(token);
        await orchestrator.EnqueueAsync(new DownloadTaskId("missing"), token);
        await orchestrator.EnqueueAsync(ids[0], token);
        await orchestrator.EnqueueAsync(ids[1], token);
        Assert.Equal(ids[1], await started.Task.WaitAsync(token));
        await orchestrator.StopAsync(token);
        Assert.Equal(1, context.QueuedReads - readsBeforeStart);
        Assert.Equal(DownloadPhase.Paused, (await GetTaskAsync(context, ids[0])).Phase);
        Assert.False(await context.StateWriter.TryStartAsync(ids[1], token));
    }

    [Fact]
    public async Task WorkerReleasesTheSlotWhenAStoreReadFailsDuringCleanup()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var ids = await context.AddQueuedTasksAsync(2);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor((id, _) =>
        {
            if (id == ids[0]) context.FailNextRead();
            else next.TrySetResult();
            return Task.CompletedTask;
        });
        using var orchestrator = context.CreateOrchestrator(executor, 1);
        await orchestrator.StartAsync(token);
        await orchestrator.EnqueueAsync(ids[0], token);
        await orchestrator.EnqueueAsync(ids[1], token);
        await next.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.False(await orchestrator.CancelAsync(ids[0]));
        await orchestrator.StopAsync(token);
    }

    [Fact]
    public async Task ResumeAllRecoversAfterTheStoppedWorkerCouldNotAcknowledgePause()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var ids = await context.AddQueuedTasksAsync(2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<DownloadTaskId>();
        using var orchestrator = context.CreateOrchestrator(new RecordingExecutor(async (id, _) =>
        {
            order.Enqueue(id);
            if (started.TrySetResult())
            {
                await WaitForPhaseAsync(context, id, DownloadPhase.Pausing).ConfigureAwait(false);
                context.FailNextRead();
            }
            if (id == ids[1]) next.TrySetResult();
        }), workerCount: 1);

        await orchestrator.StartAsync(token);
        await orchestrator.EnqueueAsync(ids[0], token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.EnqueueAsync(ids[1], token);
        await orchestrator.PauseAllAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        var interrupted = await GetTaskAsync(context, ids[0]);
        Assert.Equal(DownloadPhase.Pausing, interrupted.Phase);

        await orchestrator.ResumeAllAsync(token);
        await next.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.StopAsync(token);
        Assert.Equal([ids[0], ids[0], ids[1]], order.ToArray());
        Assert.Equal(interrupted.Output.StagingToken, (await GetTaskAsync(context, ids[0])).Output.StagingToken);
    }

    [Fact]
    public async Task ResumeAllReleasesOtherTasksAndRetriesOnlyTheFailedResume()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var ids = await context.AddQueuedTasksAsync(3);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource<DownloadTaskId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource<DownloadTaskId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var counts = new ConcurrentDictionary<DownloadTaskId, int>();
        using var orchestrator = context.CreateOrchestrator(new RecordingExecutor(async (id, _) =>
        {
            var count = counts.AddOrUpdate(id, 1, static (_, previous) => previous + 1);
            if (id == ids[2]) next.TrySetResult();
            else if (count == 1)
            {
                if (counts.Count == 2) bothStarted.TrySetResult();
                await WaitForPhaseAsync(context, id, DownloadPhase.Pausing).ConfigureAwait(false);
            }
            else if (!resumed.TrySetResult(id)) retried.TrySetResult(id);
        }), workerCount: 2);

        await orchestrator.StartAsync(token);
        foreach (var id in ids) await orchestrator.EnqueueAsync(id, token);
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.PauseAllAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        context.FailNextRead();
        var error = await Assert.ThrowsAsync<AggregateException>(() => orchestrator.ResumeAllAsync(token));
        Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(Assert.Single(error.InnerExceptions));
        var restored = await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await next.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var failed = restored == ids[0] ? ids[1] : ids[0];
        Assert.Equal(DownloadPhase.Paused, (await GetTaskAsync(context, failed)).Phase);

        await orchestrator.ResumeAllAsync(token);
        Assert.Equal(failed, await retried.Task.WaitAsync(TimeSpan.FromSeconds(5), token));
        await orchestrator.StopAsync(token);
        Assert.Equal([2, 2, 1], ids.Select(id => counts[id]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedResumeDoesNotOwnTheNextExecution(bool resumeManually)
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var id = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var orchestrator = context.CreateOrchestrator(new RecordingExecutor(async (_, executionToken) =>
        {
            if (started.TrySetResult())
            {
                await WaitForPhaseAsync(context, id, DownloadPhase.Pausing).ConfigureAwait(false);
                return;
            }

            resumed.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, executionToken).ConfigureAwait(false);
        }), workerCount: 1);

        await orchestrator.StartAsync(token);
        await orchestrator.EnqueueAsync(id, token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.PauseAllAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        context.FailNextRead();
        await Assert.ThrowsAsync<AggregateException>(() => orchestrator.ResumeAllAsync(token));
        if (resumeManually)
        {
            Assert.True(await orchestrator.TryResumeAsync(id, token));
        }
        else
        {
            await orchestrator.PauseAllAsync(token);
            await orchestrator.ResumeAllAsync(token);
        }

        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.ResumeAllAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(DownloadPhase.Downloading, (await GetTaskAsync(context, id)).Phase);
        await orchestrator.StopAsync(token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedResumeSurvivesThePreviousExecutionStopping(bool pauseAll)
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var ids = await context.AddQueuedTasksAsync(2);
        var id = ids[0];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        using var orchestrator = context.CreateOrchestrator(new RecordingExecutor(async (current, executionToken) =>
        {
            if (current == ids[1])
            {
                context.SetUnreadableTask(null);
                return;
            }
            if (Interlocked.Increment(ref runs) == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(executionToken).ConfigureAwait(false);
                if (!pauseAll) context.SetUnreadableTask(id);
                return;
            }
            resumed.TrySetResult();
        }), workerCount: 1);

        await orchestrator.StartAsync(token);
        await orchestrator.EnqueueAsync(id, token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.EnqueueAsync(ids[1], token);
        var pausing = await context.StateWriter.PauseAsync(id, token);
        Assert.Equal(DownloadPhase.Pausing, pausing.Phase);
        Assert.Equal(DownloadPhase.Queued, (await context.Tasks.QueueResumeAsync(id, token)).RequireValue().Phase);
        await orchestrator.EnqueueAsync(id, token);
        await orchestrator.EnqueueAsync(id, token);
        var pause = pauseAll ? orchestrator.PauseAllAsync(token) : Task.CompletedTask;
        release.TrySetResult();
        if (pauseAll)
        {
            await pause.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(DownloadPhase.Paused, (await GetTaskAsync(context, id)).Phase);
            await orchestrator.ResumeAllAsync(token);
        }

        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await orchestrator.StopAsync(token);
        Assert.Equal(2, runs);
        Assert.Equal(pausing.Output.StagingToken, (await GetTaskAsync(context, id)).Output.StagingToken);
    }

    [Fact]
    public async Task PauseAcknowledgementAfterCompletionDoesNotReportAnError()
    {
        using var context = new OrchestratorContext();
        var taskId = (await context.AddQueuedTasksAsync(1))[0];
        var token = TestContext.Current.CancellationToken;
        await context.StateWriter.StartAsync(taskId, token);
        await context.StateWriter.CompleteAsync(taskId, new DownloadCompletion(1, "finished", null), token);

        await context.StateWriter.ConfirmPausedIfPausingAsync(taskId, token);
        Assert.Null(await context.Tasks.FindAsync(taskId, token));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task EventDrivenWorkersExecuteEachTaskExactlyOnce(int workerCount)
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(48);
        var executions = new ConcurrentDictionary<DownloadTaskId, int>();
        var allExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor((taskId, _) =>
        {
            executions.AddOrUpdate(taskId, 1, static (_, count) => count + 1);
            if (executions.Count == taskIds.Length)
            {
                allExecuted.TrySetResult();
            }

            return Task.CompletedTask;
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        foreach (var taskId in taskIds)
        {
            await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
            await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        }

        await allExecuted.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(taskIds.Length, executions.Count);
        Assert.All(executions.Values, count => Assert.Equal(1, count));
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AdmissionDoesNotWaitForBoundedWorkerQueueCapacity()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(96);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorkers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(async (_, cancellationToken) =>
        {
            firstStarted.TrySetResult();
            await releaseWorkers.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(taskIds.Select(taskId =>
                orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken)))
            .WaitAsync(TestContext.Current.CancellationToken);

        await firstStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        releaseWorkers.TrySetResult();
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PauseAllStopsAtActiveExecutionsAndBlocksBoundedQueueDispatch()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(40);
        var started = new ConcurrentDictionary<DownloadTaskId, byte>();
        var fourStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(async (taskId, _) =>
        {
            started.TryAdd(taskId, 0);
            if (started.Count == 4)
            {
                fourStarted.TrySetResult();
            }

            await WaitForPhaseAsync(context, taskId, DownloadPhase.Pausing)
                .ConfigureAwait(false);
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 4);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(taskIds.Select(taskId =>
            orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken)));
        await fourStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        await orchestrator.PauseAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, started.Count);
        foreach (var taskId in taskIds)
        {
            var task = Assert.IsType<DownloadTask>(await context.Tasks.FindAsync(
                taskId,
                TestContext.Current.CancellationToken));
            Assert.Equal(
                started.ContainsKey(taskId) ? DownloadPhase.Paused : DownloadPhase.Queued,
                task.Phase);
            if (!started.ContainsKey(taskId))
            {
                Assert.Null(task.Transfer.BackendIdentity);
            }
        }

        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Assert.Equal(4, started.Count);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PauseAndResumeAllWaitsForThreeConfirmationsAndKeepsFourthQueued()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(4);
        HashSet<DownloadTaskId> initiallyActive = [.. taskIds.Take(3)];
        var executionCounts = new ConcurrentDictionary<DownloadTaskId, int>();
        var initialStarts = new ConcurrentDictionary<DownloadTaskId, byte>();
        var resumedStarts = new ConcurrentQueue<DownloadTaskId>();
        var threeInitialTasksStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allThreePausing = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allThreePaused = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var threeTasksStartedAfterResume = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseConfirmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResumedExecutions = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pausingCount = 0;
        var pausedCount = 0;
        context.Tasks.TaskChanged += (_, args) =>
        {
            if (!initiallyActive.Contains(args.TaskId))
            {
                return;
            }

            if (args.Snapshot?.Phase == DownloadPhase.Pausing
                && Interlocked.Increment(ref pausingCount) == initiallyActive.Count)
            {
                allThreePausing.TrySetResult();
            }

            if (args.Snapshot?.Phase == DownloadPhase.Paused
                && Interlocked.Increment(ref pausedCount) == initiallyActive.Count)
            {
                allThreePaused.TrySetResult();
            }
        };
        var executor = new RecordingExecutor(async (taskId, cancellationToken) =>
        {
            var executionCount = executionCounts.AddOrUpdate(
                taskId,
                1,
                static (_, current) => current + 1);
            if (initiallyActive.Contains(taskId) && executionCount == 1)
            {
                initialStarts.TryAdd(taskId, 0);
                if (initialStarts.Count == initiallyActive.Count)
                {
                    threeInitialTasksStarted.TrySetResult();
                }

                await pauseConfirmed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            resumedStarts.Enqueue(taskId);
            if (resumedStarts.Count == initiallyActive.Count)
            {
                threeTasksStartedAfterResume.TrySetResult();
            }

            await releaseResumedExecutions.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 3);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        foreach (var taskId in taskIds)
        {
            await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        }

        await threeInitialTasksStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        var pause = orchestrator.PauseAllAsync(TestContext.Current.CancellationToken);
        await allThreePausing.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.False(pause.IsCompleted);
        foreach (var taskId in initiallyActive)
        {
            Assert.Equal(DownloadPhase.Pausing, (await GetTaskAsync(context, taskId)).Phase);
        }

        var queuedBeforeConfirmation = DownloadTaskProjectionMapper.ToDownloadingItem(
            await GetTaskAsync(context, taskIds[3]));
        Assert.Equal(DownloadPhase.Queued, (await GetTaskAsync(context, taskIds[3])).Phase);
        Assert.Equal(DownloadStatus.WaitForDownload, queuedBeforeConfirmation.Downloading.DownloadStatus);
        Assert.Same(ButtonIcon.Pause, queuedBeforeConfirmation.StartOrPause);

        pauseConfirmed.TrySetResult();
        await pause.WaitAsync(TestContext.Current.CancellationToken);
        await allThreePaused.Task.WaitAsync(TestContext.Current.CancellationToken);

        foreach (var taskId in initiallyActive)
        {
            Assert.Equal(DownloadPhase.Paused, (await GetTaskAsync(context, taskId)).Phase);
        }

        var queuedAfterConfirmation = DownloadTaskProjectionMapper.ToDownloadingItem(
            await GetTaskAsync(context, taskIds[3]));
        Assert.Equal(DownloadPhase.Queued, (await GetTaskAsync(context, taskIds[3])).Phase);
        Assert.Equal(DownloadStatus.WaitForDownload, queuedAfterConfirmation.Downloading.DownloadStatus);
        Assert.Same(ButtonIcon.Pause, queuedAfterConfirmation.StartOrPause);

        await orchestrator.ResumeAllAsync(TestContext.Current.CancellationToken);
        await threeTasksStartedAfterResume.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            initiallyActive.OrderBy(static taskId => taskId.Value),
            resumedStarts.OrderBy(static taskId => taskId.Value));
        Assert.Equal(DownloadPhase.Queued, (await GetTaskAsync(context, taskIds[3])).Phase);

        releaseResumedExecutions.TrySetResult();
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ResumeRestoresPauseOwnedTaskBeforeDispatchReopens()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(2);
        var firstStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var phaseAtNextDispatch = new TaskCompletionSource<DownloadPhase>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNextExecution = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var executionCounts = new ConcurrentDictionary<DownloadTaskId, int>();
        var executor = new RecordingExecutor(async (taskId, cancellationToken) =>
        {
            var count = executionCounts.AddOrUpdate(taskId, 1, static (_, current) => current + 1);
            if (taskId == taskIds[0] && count == 1)
            {
                firstStarted.TrySetResult();
                await WaitForPhaseAsync(context, taskId, DownloadPhase.Pausing)
                    .ConfigureAwait(false);
                return;
            }

            var pauseOwnedTask = Assert.IsType<DownloadTask>(await context.Tasks.FindAsync(
                taskIds[0],
                TestContext.Current.CancellationToken).ConfigureAwait(false));
            phaseAtNextDispatch.TrySetResult(pauseOwnedTask.Phase);
            await releaseNextExecution.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskIds[0], TestContext.Current.CancellationToken);
        await firstStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskIds[1], TestContext.Current.CancellationToken);
        await orchestrator.PauseAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DownloadPhase.Paused, (await GetTaskAsync(context, taskIds[0])).Phase);
        Assert.Equal(DownloadPhase.Queued, (await GetTaskAsync(context, taskIds[1])).Phase);

        await orchestrator.ResumeAllAsync(TestContext.Current.CancellationToken);
        var restoredPhase = await phaseAtNextDispatch.Task
            .WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(restoredPhase is DownloadPhase.Queued or DownloadPhase.Downloading);

        releaseNextExecution.TrySetResult();
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RepeatedPauseWaitsForTheSameWorkerAndOnlyTheLastResumeDispatchesIt()
    {
        using var context = new OrchestratorContext();
        var token = TestContext.Current.CancellationToken;
        var taskId = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var executor = new RecordingExecutor(async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref executions) == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            resumed.TrySetResult();
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);
        await orchestrator.StartAsync(token);
        await orchestrator.EnqueueAsync(taskId, token);
        await started.Task.WaitAsync(token);

        var firstPause = orchestrator.PauseAllAsync(token);
        await WaitForPhaseAsync(context, taskId, DownloadPhase.Pausing);
        var secondPause = orchestrator.PauseAllAsync(token);
        await firstPause.WaitAsync(token);
        Assert.False(secondPause.IsCompleted);
        var firstResume = orchestrator.ResumeAllAsync(token);
        await secondPause.WaitAsync(token);
        var lastResume = orchestrator.ResumeAllAsync(token);
        await firstResume.WaitAsync(token);
        Assert.False(lastResume.IsCompleted);
        release.TrySetResult();
        await lastResume.WaitAsync(token);
        await resumed.Task.WaitAsync(token);
        await orchestrator.StopAsync(token);
        Assert.Equal(2, executions);
    }

    [Fact]
    public async Task LatestResumeIntentWinsAfterRapidPauseThenResume()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId taskId = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor((_, _) =>
        {
            started.TrySetResult();
            return Task.CompletedTask;
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        var pause = orchestrator.PauseAllAsync(TestContext.Current.CancellationToken);
        var resume = orchestrator.ResumeAllAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(pause, resume).WaitAsync(TestContext.Current.CancellationToken);

        await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LatestPauseIntentWinsAfterRapidResumeThenPause()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId taskId = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor((_, _) =>
        {
            started.TrySetResult();
            return Task.CompletedTask;
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.PauseAllAsync(TestContext.Current.CancellationToken);
        var resume = orchestrator.ResumeAllAsync(TestContext.Current.CancellationToken);
        var pause = orchestrator.PauseAllAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(resume, pause).WaitAsync(TestContext.Current.CancellationToken);

        await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Assert.False(started.Task.IsCompleted);

        await orchestrator.ResumeAllAsync(TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RestartReopensRuntimeOnlyDispatchGate()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId taskId = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor((_, _) =>
        {
            started.TrySetResult();
            return Task.CompletedTask;
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.PauseAllAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Assert.False(started.Task.IsCompleted);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UnconfirmedPauseDoesNotBecomePausedOrReopenDispatch()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(2);
        var firstStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(async (taskId, cancellationToken) =>
        {
            if (taskId == taskIds[0])
            {
                firstStarted.TrySetResult();
                await WaitForPhaseAsync(context, taskId, DownloadPhase.Pausing)
                    .ConfigureAwait(false);
                await context.StateWriter.FailAsync(
                    taskId,
                    new DownloadFailure(
                        "download.transfer.pause-unconfirmed",
                        "Synthetic unconfirmed pause.",
                        true),
                    CancellationToken.None).ConfigureAwait(false);
                return;
            }

            queuedStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskIds[0], TestContext.Current.CancellationToken);
        await firstStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskIds[1], TestContext.Current.CancellationToken);

        await orchestrator.PauseAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DownloadPhase.Failed, (await GetTaskAsync(context, taskIds[0])).Phase);
        Assert.Equal(DownloadPhase.Queued, (await GetTaskAsync(context, taskIds[1])).Phase);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Assert.False(queuedStarted.Task.IsCompleted);

        await orchestrator.ResumeAllAsync(TestContext.Current.CancellationToken);
        await queuedStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancelingOneActiveTaskDoesNotStopTheWorker()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(2);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(async (taskId, cancellationToken) =>
        {
            if (taskId == taskIds[0])
            {
                firstStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return;
            }

            secondExecuted.TrySetResult();
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskIds[0], TestContext.Current.CancellationToken);
        await firstStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.True(await orchestrator.CancelAsync(taskIds[0]));
        await orchestrator.EnqueueAsync(taskIds[1], TestContext.Current.CancellationToken);
        await secondExecuted.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancelingActiveTaskWaitsForExecutionToReleaseOwnedResources()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId taskId = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExecution = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancellationObserved.TrySetResult();
                await releaseExecution.Task.ConfigureAwait(false);
                throw;
            }
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);

        var cancellation = orchestrator.CancelAsync(taskId);
        await cancellationObserved.Task.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.False(cancellation.IsCompleted);
        }
        finally
        {
            releaseExecution.TrySetResult();
        }

        Assert.True(await cancellation.WaitAsync(TestContext.Current.CancellationToken));
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancelingActiveTaskTimesOutWithoutPretendingExecutionStopped()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId taskId = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExecution = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancellationObserved.TrySetResult();
                await releaseExecution.Task.ConfigureAwait(false);
                throw;
            }
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);

        var cancellation = orchestrator.CancelAsync(taskId);
        await cancellationObserved.Task.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(
                () => cancellation.WaitAsync(TestContext.Current.CancellationToken));
            Assert.True(cancellation.IsCompleted);
            Assert.True(cancellation.IsFaulted);
            Assert.False(releaseExecution.Task.IsCompleted);
        }
        finally
        {
            releaseExecution.TrySetResult();
        }

        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancelingOneConcurrentTaskDoesNotCancelAnotherTasksToken()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(2);
        var started = new ConcurrentDictionary<DownloadTaskId, CancellationToken>();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(async (taskId, cancellationToken) =>
        {
            started[taskId] = cancellationToken;
            if (started.Count == taskIds.Length)
            {
                bothStarted.TrySetResult();
            }

            if (taskId == taskIds[0])
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return;
            }

            await secondMayFinish.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 2);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskIds[0], TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskIds[1], TestContext.Current.CancellationToken);
        await bothStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.True(await orchestrator.CancelAsync(taskIds[0]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Task.Delay(Timeout.InfiniteTimeSpan, started[taskIds[0]]));
        Assert.False(started[taskIds[1]].IsCancellationRequested);

        secondMayFinish.TrySetResult();
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ShutdownRecoversActiveTaskToQueuedState()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId taskId = Assert.Single(await context.AddQueuedTasksAsync(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(
            async (_, cancellationToken) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            },
            async () =>
            {
                var task = await context.Tasks.FindAsync(taskId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (task?.Phase is DownloadPhase.Downloading or DownloadPhase.Pausing)
                {
                    await context.StateWriter
                        .RecoverInterruptedAsync(taskId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            });
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);

        var restored = Assert.IsType<DownloadTask>(
            await context.Tasks.FindAsync(taskId, TestContext.Current.CancellationToken));
        Assert.Equal(DownloadPhase.Queued, restored.Phase);
    }

    [Fact]
    public async Task UnexpectedCancellationFailsTaskWithoutStoppingWorker()
    {
        using var context = new OrchestratorContext();
        DownloadTaskId[] taskIds = await context.AddQueuedTasksAsync(2);
        var secondExecuted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new RecordingExecutor(
            (taskId, _) => taskId == taskIds[0]
                ? Task.FromException(new TaskCanceledException("Synthetic transport timeout."))
                : CompleteSecondAsync(),
            markFailed: (taskId, cancellationToken) => context.StateWriter.FailAsync(
                taskId,
                DownloadActivityPresenter.CreateRetryableFailure(),
                cancellationToken));
        using var orchestrator = context.CreateOrchestrator(executor, workerCount: 1);

        await orchestrator.StartAsync(TestContext.Current.CancellationToken);
        await orchestrator.EnqueueAsync(taskIds[0], TestContext.Current.CancellationToken);
        await WaitForPhaseAsync(context, taskIds[0], DownloadPhase.Failed);
        await orchestrator.EnqueueAsync(taskIds[1], TestContext.Current.CancellationToken);
        await secondExecuted.Task.WaitAsync(TestContext.Current.CancellationToken);
        await orchestrator.StopAsync(TestContext.Current.CancellationToken);

        Task CompleteSecondAsync()
        {
            secondExecuted.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private static async Task WaitForPhaseAsync(
        OrchestratorContext context,
        DownloadTaskId taskId,
        DownloadPhase expected)
    {
        while (true)
        {
            var task = await context.Tasks.FindAsync(
                taskId,
                TestContext.Current.CancellationToken).ConfigureAwait(false);
            if (task?.Phase == expected)
            {
                return;
            }

            await Task.Delay(
                TimeSpan.FromMilliseconds(20),
                TestContext.Current.CancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<DownloadTask> GetTaskAsync(
        OrchestratorContext context,
        DownloadTaskId taskId)
    {
        return Assert.IsType<DownloadTask>(await context.Tasks.FindAsync(
            taskId,
            TestContext.Current.CancellationToken).ConfigureAwait(false));
    }

    private sealed class OrchestratorContext : IDisposable
    {
        private readonly InMemoryDownloadTaskStore _store = new();

        public OrchestratorContext()
        {
            Tasks = new DownloadTaskApplicationService(_store, DownloadHistoryService.CreateForSharedStore(_store), new SystemClock());
            StateWriter = new DownloadTaskStateWriter(Tasks);
        }

        public DownloadTaskApplicationService Tasks { get; }

        public DownloadTaskStateWriter StateWriter { get; }
        public int QueuedReads => _store.QueuedReads;
        public void FailNextRead() => _store.FailNextRead = true;
        public void SetUnreadableTask(DownloadTaskId? id) => _store.UnreadableTask = id;
        public void InterceptNextStart(Func<CancellationToken, Task<OperationResult>> write) =>
            _store.NextStart = write;

        public async Task<DownloadTaskId[]> AddQueuedTasksAsync(int count)
        {
            var taskIds = new DownloadTaskId[count];
            for (var index = 0; index < count; index++)
            {
                var taskId = new DownloadTaskId($"queue-{index}");
                taskIds[index] = taskId;
                var task = DownloadTask.Create(
                    taskId,
                    new DownloadTaskMetadata(
                        new DownloadMediaIdentity($"BV{index}", index, index, 0, index, index),
                        "title",
                        $"part-{index}",
                        "00:01",
                        "avc1",
                        new DownloadQuality(80, "1080P"),
                        new DownloadQuality(30280, "AAC"),
                        string.Empty,
                        string.Empty,
                        0),
                    new DownloadPlan(DownloadContentSelection.None, [], 0, nfoRequest: null),
                    new DownloadOutput($"task-{index}", null),
                    DateTimeOffset.UnixEpoch);
                Assert.True((await Tasks.AddAsync(
                        task,
                        TestContext.Current.CancellationToken)
                    .ConfigureAwait(false)).IsSuccess);
            }

            return taskIds;
        }

        public DownloadOrchestrator CreateOrchestrator(
            IDownloadTaskExecutor executor,
            int workerCount)
        {
            return new DownloadOrchestrator(
                executor,
                StateWriter,
                Tasks,
                workerCount,
                NullLogger<DownloadOrchestrator>.Instance);
        }

        public void Dispose()
        {
            Tasks.Dispose();
        }
    }

    private sealed class RecordingExecutor(
        Func<DownloadTaskId, CancellationToken, Task> execute,
        Func<Task>? persist = null,
        Func<DownloadTaskId, CancellationToken, Task>? markFailed = null) : IDownloadTaskExecutor
    {
        public Task ExecuteAsync(DownloadTaskId taskId, CancellationToken cancellationToken)
        {
            return execute(taskId, cancellationToken);
        }

        public Task MarkFailedAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            return markFailed?.Invoke(taskId, cancellationToken) ?? Task.CompletedTask;
        }

        public Task PersistShutdownStateAsync()
        {
            return persist?.Invoke() ?? Task.CompletedTask;
        }

    }

    private sealed class InMemoryDownloadTaskStore :
        IDownloadTaskStore,
        IDownloadHistoryStore,
        IDownloadCompletionStore
    {
        private readonly Lock _sync = new();
        private readonly Dictionary<DownloadTaskId, DownloadTask> _tasks = [];
        private readonly Dictionary<DownloadTaskId, DownloadHistoryRecord> _history = [];

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<OperationResult> AddAsync(
            DownloadTask task,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (!_tasks.TryAdd(task.Id, task))
                {
                    return Task.FromResult(OperationResult.Failure(new OperationError(
                        "download.store.conflict",
                        "Task already exists.",
                        OperationErrorKind.Conflict)));
                }
            }

            return Task.FromResult(OperationResult.Success());
        }

        public Task<OperationResult> AddHistoryAsync(
            DownloadHistoryRecord history,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                _history[history.Id] = history;
            }

            return Task.FromResult(OperationResult.Success());
        }

        public Func<CancellationToken, Task<OperationResult>>? NextStart { get; set; }

        public Task<OperationResult> UpdateAsync(
            DownloadTask task,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (task.Phase == DownloadPhase.Downloading && NextStart is { } write)
            {
                NextStart = null;
                return write(cancellationToken);
            }
            lock (_sync)
            {
                if (!_tasks.TryGetValue(task.Id, out var current) ||
                    current.Version != expectedVersion)
                {
                    return Task.FromResult(OperationResult.Failure(new OperationError(
                        "download.store.conflict",
                        "Task version changed.",
                        OperationErrorKind.Conflict)));
                }

                if (task.Phase == DownloadPhase.Deleted)
                {
                    _tasks.Remove(task.Id);
                }
                else
                {
                    _tasks[task.Id] = task;
                }
            }

            return Task.FromResult(OperationResult.Success());
        }

        public Task<IReadOnlyList<DownloadStagingCleanup>> GetPendingStagingCleanupAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DownloadStagingCleanup>>([]);

        public Task<OperationResult> CompleteStagingCleanupAsync(
            DownloadStagingCleanup cleanup,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> CompleteAsync(
            DownloadTask task,
            DownloadHistoryRecord history,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (!_tasks.TryGetValue(task.Id, out var current) ||
                    current.Version != expectedVersion)
                {
                    return Task.FromResult(OperationResult.Failure(new OperationError(
                        "download.store.conflict",
                        "Task version changed.",
                        OperationErrorKind.Conflict)));
                }

                _tasks.Remove(task.Id);
                _history[history.Id] = history;
            }

            return Task.FromResult(OperationResult.Success());
        }

        public int QueuedReads { get; private set; }
        public bool FailNextRead { get; set; }
        public DownloadTaskId? UnreadableTask { get; set; }

        public Task<DownloadTask?> FindAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (FailNextRead || taskId == UnreadableTask)
                {
                    FailNextRead = false;
                    throw new Microsoft.Data.Sqlite.SqliteException("Simulated busy store", 5);
                }

                _tasks.TryGetValue(taskId, out var task);
                if (task?.Phase == DownloadPhase.Queued) QueuedReads++;
                return Task.FromResult(task);
            }
        }

        public Task<IReadOnlyList<DownloadTask>> GetUnfinishedAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                return Task.FromResult<IReadOnlyList<DownloadTask>>(
                    _tasks.Values.Where(task => task.Phase != DownloadPhase.Completed).ToArray());
            }
        }

        public Task<bool> IsOutputPathReservedAsync(
            string basePath,
            bool ignoreCase,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            lock (_sync)
            {
                return Task.FromResult(_tasks.Values.Any(task =>
                    task.Phase != DownloadPhase.Completed &&
                    task.Output.BasePath.Equals(basePath, comparison)));
            }
        }

        public Task<IReadOnlyList<string>> GetActiveOutputReservationKeysAsync(
            bool ignoreCase,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                return Task.FromResult<IReadOnlyList<string>>(_tasks.Values
                    .Where(task => task.Phase != DownloadPhase.Completed)
                    .Select(task => DownloadOutputPathKey.Create(task.Output.BasePath, ignoreCase))
                    .ToArray());
            }
        }

        public Task<DownloadHistoryPage> GetHistoryPageAsync(
            DownloadHistoryCursor? cursor,
            int pageSize,
            CancellationToken cancellationToken,
            DownloadFinishedSort sort = DownloadFinishedSort.DownloadDesc)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new DownloadHistoryPage([], null));
        }

        public Task<OperationResult> DeleteAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                _tasks.Remove(taskId);
            }

            return Task.FromResult(OperationResult.Success());
        }

        public Task<OperationResult> DeleteHistoryAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                _history.Remove(taskId);
            }

            return Task.FromResult(OperationResult.Success());
        }

        public Task<OperationResult> ClearHistoryAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(OperationResult.Success());
        }

        public Task<IReadOnlyList<QuarantinedDownloadRecord>> GetQuarantinedRecordsAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<QuarantinedDownloadRecord>>([]);
        }
    }
}
