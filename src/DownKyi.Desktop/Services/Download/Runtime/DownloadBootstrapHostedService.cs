using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;
using DownKyi.Platform;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadBootstrapHostedService : IHostedService, IDisposable
{
    private readonly DownloadListState _downloadLists;
    private readonly DownloadTaskProjectionStore _projectionStore;
    private readonly DownloadTaskStateWriter _stateWriter;
    private readonly IDownloadRuntimeFactory _downloadRuntimeFactory;
    private readonly DownloadTaskQueueGateway _queueGateway;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ILogger<DownloadBootstrapHostedService> _logger;
    private readonly DownloadTaskStaging? _staging;
    private readonly DownloadTaskFileService? _fileService;
    private IDownloadRuntime? _downloadRuntime;
    private bool _disposed;

    public DownloadBootstrapHostedService(
        DownloadListState downloadLists,
        DownloadTaskProjectionStore projectionStore,
        DownloadTaskStateWriter stateWriter,
        IDownloadRuntimeFactory downloadRuntimeFactory,
        DownloadTaskQueueGateway queueGateway,
        IUiDispatcher uiDispatcher,
        ILogger<DownloadBootstrapHostedService> logger,
        DownloadTaskStaging? staging = null,
        DownloadTaskFileService? fileService = null)
    {
        _downloadLists = downloadLists ?? throw new ArgumentNullException(nameof(downloadLists));
        _projectionStore = projectionStore
            ?? throw new ArgumentNullException(nameof(projectionStore));
        _stateWriter = stateWriter ?? throw new ArgumentNullException(nameof(stateWriter));
        _downloadRuntimeFactory = downloadRuntimeFactory
            ?? throw new ArgumentNullException(nameof(downloadRuntimeFactory));
        _queueGateway = queueGateway ?? throw new ArgumentNullException(nameof(queueGateway));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _staging = staging;
        _fileService = fileService;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DownloadTask> startupTasks = [];
        try
        {
            var state = await _projectionStore.GetDownloadingStateAsync(cancellationToken).ConfigureAwait(false);
            if (_fileService != null)
            {
                await _fileService.RecoverStagingCleanupAsync(cancellationToken).ConfigureAwait(false);
            }

            var blocked = new HashSet<DownloadTaskId>();
            var refreshRequired = false;
            HashSet<string>? deleted = null;
            foreach (var task in state.Tasks.Where(task =>
                         task.Transfer.HasLegacyProvenance))
            {
                blocked.Add(task.Id);
                if (IsRetiredLegacyTask(task))
                {
                    continue;
                }

                if (_fileService == null)
                {
                    refreshRequired |= !await TryMarkLegacyCleanupFailedAsync(task, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var cleanup = await _fileService
                    .DeleteLegacyStagingAsync(task, cancellationToken)
                    .ConfigureAwait(false);
                if (!cleanup.Succeeded)
                {
                    refreshRequired |= !await TryMarkLegacyCleanupFailedAsync(task, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (task.Phase == DownloadPhase.Canceled)
                {
                    await _stateWriter
                        .DeleteAsync(task.Id, cancellationToken)
                        .ConfigureAwait(false);
                    (deleted ??= new(StringComparer.Ordinal)).Add(task.Id.Value);
                }
                else
                {
                    await _stateWriter
                        .FailLegacyBackendAsync(task.Id, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (_fileService != null)
            {
                foreach (var task in state.Tasks.Where(task =>
                             task.Output.PublishingArtifact != null &&
                             !blocked.Contains(task.Id)))
                {
                    try
                    {
                        var (_, canRun) = await _fileService
                            .ReconcileAtStartupAsync(task, cancellationToken)
                            .ConfigureAwait(false);
                        if (!canRun)
                        {
                            blocked.Add(task.Id);
                            if (task.Phase is DownloadPhase.Queued or DownloadPhase.Downloading
                                or DownloadPhase.Pausing or DownloadPhase.Failed)
                            {
                                await _stateWriter.FailAsync(task.Id, new DownloadFailure(
                                        "download.publish.reconcile",
                                        "Pending publication could not be safely reconciled.", false),
                                    cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (Exception exception) when (IsRecoverableBoundaryFailure(exception))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        blocked.Add(task.Id);
                        refreshRequired = true;
                        _logger.LogErrorMessage("Pending publication recovery failed.", exception);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (refreshRequired)
            {
                state = await _projectionStore.GetDownloadingStateAsync(cancellationToken).ConfigureAwait(false);
            }

            startupTasks = state.Tasks
                .Where(task => !blocked.Contains(task.Id))
                .Select(task => task.Output.PublishingArtifact == null ? task : _projectionStore.GetRequiredSnapshot(task.Id))
                .ToArray();
            await _uiDispatcher.InvokeAsync(() =>
            {
                _downloadLists.AddDownloadingRange(deleted == null
                    ? state.Projections
                    : state.Projections.Where(item => !deleted.Contains(item.DownloadBase.Id)));
            }).ConfigureAwait(false);

            _downloadRuntime = _downloadRuntimeFactory.Create()
                ?? throw new InvalidOperationException("The download runtime factory returned no runtime.");
            await _downloadRuntime.StartAsync(cancellationToken).ConfigureAwait(false);
            await _queueGateway
                .AttachAsync(_downloadRuntime, cancellationToken)
                .ConfigureAwait(false);
            await QueueStartupTasksAsync(
                startupTasks,
                _downloadRuntime,
                cancellationToken).ConfigureAwait(false);
            await _queueGateway
                .MarkReadyAsync(_downloadRuntime, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CleanupFailedRuntimeAsync().ConfigureAwait(false);
            return;
        }
        catch (Exception exception) when (IsRecoverableBoundaryFailure(exception))
        {
            _logger.LogErrorMessage("Download bootstrap failed.", exception);
            var pendingTasks = _queueGateway.MarkFaulted(exception);
            await CleanupFailedRuntimeAsync().ConfigureAwait(false);
            var ownedTaskIds = startupTasks
                .Select(task => task.Id)
                .Concat(pendingTasks)
                .Distinct()
                .ToArray();
            await MarkOwnedTasksFailedAsync(ownedTaskIds).ConfigureAwait(false);
        }
    }

    private async Task MarkOwnedTasksFailedAsync(IReadOnlyList<DownloadTaskId> taskIds)
    {
        foreach (var taskId in taskIds)
        {
            try
            {
                await _stateWriter.FailRuntimeUnavailableIfDispatchableAsync(
                    taskId,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsRecoverableBoundaryFailure(exception))
            {
                _logger.LogErrorMessage(
                    "Owned download task could not be failed after bootstrap failure.",
                    exception);
            }
        }
    }

    private async Task<bool> TryMarkLegacyCleanupFailedAsync(
        DownloadTask task,
        CancellationToken cancellationToken)
    {
        if (task.Phase is DownloadPhase.Failed or DownloadPhase.Canceled)
        {
            return true;
        }

        try
        {
            await _stateWriter.FailAsync(
                task.Id,
                new DownloadFailure(
                    "download.transfer.legacy-cleanup-failed",
                    "The unfinished legacy download could not be removed safely.",
                    false),
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogErrorMessage("Legacy download cleanup failure could not be persisted.", exception);
            return false;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var stopTasks = new List<Task>(1);
        if (_downloadRuntime != null)
        {
            _queueGateway.Detach(_downloadRuntime);
            stopTasks.Add(_downloadRuntime.StopAsync(cancellationToken));
        }

        if (stopTasks.Count > 0)
        {
            await Task.WhenAll(stopTasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        _staging?.CleanupCurrentSession();
    }

    private async Task CleanupFailedRuntimeAsync()
    {
        var runtime = _downloadRuntime;
        if (runtime == null)
        {
            return;
        }

        _queueGateway.Detach(runtime);
        try
        {
            await runtime.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsRecoverableBoundaryFailure(exception))
        {
            _logger.LogErrorMessage("Failed download runtime cleanup also failed.", exception);
        }
        finally
        {
            runtime.Dispose();
            _downloadRuntime = null;
        }
    }

    private static bool IsRecoverableBoundaryFailure(Exception exception) =>
        exception is not OutOfMemoryException
            and not StackOverflowException
            and not AccessViolationException;

    private static bool IsRetiredLegacyTask(DownloadTask task) =>
        task.Phase == DownloadPhase.Failed &&
        task.Failure?.Code == DownloadTaskStateWriter.LegacyBackendRemovedFailureCode;

    private async Task QueueStartupTasksAsync(
        IReadOnlyList<DownloadTask> tasks,
        IDownloadRuntime runtime,
        CancellationToken cancellationToken)
    {
        foreach (var restoredTask in tasks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var taskId = restoredTask.Id;
            var task = restoredTask;
            if (task.Phase is DownloadPhase.Downloading or DownloadPhase.Pausing)
            {
                task = await _stateWriter
                    .ReconcileInterruptedAsync(
                        taskId,
                        restoredTask.Version,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (task.Phase == DownloadPhase.Queued &&
                _projectionStore.TryGetSnapshot(taskId, out var current) &&
                current.Phase == DownloadPhase.Queued)
            {
                await runtime.EnqueueAsync(taskId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_downloadRuntime != null)
        {
            _queueGateway.Detach(_downloadRuntime);
        }

        _downloadRuntime?.Dispose();
        _downloadRuntime = null;
    }
}
