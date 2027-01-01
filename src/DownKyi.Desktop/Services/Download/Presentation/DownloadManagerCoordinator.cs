using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Downloads;
using DownKyi.Application.Lifetime;
using DownKyi.Application.Settings;
using DownKyi.Domain.Downloads;
using DownKyi.Platform;
using DownKyi.ViewModels;
using DownKyi.ViewModels.DownloadManager;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Services.Download;

internal enum DownloadArtifactOpenResult
{
    Opened,
    NoPublishedArtifactRecord,
    NotFound,
    OpenFailed
}

internal interface IDownloadManagerCoordinator : IDownloadSchedulerControl
{
    Task ToggleAsync(DownloadingItem item, CancellationToken cancellationToken = default);

    Task DeleteAsync(DownloadingItem item, CancellationToken cancellationToken = default);

    Task DeleteAllAsync(
        IEnumerable<DownloadingItem> items,
        CancellationToken cancellationToken = default);

    Task ClearDownloadedAsync(CancellationToken cancellationToken = default);

    Task LoadDownloadedCountAsync();

    Task LoadDownloadedHistoryAsync();

    Task LoadMoreDownloadedHistoryAsync();

    Task RemoveDownloadedAsync(DownloadedItem item, CancellationToken cancellationToken = default);

    Task<DownloadArtifactOpenResult> OpenVideoAsync(
        DownloadedItem item,
        CancellationToken cancellationToken = default);

    Task<DownloadArtifactOpenResult> OpenFolderAsync(
        DownloadedItem item,
        CancellationToken cancellationToken = default);
}

internal sealed class DownloadManagerCoordinator : IDownloadManagerCoordinator, IDisposable, IAsyncDisposable
{
    private readonly ApplicationCancellation _applicationCancellation;
    private readonly DownloadTaskProjectionStore _storage;
    private readonly DownloadTaskStateWriter _stateWriter;
    private readonly IDownloadTaskQueue _taskQueue;
    private readonly DownloadCommittedTaskDispatcher _committedTaskDispatcher;
    private readonly IDownloadSchedulerControl _schedulerControl;
    private readonly IDownloadRuntimeAvailability _runtimeAvailability;
    private readonly DownloadTaskFileService _fileService;
    private readonly DownloadListState _downloadLists;
    private readonly IPlatformLauncher _platformLauncher;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ILogger<DownloadManagerCoordinator> _logger;
    private readonly object _downloadedHistoryLoadGate = new();
    private HistoryRead? _downloadedHistoryRead;
    private DownloadHistoryCursor? _historyCursor;
    private DownloadFinishedSort? _loadedHistorySort;
    private long _historyGeneration;
    private long _historyReadVersion;
    private long _appliedHistoryReadVersion;
    private int _disposed;

    public DownloadManagerCoordinator(
        ApplicationCancellation applicationCancellation,
        DownloadTaskProjectionStore storage,
        DownloadTaskStateWriter stateWriter,
        IDownloadTaskQueue taskQueue,
        DownloadCommittedTaskDispatcher committedTaskDispatcher,
        IDownloadSchedulerControl schedulerControl,
        IDownloadRuntimeAvailability runtimeAvailability,
        DownloadTaskFileService fileService,
        DownloadListState downloadLists,
        IPlatformLauncher platformLauncher,
        IUiDispatcher uiDispatcher,
        ILogger<DownloadManagerCoordinator>? logger = null)
    {
        _applicationCancellation = applicationCancellation
            ?? throw new ArgumentNullException(nameof(applicationCancellation));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _stateWriter = stateWriter ?? throw new ArgumentNullException(nameof(stateWriter));
        _taskQueue = taskQueue ?? throw new ArgumentNullException(nameof(taskQueue));
        _committedTaskDispatcher = committedTaskDispatcher
            ?? throw new ArgumentNullException(nameof(committedTaskDispatcher));
        _schedulerControl = schedulerControl
            ?? throw new ArgumentNullException(nameof(schedulerControl));
        _runtimeAvailability = runtimeAvailability
            ?? throw new ArgumentNullException(nameof(runtimeAvailability));
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _downloadLists = downloadLists ?? throw new ArgumentNullException(nameof(downloadLists));
        _platformLauncher = platformLauncher ?? throw new ArgumentNullException(nameof(platformLauncher));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _logger = logger ?? NullLogger<DownloadManagerCoordinator>.Instance;
    }

    public async Task PauseAllAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _schedulerControl.PauseAllAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ResumeAllAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _schedulerControl.ResumeAllAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ToggleAsync(
        DownloadingItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var action = item.ToggleAction;
        if (action == DownloadToggleAction.None) return;
        var taskId = GetTaskId(item);
        if (action == DownloadToggleAction.Pause)
        {
            await _stateWriter.PauseAsync(taskId, cancellationToken).ConfigureAwait(false);
            return;
        }

        _runtimeAvailability.EnsureAcceptingTasks();
        if (action == DownloadToggleAction.Restart)
        {
            var previous = _storage.GetRequiredSnapshot(taskId);
            var restarted = await _fileService.RestartFailedAsync(previous, cancellationToken).ConfigureAwait(false);
            var cause = previous.Failure?.Code;
            _logger.LogInformationMessage(
                $"event=download.task.restarted; task={DownloadDiagnosticLogger.ShortId(taskId.Value)}; " +
                $"attempt={DownloadDiagnosticLogger.ShortId(restarted.Output.StagingToken)}; " +
                $"previousError={(DownloadActivityPresenter.IsSafeDiagnosticCode(cause) ? cause : "unknown")}; mode=fresh");
        }
        else
        {
            // A worker may have stopped before the pause acknowledgement was persisted.
            if (_storage.GetRequiredSnapshot(taskId).Phase == DownloadPhase.Paused &&
                await _taskQueue.TryResumeAsync(taskId, cancellationToken).ConfigureAwait(false)) return;
            if (!await _stateWriter.TryQueueResumeAsync(taskId, cancellationToken).ConfigureAwait(false)) return;
        }

        await _committedTaskDispatcher.EnqueueCommittedAsync(taskId).ConfigureAwait(false);
    }

    public async Task DeleteAsync(
        DownloadingItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();

        var taskId = GetTaskId(item);
        LogCancelRequested(taskId);
        if (_storage.GetRequiredSnapshot(taskId).Phase != DownloadPhase.Canceled)
        {
            await _stateWriter.CancelAsync(taskId, cancellationToken).ConfigureAwait(true);
        }

        await _taskQueue.CancelAsync(taskId).ConfigureAwait(true);

        await DeleteCanceledAsync(item, taskId).ConfigureAwait(true);
    }

    private async Task DeleteCanceledAsync(DownloadingItem item, DownloadTaskId taskId)
    {

        var deletion = await _fileService
            .DeleteGeneratedFilesAsync(item, _storage.GetRequiredSnapshot(taskId), CancellationToken.None)
            .ConfigureAwait(true);
        if (!deletion.Succeeded)
        {
            throw new IOException("One or more generated download files could not be deleted.");
        }

        await _stateWriter.DeleteAsync(taskId, CancellationToken.None).ConfigureAwait(true);
        _downloadLists.RemoveDownloading(item);
    }

    public async Task DeleteAllAsync(
        IEnumerable<DownloadingItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var prepared = new List<(DownloadingItem Item, DownloadTaskId TaskId)>();
        var failures = new List<Exception>();
        foreach (var item in items.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var taskId = GetTaskId(item);
            try
            {
                if (_storage.GetRequiredSnapshot(taskId).Phase != DownloadPhase.Canceled)
                {
                    LogCancelRequested(taskId);
                    await _stateWriter.CancelAsync(taskId, cancellationToken).ConfigureAwait(true);
                }

                prepared.Add((item, taskId));
            }
            catch (Exception exception) when (IsDeleteFailure(exception))
            {
                failures.Add(exception);
            }
        }

        var pending = prepared.Select(async deletion =>
        {
            await _taskQueue.CancelAsync(deletion.TaskId).ConfigureAwait(false);
            return deletion;
        }).ToArray();
        await foreach (var completed in Task.WhenEach(pending).ConfigureAwait(true))
        {
            try
            {
                var (item, taskId) = await completed.ConfigureAwait(true);
                await DeleteCanceledAsync(item, taskId).ConfigureAwait(true);
            }
            catch (Exception exception) when (IsDeleteFailure(exception))
            {
                failures.Add(exception);
            }
        }

        if (failures.Count > 0)
        {
            throw new IOException(
                $"{failures.Count} download task(s) could not be deleted.",
                failures.Count == 1 ? failures[0] : new AggregateException(failures));
        }
    }

    private void LogCancelRequested(DownloadTaskId taskId) =>
        _logger.LogInformationMessage(
            $"event=download.task.cancel_requested; task={DownloadDiagnosticLogger.ShortId(taskId.Value)}; reason=user_delete");

    private static bool IsDeleteFailure(Exception exception) =>
        exception is InvalidOperationException or IOException or TimeoutException;

    public Task ClearDownloadedAsync(CancellationToken cancellationToken = default) =>
        _storage.ApplyHistoryMutationAsync(async () =>
        {
            await _storage.ClearDownloadedAsync(cancellationToken).ConfigureAwait(true);
            lock (_downloadedHistoryLoadGate)
            {
                _historyGeneration++;
                _historyCursor = null;
                _loadedHistorySort = _downloadLists.FinishedSort;
            }
            await _uiDispatcher.InvokeAsync(_downloadLists.ClearDownloaded).ConfigureAwait(true);
        }, cancellationToken);

    public async Task LoadDownloadedCountAsync()
    {
        var token = _applicationCancellation.ShutdownToken;
        if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !_downloadLists.NeedsHistoryPreview) return;
        try
        {
            await _storage.ApplyHistoryMutationAsync(async () =>
            {
                if (!_downloadLists.NeedsHistoryPreview) return;
                var count = await _storage.GetHistoryPreviewCountAsync(DownloadListState.HistoryPageSize + 1, token)
                    .ConfigureAwait(false);
                await _uiDispatcher.InvokeAsync(() =>
                {
                    if (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                        _downloadLists.SetHistoryPreview(count);
                }).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
    }

    public Task LoadDownloadedHistoryAsync() => LoadDownloadedPageAsync(loadMore: false);

    public Task LoadMoreDownloadedHistoryAsync() => LoadDownloadedPageAsync(loadMore: true);

    private async Task LoadDownloadedPageAsync(bool loadMore, long? continueAfterVersion = null)
    {
        var cancellationToken = _applicationCancellation.ShutdownToken;
        if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

        IReadOnlySet<string> precedingIds = new HashSet<string>(StringComparer.Ordinal);
        if (_downloadLists.IsDownloadedHistoryLoaded && _loadedHistorySort != _downloadLists.FinishedSort)
        {
            await _uiDispatcher.InvokeAsync(() => precedingIds = _downloadLists.CaptureDownloadedIds())
                .ConfigureAwait(false);
        }

        HistoryRead read;
        lock (_downloadedHistoryLoadGate)
        {
            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
            if (continueAfterVersion.HasValue && (continueAfterVersion != _appliedHistoryReadVersion ||
                _loadedHistorySort != _downloadLists.FinishedSort || _historyCursor == null)) return;
            if (_downloadedHistoryRead != null)
            {
                read = _downloadedHistoryRead;
            }
            else
            {
                var sort = _downloadLists.FinishedSort;
                var reset = !_downloadLists.IsDownloadedHistoryLoaded || _loadedHistorySort != sort;
                if (!reset && (!loadMore || _historyCursor == null)) return;
                read = new HistoryRead(
                    _downloadLists.UnloadedCompletions,
                    _storage.GetDownloadedPageAsync(reset ? null : _historyCursor, DownloadListState.HistoryPageSize, sort, cancellationToken),
                    _historyGeneration, ++_historyReadVersion, sort, reset, precedingIds);
                _downloadedHistoryRead = read;
            }
        }

        var advancePastDuplicates = false;
        try
        {
            var page = await read.Task.ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
            await _uiDispatcher.InvokeAsync(() =>
            {
                advancePastDuplicates = ApplyHistoryPage(read, page, cancellationToken);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            lock (_downloadedHistoryLoadGate)
            {
                if (ReferenceEquals(_downloadedHistoryRead, read)) _downloadedHistoryRead = null;
            }
        }

        if (_loadedHistorySort != _downloadLists.FinishedSort)
            await LoadDownloadedPageAsync(loadMore: false).ConfigureAwait(false);
        else if (advancePastDuplicates)
            await LoadDownloadedPageAsync(loadMore: true, continueAfterVersion: read.Version).ConfigureAwait(false);
    }

    private bool ApplyHistoryPage(HistoryRead read, DownloadHistoryPage page, CancellationToken cancellationToken)
    {
        var advancePastDuplicates = false;
        lock (_downloadedHistoryLoadGate)
        {
            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0
                || read.Generation != _historyGeneration || read.Sort != _downloadLists.FinishedSort
                || read.Version <= _appliedHistoryReadVersion
                || read.UnloadedCompletions != _downloadLists.UnloadedCompletions) return false;
            var items = page.Items.Select(DownloadTaskProjectionMapper.ToDownloadedItem).ToArray();
            _appliedHistoryReadVersion = read.Version;
            if (read.Reset) _downloadLists.ReplaceDownloadedHistoryPage(items, read.PrecedingIds);
            else
            {
                var count = _downloadLists.Downloaded.Count;
                _downloadLists.AppendDownloadedHistoryPage(items);
                advancePastDuplicates = _downloadLists.Downloaded.Count == count &&
                    page.NextCursor != null && page.NextCursor != _historyCursor;
            }
            _historyCursor = page.NextCursor;
            _loadedHistorySort = read.Sort;
            _downloadLists.HasMoreDownloadedHistory = page.NextCursor != null;
        }
        return advancePastDuplicates;
    }

    public async Task RemoveDownloadedAsync(
        DownloadedItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await _storage.RemoveDownloadedAsync(item, cancellationToken).ConfigureAwait(true);
        await _uiDispatcher.InvokeAsync(() => _downloadLists.RemoveDownloaded(item)).ConfigureAwait(true);
    }

    public async Task<DownloadArtifactOpenResult> OpenVideoAsync(
        DownloadedItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (item.DownloadBase == null)
        {
            return DownloadArtifactOpenResult.NotFound;
        }

        var artifacts = item.HistoryRecord.PublishedArtifacts;
        if (artifacts.Count == 0)
        {
            return DownloadArtifactOpenResult.NoPublishedArtifactRecord;
        }

        var path = artifacts.TryGetValue(DownloadArtifactIdentity.InteractivePackageKey, out var package)
            ? Path.Combine(package, "index.html")
            : artifacts.GetValueOrDefault("media");
        return path != null && File.Exists(path)
            ? await _platformLauncher.OpenFileAsync(path, cancellationToken).ConfigureAwait(true)
                ? DownloadArtifactOpenResult.Opened : DownloadArtifactOpenResult.OpenFailed
            : DownloadArtifactOpenResult.NotFound;
    }

    public async Task<DownloadArtifactOpenResult> OpenFolderAsync(
        DownloadedItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (item.DownloadBase == null)
        {
            return DownloadArtifactOpenResult.NotFound;
        }

        var artifacts = item.HistoryRecord.PublishedArtifacts;
        if (artifacts.Count == 0)
        {
            return DownloadArtifactOpenResult.NoPublishedArtifactRecord;
        }

        foreach (var candidate in artifacts.Values)
        {
            if (Directory.Exists(candidate))
            {
                return await _platformLauncher.OpenFolderAsync(candidate, cancellationToken).ConfigureAwait(true)
                    ? DownloadArtifactOpenResult.Opened
                    : DownloadArtifactOpenResult.OpenFailed;
            }
            if (!File.Exists(candidate))
            {
                continue;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(candidate));
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            return await _platformLauncher.OpenFolderAsync(directory, cancellationToken)
                .ConfigureAwait(true)
                ? DownloadArtifactOpenResult.Opened
                : DownloadArtifactOpenResult.OpenFailed;
        }

        return DownloadArtifactOpenResult.NotFound;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        Task? historyLoadTask;
        lock (_downloadedHistoryLoadGate)
        {
            historyLoadTask = _downloadedHistoryRead?.Task;
        }

        try
        {
            if (historyLoadTask != null)
            {
                await historyLoadTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_applicationCancellation.ShutdownToken.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            GC.SuppressFinalize(this);
        }
    }

    private static DownloadTaskId GetTaskId(DownloadingItem item)
    {
        return new DownloadTaskId(item.DownloadBase.Id);
    }

    private sealed record HistoryRead(long UnloadedCompletions, Task<DownloadHistoryPage> Task, long Generation, long Version,
        DownloadFinishedSort Sort, bool Reset, IReadOnlySet<string> PrecedingIds);
}
