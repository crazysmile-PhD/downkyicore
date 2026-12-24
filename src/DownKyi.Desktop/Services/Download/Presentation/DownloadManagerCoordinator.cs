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
using DownKyi.Models;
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

internal interface IDownloadManagerCoordinator
{
    Task PauseAllAsync(
        IEnumerable<DownloadingItem> items,
        CancellationToken cancellationToken = default);

    Task ResumeAllAsync(
        IEnumerable<DownloadingItem> items,
        CancellationToken cancellationToken = default);

    Task ToggleAsync(DownloadingItem item, CancellationToken cancellationToken = default);

    Task DeleteAsync(DownloadingItem item, CancellationToken cancellationToken = default);

    Task DeleteAllAsync(
        IEnumerable<DownloadingItem> items,
        CancellationToken cancellationToken = default);

    Task ClearDownloadedAsync(CancellationToken cancellationToken = default);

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

    public Task PauseAllAsync(
        IEnumerable<DownloadingItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _schedulerControl.PauseAllAsync(cancellationToken);
    }

    public Task ResumeAllAsync(
        IEnumerable<DownloadingItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _schedulerControl.ResumeAllAsync(cancellationToken);
    }

    public async Task ToggleAsync(
        DownloadingItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var taskId = GetTaskId(item);
        var status = item.Downloading.DownloadStatus;
        if (status is DownloadStatus.PauseStarted or DownloadStatus.Pause or DownloadStatus.DownloadFailed)
        {
            _runtimeAvailability.EnsureAcceptingTasks();
            if (status == DownloadStatus.DownloadFailed)
            {
                var previous = _storage.GetRequiredSnapshot(taskId);
                var restarted = await _fileService.RestartFailedAsync(previous, cancellationToken).ConfigureAwait(true);
                var cause = previous.Failure?.Code;
                _logger.LogInformationMessage(
                    $"event=download.task.restarted; task={DownloadDiagnosticLogger.ShortId(taskId.Value)}; " +
                    $"attempt={DownloadDiagnosticLogger.ShortId(restarted.Output.StagingToken)}; " +
                    $"previousError={(DownloadActivityPresenter.IsSafeDiagnosticCode(cause) ? cause : "unknown")}; mode=fresh");
            }
            else
            {
                await _stateWriter.ResumeAsync(taskId, cancellationToken).ConfigureAwait(true);
            }

            await _committedTaskDispatcher.EnqueueCommittedAsync(taskId).ConfigureAwait(true);
            return;
        }

        if (status is DownloadStatus.NotStarted
            or DownloadStatus.WaitForDownload
            or DownloadStatus.Downloading)
        {
            await _stateWriter.PauseAsync(taskId, cancellationToken).ConfigureAwait(true);
        }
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

        var pending = prepared
            .Select(deletion => new PendingDeletion(
                deletion.Item,
                deletion.TaskId,
                CancelRuntimeAsync(deletion.TaskId)))
            .ToList();
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending.Select(deletion => deletion.Cancellation))
                .ConfigureAwait(true);
            var deletion = pending.First(candidate => ReferenceEquals(candidate.Cancellation, completed));
            pending.Remove(deletion);
            try
            {
                await deletion.Cancellation.ConfigureAwait(true);
                await DeleteCanceledAsync(deletion.Item, deletion.TaskId).ConfigureAwait(true);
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

    private async Task CancelRuntimeAsync(DownloadTaskId taskId)
    {
        await _taskQueue.CancelAsync(taskId).ConfigureAwait(true);
    }

    private void LogCancelRequested(DownloadTaskId taskId) =>
        _logger.LogInformationMessage(
            $"event=download.task.cancel_requested; task={DownloadDiagnosticLogger.ShortId(taskId.Value)}; reason=user_delete");

    private static bool IsDeleteFailure(Exception exception) =>
        exception is InvalidOperationException or IOException or TimeoutException;

    public async Task ClearDownloadedAsync(CancellationToken cancellationToken = default)
    {
        await _storage.ClearDownloadedAsync(cancellationToken).ConfigureAwait(true);
        lock (_downloadedHistoryLoadGate)
        {
            _historyGeneration++;
            _historyCursor = null;
            _loadedHistorySort = _downloadLists.FinishedSort;
        }
        await _uiDispatcher.InvokeAsync(_downloadLists.ClearDownloaded).ConfigureAwait(true);
    }

    public Task LoadDownloadedHistoryAsync() => LoadDownloadedPageAsync(loadMore: false);

    public Task LoadMoreDownloadedHistoryAsync() => LoadDownloadedPageAsync(loadMore: true);

    private async Task LoadDownloadedPageAsync(bool loadMore)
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
                    _storage.GetDownloadedPageAsync(reset ? null : _historyCursor, 100, sort, cancellationToken),
                    _historyGeneration, ++_historyReadVersion, sort, reset, precedingIds);
                _downloadedHistoryRead = read;
            }
        }

        try
        {
            var page = await read.Task.ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
            await _uiDispatcher.InvokeAsync(() =>
            {
                lock (_downloadedHistoryLoadGate)
                {
                    if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0
                        || read.Generation != _historyGeneration || read.Sort != _downloadLists.FinishedSort
                        || read.Version <= _appliedHistoryReadVersion) return;
                    var items = page.Items.Select(DownloadTaskProjectionMapper.ToDownloadedItem).ToArray();
                    _appliedHistoryReadVersion = read.Version;
                    if (read.Reset) _downloadLists.ReplaceDownloadedHistoryPage(items, read.PrecedingIds);
                    else foreach (var item in items) _downloadLists.AddDownloaded(item);
                    _historyCursor = page.NextCursor;
                    _loadedHistorySort = read.Sort;
                    _downloadLists.HasMoreDownloadedHistory = page.NextCursor != null;
                }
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

    private sealed record PendingDeletion(
        DownloadingItem Item,
        DownloadTaskId TaskId,
        Task Cancellation);

    private sealed record HistoryRead(Task<DownloadHistoryPage> Task, long Generation, long Version,
        DownloadFinishedSort Sort, bool Reset, IReadOnlySet<string> PrecedingIds);
}
