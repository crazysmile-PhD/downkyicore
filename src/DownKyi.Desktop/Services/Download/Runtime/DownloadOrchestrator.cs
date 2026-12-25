using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Downloads;
using DownKyi.Application.Lifetime;
using DownKyi.Domain.Downloads;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadOrchestrator : IDownloadRuntime
{
    internal static readonly TimeSpan WorkerShutdownTimeout = TimeSpan.FromSeconds(4);
    private readonly IDownloadTaskExecutor _executor;
    private readonly DownloadTaskStateWriter _stateWriter;
    private readonly IDownloadTaskSchedulerService _tasks;
    private readonly int _workerCount;
    private readonly ILogger<DownloadOrchestrator> _logger;
    private readonly HashSet<DownloadTaskId> _scheduledTasks = [];
    private ResumeRequest? _pendingResume;
    private readonly Dictionary<DownloadTaskId, ActiveDownloadExecution> _activeExecutions = [];
    private readonly Lock _schedulerSync = new();
    private readonly AsyncOperationGate _schedulerIntentGate = new(new SemaphoreSlim(1, 1));
    private readonly Dictionary<DownloadTaskId, Task?> _pauseOwnedTasks = [];
    private readonly Queue<DownloadTaskId> _resumePriority = [];
    private Channel<DownloadTaskId>? _admissionQueue;
    private Channel<DownloadTaskId>? _downloadQueue;
    private Task _admissionWorker = Task.CompletedTask;
    private Task[] _downloadWorkers = [];
    private CancellationTokenSource? _tokenSource;
    private TaskCompletionSource? _dispatchBlocked;
    private TaskCompletionSource? _intentSuperseded;
    private bool _disposed;

    public DownloadOrchestrator(
        IDownloadTaskExecutor executor,
        DownloadTaskStateWriter stateWriter,
        IDownloadTaskSchedulerService tasks,
        int workerCount,
        ILogger<DownloadOrchestrator> logger)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _stateWriter = stateWriter ?? throw new ArgumentNullException(nameof(stateWriter));
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _workerCount = Math.Max(1, workerCount);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tokenSource != null)
        {
            return Task.CompletedTask;
        }

        cancellationToken.ThrowIfCancellationRequested();
        ResetSchedulerState();
        _tokenSource = new CancellationTokenSource();
        _admissionQueue = Channel.CreateUnbounded<DownloadTaskId>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = true
        });
        _downloadQueue = Channel.CreateBounded<DownloadTaskId>(new BoundedChannelOptions(
            Math.Max(32, _workerCount * 8))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = _workerCount == 1,
            SingleWriter = false
        });
        _downloadWorkers = Enumerable.Range(0, _workerCount)
            .Select(_ => DownloadWorkerAsync(_downloadQueue.Reader, _tokenSource.Token))
            .ToArray();
        _admissionWorker = ForwardAdmissionsAsync(
            _admissionQueue.Reader,
            _downloadQueue.Writer,
            _tokenSource.Token);
        return Task.CompletedTask;
    }

    public Task EnqueueAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_schedulerSync)
        {
            Schedule(taskId);
            _pauseOwnedTasks.Remove(taskId);
        }

        return Task.CompletedTask;
    }

    private void Schedule(DownloadTaskId taskId, bool prioritizeResume = false)
    {
        var queue = _admissionQueue
            ?? throw new InvalidOperationException("The download runtime has not started.");
        if (_activeExecutions.TryGetValue(taskId, out var execution))
        {
            execution.RequeueRequested = true;
            return;
        }

        if (!_scheduledTasks.Add(taskId)) return;
        if (prioritizeResume && _dispatchBlocked != null)
        {
            _resumePriority.Enqueue(taskId);
        }
        else if (!TryDispatch(taskId, queue.Writer))
        {
            _scheduledTasks.Remove(taskId);
            throw new ChannelClosedException();
        }
    }

    // Called under _schedulerSync after reserving the ID. Do not pass earlier
    // admissions, including one that is still being forwarded to the bounded queue.
    private bool TryDispatch(DownloadTaskId taskId, ChannelWriter<DownloadTaskId> admissions) =>
        (_scheduledTasks.Count == _activeExecutions.Count + 1 &&
         _downloadQueue?.Writer.TryWrite(taskId) == true) || admissions.TryWrite(taskId);

    public Task<bool> TryResumeAsync(DownloadTaskId taskId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_schedulerSync)
        {
            if (_admissionQueue == null)
            {
                throw new DownloadRuntimeUnavailableException();
            }

            if (_pendingResume?.Id == taskId)
            {
                return _pendingResume.Completion.Task.WaitAsync(cancellationToken);
            }
            if (_activeExecutions.TryGetValue(taskId, out var current) && current.ResumeOutcome is { IsCompleted: false } outcome)
            {
                return outcome.WaitAsync(cancellationToken);
            }

            // Only offer an uncommitted resume when every earlier ID has a worker.
            if (_dispatchBlocked != null || _scheduledTasks.Count >= _workerCount ||
                _scheduledTasks.Count != _activeExecutions.Count || !_scheduledTasks.Add(taskId))
            {
                return Task.FromResult(false);
            }

            var request = new ResumeRequest(taskId, cancellationToken);
            if (!TryDispatch(taskId, _admissionQueue.Writer))
            {
                _scheduledTasks.Remove(taskId);
                throw new DownloadRuntimeUnavailableException();
            }

            _pendingResume = request;
            return AwaitResumeAsync(request);
        }
    }

    private async Task<bool> AwaitResumeAsync(ResumeRequest request)
    {
        // Once claimed, the worker owns cancellation and reports the actual commit outcome.
        using var registration = request.Caller.Register(() =>
        {
            lock (_schedulerSync)
            {
                if (!ReferenceEquals(_pendingResume, request)) return;
                _pendingResume = null;
                request.Completion.TrySetCanceled(request.Caller);
            }
        });
        return await request.Completion.Task.ConfigureAwait(false);
    }

    public async Task<bool> CancelAsync(DownloadTaskId taskId)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ActiveDownloadExecution? execution;
        lock (_schedulerSync)
        {
            _pauseOwnedTasks.Remove(taskId);
            if (_pendingResume?.Id == taskId)
            {
                _pendingResume.Completion.TrySetCanceled();
                _pendingResume = null;
                return true;
            }

            if (!_activeExecutions.TryGetValue(taskId, out execution))
            {
                return false;
            }
        }

        await CancelAndWaitForCompletionAsync(execution)
            .WaitAsync(WorkerShutdownTimeout, CancellationToken.None)
            .ConfigureAwait(false);
        return true;
    }

    public Task PauseAllAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var (superseded, executions) = BeginPauseIntent();
        return ApplyPauseIntentAsync(superseded, executions, cancellationToken);
    }

    public Task ResumeAllAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        Task superseded;
        lock (_schedulerSync)
        {
            superseded = ReplaceIntent();
        }

        return ApplyResumeIntentAsync(superseded, cancellationToken);
    }

    private (Task Superseded, KeyValuePair<DownloadTaskId, ActiveDownloadExecution>[] ActiveExecutions)
        BeginPauseIntent()
    {
        lock (_schedulerSync)
        {
            var superseded = ReplaceIntent();
            _dispatchBlocked ??= CreateSignal();
            _pendingResume?.Completion.TrySetResult(false);
            _pendingResume = null;
            return (superseded, _activeExecutions.ToArray());
        }
    }

    private Task ReplaceIntent()
    {
        if (_tokenSource == null)
        {
            throw new InvalidOperationException("The download runtime has not started.");
        }

        _intentSuperseded?.TrySetResult();
        _intentSuperseded = CreateSignal();
        return _intentSuperseded.Task;
    }

    private async Task ApplyPauseIntentAsync(
        Task superseded,
        IReadOnlyList<KeyValuePair<DownloadTaskId, ActiveDownloadExecution>> activeExecutions,
        CancellationToken cancellationToken)
    {
        await _schedulerIntentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pausedCompletions = new List<Task>(activeExecutions.Count);
            foreach (var (taskId, execution) in activeExecutions)
            {
                if (!execution.Started.IsCompleted)
                {
                    await Task.WhenAny(execution.Started, superseded)
                        .WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (superseded.IsCompleted)
                {
                    return;
                }

                if (!await execution.Started.ConfigureAwait(false))
                {
                    continue;
                }

                var pause = await _tasks
                    .PauseAsync(taskId, cancellationToken)
                    .ConfigureAwait(false);
                if (!pause.TryGetValue(out var paused))
                {
                    if (pause.Error?.Code != "download.transition.invalid")
                    {
                        throw new InvalidOperationException(
                            "Download pause state could not be persisted.");
                    }

                    lock (_schedulerSync)
                    {
                        if (_pauseOwnedTasks.GetValueOrDefault(taskId) == execution.Completion)
                        {
                            pausedCompletions.Add(execution.Completion);
                        }
                    }

                    continue;
                }

                if (paused.Phase is not (DownloadPhase.Pausing or DownloadPhase.Paused))
                {
                    continue;
                }

                lock (_schedulerSync)
                {
                    _pauseOwnedTasks[taskId] = execution.Completion;
                }

                pausedCompletions.Add(execution.Completion);
            }

            if (pausedCompletions.Count == 0 || superseded.IsCompleted)
            {
                return;
            }

            var stopped = pausedCompletions.Count == 1 ? pausedCompletions[0] : Task.WhenAll(pausedCompletions);
            await Task.WhenAny(stopped, superseded).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _schedulerIntentGate.Release();
        }
    }

    private async Task ApplyResumeIntentAsync(
        Task superseded,
        CancellationToken cancellationToken)
    {
        await _schedulerIntentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<Exception>? failures = null;
            DownloadTaskId[] pausedTaskIds;
            lock (_schedulerSync)
            {
                pausedTaskIds = [.. _pauseOwnedTasks.Keys];
            }

            foreach (var taskId in pausedTaskIds)
            {
                Task? completion;
                lock (_schedulerSync)
                {
                    if (!_pauseOwnedTasks.TryGetValue(taskId, out completion)) continue;
                }
                if (completion is { IsCompleted: false })
                {
                    await Task.WhenAny(completion, superseded)
                        .WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (superseded.IsCompleted)
                {
                    return;
                }

                bool queued;
                try
                {
                    queued = await _stateWriter.TryQueueResumeAsync(taskId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (IsStoreFailure(exception))
                {
                    // A later retry must wake the channel, even if all workers have left the pause gate.
                    lock (_schedulerSync)
                    {
                        if (_pauseOwnedTasks.ContainsKey(taskId)) _pauseOwnedTasks[taskId] = null;
                    }
                    (failures ??= []).Add(exception);
                    continue;
                }

                lock (_schedulerSync)
                {
                    if (queued) Schedule(taskId, prioritizeResume: completion != null);
                    _pauseOwnedTasks.Remove(taskId);
                }
            }

            OpenDispatchIfCurrent(superseded);
            if (failures != null)
            {
                throw new AggregateException("Some downloads could not be resumed.", failures);
            }
        }
        finally
        {
            _schedulerIntentGate.Release();
        }
    }

    private void OpenDispatchIfCurrent(Task superseded)
    {
        lock (_schedulerSync)
        {
            if (superseded.IsCompleted)
            {
                return;
            }

            _dispatchBlocked?.TrySetResult();
            _dispatchBlocked = null;
        }
    }

    private static TaskCompletionSource CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task CancelAndWaitForCompletionAsync(
        ActiveDownloadExecution execution)
    {
        try
        {
            await execution.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            await execution.Completion.ConfigureAwait(false);
            return;
        }

        await execution.Completion.ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_tokenSource == null)
        {
            return;
        }

        lock (_schedulerSync)
        {
            _downloadQueue = null;
            _admissionQueue?.Writer.TryComplete();
            _pendingResume?.Completion.TrySetCanceled(CancellationToken.None);
            _pendingResume = null;
        }
        try
        {
            await DownloadShutdownCoordinator.StopAsync(
                _tokenSource,
                [.. _downloadWorkers, _admissionWorker],
                WorkerShutdownTimeout,
                exception => _logger.LogErrorMessage(
                    "Download workers failed during shutdown.",
                    exception),
                _executor.PersistShutdownStateAsync).ConfigureAwait(false);
        }
        finally
        {
            _tokenSource.Dispose();
            _tokenSource = null;
            _admissionQueue = null;
            _admissionWorker = Task.CompletedTask;
            _downloadWorkers = [];
            ResetSchedulerState();
        }
    }

    private static async Task ForwardAdmissionsAsync(
        ChannelReader<DownloadTaskId> admissions,
        ChannelWriter<DownloadTaskId> downloads,
        CancellationToken shutdownToken)
    {
        try
        {
            await foreach (var taskId in admissions.ReadAllAsync(shutdownToken).ConfigureAwait(false))
            {
                await downloads.WriteAsync(taskId, shutdownToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            return;
        }
    }

    private async Task DownloadWorkerAsync(
        ChannelReader<DownloadTaskId> reader,
        CancellationToken shutdownToken)
    {
        try
        {
            while (true)
            {
                var admission = await WaitForExecutionAdmissionAsync(reader, shutdownToken)
                    .ConfigureAwait(false);
                if (admission == null)
                {
                    return;
                }

                var (taskId, execution, resume) = admission.Value;
                try
                {
                    if (resume != null)
                    {
                        if (!await StartResumedAsync(resume, execution.Token).ConfigureAwait(false)) continue;
                    }
                    else if (!await _stateWriter.TryStartAsync(taskId, execution.Token).ConfigureAwait(false))
                    {
                        continue;
                    }

                    lock (_schedulerSync)
                    {
                        _pauseOwnedTasks.Remove(taskId);
                        execution.ReportStarted();
                    }
                    await _executor.ExecuteAsync(taskId, execution.Token).ConfigureAwait(false);
                }
                catch (DownloadPausedException)
                {
                    continue;
                }
                catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (execution.IsCancellationRequested)
                {
                    continue;
                }
                catch (OperationCanceledException exception)
                {
                    _logger.LogErrorMessage(
                        "Download worker observed cancellation while its owning token remained active.",
                        exception);
                    await TryMarkFailedAsync(taskId).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or InvalidOperationException or ArgumentException or FormatException
                    or NotSupportedException or TimeoutException or HttpRequestException
                    or Newtonsoft.Json.JsonException or SqliteException)
                {
                    _logger.LogErrorMessage("Download worker failed.", exception);
                    await TryMarkFailedAsync(taskId).ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        execution.ReportNotStarted();
                        var queued = await ConfirmPauseAfterWorkerStopsAsync(taskId).ConfigureAwait(false);
                        lock (_schedulerSync)
                        {
                            _activeExecutions.Remove(taskId);
                            _scheduledTasks.Remove(taskId);
                            if ((queued || execution.RequeueRequested) && _downloadQueue != null &&
                                !shutdownToken.IsCancellationRequested)
                            {
                                Schedule(taskId);
                            }
                        }

                        execution.Dispose();
                    }
                    finally
                    {
                        execution.Complete();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            return;
        }
    }

    private async Task<bool> StartResumedAsync(ResumeRequest request, CancellationToken executionToken)
    {
        try
        {
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(request.Caller, executionToken);
            await _stateWriter.ResumeAndStartAsync(request.Id, admission.Token).ConfigureAwait(false);
            request.Completion.TrySetResult(true);
            return true;
        }
        catch (OperationCanceledException exception)
        {
            request.Completion.TrySetCanceled(exception.CancellationToken);
        }
        catch (Exception exception) when (IsStoreFailure(exception) ||
            exception is ArgumentException or FormatException or NotSupportedException or TimeoutException)
        {
            request.Completion.TrySetException(exception);
        }
        catch (Exception exception)
        {
            request.Completion.TrySetException(exception);
            throw;
        }

        return false;
    }

    private async Task<(DownloadTaskId TaskId, ActiveDownloadExecution Execution, ResumeRequest? Resume)?>
        WaitForExecutionAdmissionAsync(
        ChannelReader<DownloadTaskId> reader,
        CancellationToken shutdownToken)
    {
        while (true)
        {
            Task? dispatchResumed;
            lock (_schedulerSync)
            {
                dispatchResumed = _dispatchBlocked?.Task;
                if (dispatchResumed == null &&
                    (_resumePriority.TryDequeue(out var taskId) || reader.TryRead(out taskId)))
                {
                    var execution = new ActiveDownloadExecution(shutdownToken);
                    if (_activeExecutions.TryAdd(taskId, execution))
                    {
                        var resume = _pendingResume?.Id == taskId ? _pendingResume : null;
                        if (resume != null)
                        {
                            execution.ResumeOutcome = resume.Completion.Task;
                            _pendingResume = null;
                        }
                        return (taskId, execution, resume);
                    }

                    execution.Dispose();
                    _scheduledTasks.Remove(taskId);
                    continue;
                }
            }

            if (dispatchResumed != null)
            {
                await dispatchResumed.WaitAsync(shutdownToken).ConfigureAwait(false);
                continue;
            }

            if (!await reader.WaitToReadAsync(shutdownToken).ConfigureAwait(false))
            {
                return null;
            }
        }
    }

    private static bool IsStoreFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException;

    private async Task TryMarkFailedAsync(DownloadTaskId taskId)
    {
        try
        {
            await _executor.MarkFailedAsync(taskId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            _logger.LogErrorMessage("Download failure state could not be persisted.", exception);
        }
    }

    private async Task<bool> ConfirmPauseAfterWorkerStopsAsync(DownloadTaskId taskId)
    {
        try
        {
            var phase = await _stateWriter.ConfirmPausedIfPausingAsync(taskId, CancellationToken.None)
                .ConfigureAwait(false);
            return phase == DownloadPhase.Queued;
        }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            _logger.LogErrorMessage("Download pause acknowledgement failed.", exception);
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ResetSchedulerState();
        _tokenSource?.Cancel();
        _tokenSource?.Dispose();
        _tokenSource = null;
        _schedulerIntentGate.Dispose();
    }

    private void ResetSchedulerState()
    {
        lock (_schedulerSync)
        {
            _intentSuperseded?.TrySetResult();
            _intentSuperseded = null;
            _dispatchBlocked?.TrySetResult();
            _dispatchBlocked = null;
            _pendingResume?.Completion.TrySetCanceled();
            _pendingResume = null;
            _scheduledTasks.Clear();
            _pauseOwnedTasks.Clear();
            _resumePriority.Clear();
        }
    }

    private sealed record ResumeRequest(DownloadTaskId Id, CancellationToken Caller)
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ActiveDownloadExecution : IDisposable
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ActiveDownloadExecution(CancellationToken shutdownToken)
        {
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        }

        public CancellationToken Token => _cancellation.Token;

        public bool IsCancellationRequested => _cancellation.IsCancellationRequested;

        public Task Completion => _completion.Task;

        public Task<bool> Started => _started.Task;

        public Task<bool>? ResumeOutcome { get; set; }

        public bool RequeueRequested { get; set; }

        public Task CancelAsync() => _cancellation.CancelAsync();

        public void ReportStarted() => _started.TrySetResult(true);

        public void ReportNotStarted() => _started.TrySetResult(false);

        public void Complete() => _completion.TrySetResult();

        public void Dispose() => _cancellation.Dispose();
    }
}
