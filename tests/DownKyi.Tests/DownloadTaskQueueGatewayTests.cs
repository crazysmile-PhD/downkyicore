using DownKyi.Domain.Downloads;
using DownKyi.Services.Download;

namespace DownKyi.Tests;

public sealed class DownloadTaskQueueGatewayTests
{
    [Fact]
    public async Task DirectResumeIsOfferedOnlyToAReadyRuntime()
    {
        var gateway = new DownloadTaskQueueGateway();
        using var runtime = new RecordingRuntime();
        var id = new DownloadTaskId("resume");
        var token = TestContext.Current.CancellationToken;
        Assert.False(await gateway.TryResumeAsync(id, token));
        await gateway.AttachAsync(runtime, token);
        Assert.False(await gateway.TryResumeAsync(id, token));
        await gateway.MarkReadyAsync(runtime, token);
        Assert.True(await gateway.TryResumeAsync(id, token));
        gateway.Detach(runtime);
        Assert.False(await gateway.TryResumeAsync(id, token));
        gateway.MarkFaulted(new InvalidOperationException("Startup failed."));
        await Assert.ThrowsAsync<DownloadRuntimeUnavailableException>(() => gateway.TryResumeAsync(id, token));
        Assert.Equal(id, Assert.Single(runtime.Resumed));
        Assert.Empty(runtime.Enqueued);
    }

    [Fact]
    public async Task TasksAdmittedBeforeRuntimeStartAreFlushedOnceOnReady()
    {
        var gateway = new DownloadTaskQueueGateway();
        var taskId = new DownloadTaskId("early-task");
        using var runtime = new RecordingRuntime();

        await gateway.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        await gateway.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        Assert.Empty(runtime.Enqueued);

        await gateway.AttachAsync(runtime, TestContext.Current.CancellationToken);
        Assert.Empty(runtime.Enqueued);
        await gateway.MarkReadyAsync(runtime, TestContext.Current.CancellationToken);

        Assert.Equal(taskId, Assert.Single(runtime.Enqueued));
        var outcome = await gateway.WaitForStartupOutcomeAsync(
            TestContext.Current.CancellationToken);
        Assert.Equal(DownloadRuntimeStartupState.Ready, outcome.State);
        Assert.Null(outcome.Failure);
    }

    [Fact]
    public async Task FaultDuringPendingDispatchCannotBeOverwrittenByReady()
    {
        var gateway = new DownloadTaskQueueGateway();
        var failure = new InvalidOperationException("Startup failed during dispatch.");
        using var runtime = new RecordingRuntime { OnEnqueue = () => gateway.MarkFaulted(failure) };
        var token = TestContext.Current.CancellationToken;
        await gateway.EnqueueAsync(new DownloadTaskId("pending"), token);
        await gateway.AttachAsync(runtime, token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.MarkReadyAsync(runtime, token));

        Assert.Throws<DownloadRuntimeUnavailableException>(() => gateway.EnsureAcceptingTasks());
        Assert.Same(failure, (await gateway.WaitForStartupOutcomeAsync(token)).Failure);
    }

    [Fact]
    public async Task CancelBeforeRuntimeStartRemovesPendingAdmission()
    {
        var gateway = new DownloadTaskQueueGateway();
        var taskId = new DownloadTaskId("canceled-early-task");
        using var runtime = new RecordingRuntime();

        await gateway.EnqueueAsync(taskId, TestContext.Current.CancellationToken);
        Assert.False(await gateway.CancelAsync(taskId));
        await gateway.AttachAsync(runtime, TestContext.Current.CancellationToken);
        await gateway.MarkReadyAsync(runtime, TestContext.Current.CancellationToken);

        Assert.Empty(runtime.Enqueued);
    }

    [Fact]
    public async Task TerminalFailureReturnsPendingTasksAndRejectsFurtherAdmission()
    {
        var gateway = new DownloadTaskQueueGateway();
        var pendingTask = new DownloadTaskId("pending-before-failure");
        await gateway.EnqueueAsync(pendingTask, TestContext.Current.CancellationToken);

        var failure = new InvalidOperationException("Synthetic bootstrap failure.");
        var returned = gateway.MarkFaulted(failure);

        Assert.Equal(pendingTask, Assert.Single(returned));
        Assert.Throws<DownloadRuntimeUnavailableException>(() => gateway.EnsureAcceptingTasks());
        await Assert.ThrowsAsync<DownloadRuntimeUnavailableException>(() => gateway.EnqueueAsync(
            new DownloadTaskId("after-failure"),
            TestContext.Current.CancellationToken));
        var outcome = await gateway.WaitForStartupOutcomeAsync(
            TestContext.Current.CancellationToken);
        Assert.Equal(DownloadRuntimeStartupState.Faulted, outcome.State);
        Assert.Same(failure, outcome.Failure);
    }

    [Fact]
    public async Task SchedulerIntentsAreForwardedToReadyRuntime()
    {
        var gateway = new DownloadTaskQueueGateway();
        using var runtime = new RecordingRuntime();
        await gateway.AttachAsync(runtime, TestContext.Current.CancellationToken);
        await gateway.MarkReadyAsync(runtime, TestContext.Current.CancellationToken);

        await gateway.PauseAllAsync(TestContext.Current.CancellationToken);
        await gateway.ResumeAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, runtime.PauseCount);
        Assert.Equal(1, runtime.ResumeCount);
    }

    private sealed class RecordingRuntime : IDownloadRuntime
    {
        public Action? OnEnqueue { get; init; }

        public List<DownloadTaskId> Enqueued { get; } = [];

        public List<DownloadTaskId> Resumed { get; } = [];

        public Task<bool> TryResumeAsync(DownloadTaskId taskId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Resumed.Add(taskId);
            return Task.FromResult(true);
        }

        public int PauseCount { get; private set; }

        public int ResumeCount { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task EnqueueAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Enqueued.Add(taskId);
            OnEnqueue?.Invoke();
            return Task.CompletedTask;
        }

        public Task<bool> CancelAsync(DownloadTaskId taskId)
        {
            return Task.FromResult(false);
        }

        public Task PauseAllAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PauseCount++;
            return Task.CompletedTask;
        }

        public Task ResumeAllAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResumeCount++;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
