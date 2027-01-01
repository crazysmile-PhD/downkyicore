using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Downloads;
using DownKyi.Application.Lifetime;
using DownKyi.Domain.Downloads;
using DownKyi.Platform;
using DownKyi.ViewModels.DownloadManager;

namespace DownKyi.Services.Download;

internal sealed record DownloadDuplicateReview(
    IReadOnlySet<int> ActiveDuplicateIndices,
    IReadOnlySet<int> CompletedDuplicateIndices)
{
    internal Dictionary<DownloadDuplicateKey, DownloadTaskId?> ActiveIds { get; } = new();
}

internal sealed class DownloadTaskAdmissionService : IDisposable
{
    private readonly DownloadListState _downloadLists;
    private readonly IDownloadOutputReservationService _outputReservations;
    private readonly IDownloadTaskLookup _tasks;
    private readonly IDownloadHistoryService _history;
    private readonly DownloadTaskProjectionStore _projections;
    private readonly DownloadCommittedTaskDispatcher _committedTaskDispatcher;
    private readonly IDownloadRuntimeAvailability _runtimeAvailability;
    private readonly IPhysicalOutputPathResolver _physicalOutputPathResolver;
    private readonly IUiDispatcher? _uiDispatcher;
    private readonly AsyncOperationGate _admissionGate = new(new SemaphoreSlim(1, 1));
    private volatile bool _disposed;

    public DownloadTaskAdmissionService(
        DownloadListState downloadLists,
        IDownloadOutputReservationService outputReservations,
        IDownloadTaskLookup tasks,
        IDownloadHistoryService history,
        DownloadTaskProjectionStore projections,
        DownloadCommittedTaskDispatcher committedTaskDispatcher,
        IDownloadRuntimeAvailability runtimeAvailability,
        IPhysicalOutputPathResolver physicalOutputPathResolver,
        IUiDispatcher? uiDispatcher = null)
    {
        _downloadLists = downloadLists ?? throw new ArgumentNullException(nameof(downloadLists));
        _outputReservations = outputReservations
            ?? throw new ArgumentNullException(nameof(outputReservations));
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _projections = projections ?? throw new ArgumentNullException(nameof(projections));
        _committedTaskDispatcher = committedTaskDispatcher
            ?? throw new ArgumentNullException(nameof(committedTaskDispatcher));
        _runtimeAvailability = runtimeAvailability
            ?? throw new ArgumentNullException(nameof(runtimeAvailability));
        _physicalOutputPathResolver = physicalOutputPathResolver
            ?? throw new ArgumentNullException(nameof(physicalOutputPathResolver));
        _uiDispatcher = uiDispatcher;
    }

    public async Task<bool> AdmitAsync(
        DownloadTaskDraft item,
        CancellationToken cancellationToken,
        bool redownloadCompleted = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _admissionGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            var key = DownloadDuplicateKey.From(item.DownloadBase.Cid, item.DownloadBase.NeedDownloadContent);
            var requestedClaims = DownloadActionClaims.From(
                item.DownloadBase.NeedDownloadContent,
                includesNfo: item.NfoRequest != null);
            var admittedBasePath = await ResolveNewTaskAsync(
                key, item, requestedClaims, redownloadCompleted, cancellationToken)
                .ConfigureAwait(true);
            if (admittedBasePath == null) return false;
            item.DownloadBase.FilePath = admittedBasePath;

            var taskId = new DownloadTaskId(item.DownloadBase.Id);
            await _projections.AddDownloadingAsync(item, cancellationToken).ConfigureAwait(_uiDispatcher == null);
            var presentation = Task.CompletedTask;
            try
            {
                void ShowCommittedTask()
                {
                    if (_disposed) return;
                    var projection = new DownloadingItem { Downloading = new Models.Downloading() };
                    // A fast worker can finish before the UI processes this addition.
                    if (_projections.TryAttachDownloadingProjection(taskId, projection))
                        _downloadLists.AddDownloading(projection);
                }

                if (_uiDispatcher == null) ShowCommittedTask();
                else presentation = _uiDispatcher.InvokeAsync(ShowCommittedTask);
            }
            finally
            {
                // Dispatch even if posting to the UI failed synchronously.
                var dispatch = _committedTaskDispatcher.EnqueueCommittedAsync(taskId);
                await Task.WhenAll(dispatch, presentation).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    private async Task<string?> ResolveNewTaskAsync(
        DownloadDuplicateKey key, DownloadTaskDraft item, DownloadActionClaims claims, bool redownloadCompleted,
        CancellationToken cancellationToken)
    {
        if (await IsDuplicateAsync(key, redownloadCompleted, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        _runtimeAvailability.EnsureAcceptingTasks();
        var download = item.DownloadBase;
        var physicalPath = _physicalOutputPathResolver.ResolvePhysicalBasePath(download.FilePath);
        var mediaExtension = DownloadOutputLayout.GetMediaExtension(key.Video, download.AudioCodec.Id);
        return await DownloadOutputPathResolver.ResolveAdmissionCollisionAsync(
            physicalPath,
            (candidate, token) => _outputReservations.HasOutputClaimConflictAsync(
                candidate, key.Cid, claims, DownloadOutputPathKey.UsesCaseInsensitiveComparison, token),
            token => _outputReservations.GetActiveOutputReservationKeysAsync(
                DownloadOutputPathKey.UsesCaseInsensitiveComparison, token),
            cancellationToken,
            claims,
            mediaExtension: mediaExtension).ConfigureAwait(false);
    }

    public Task<bool> IsBatchDuplicateAsync(
        DownloadDuplicateKey key,
        DownloadTaskId? activeId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (activeId != null &&
            _projections.TryGetSnapshot(activeId, out var task) &&
            task.Phase is not (DownloadPhase.Completed or DownloadPhase.Deleted) &&
            DownloadDuplicateKey.From(task.Metadata.Media.Cid, task.Plan.RequestedContent) == key)
        {
            return Task.FromResult(true);
        }

        return IsDuplicateAsync(key, redownloadCompleted: false, cancellationToken);
    }

    private async Task<bool> IsDuplicateAsync(
        DownloadDuplicateKey key,
        bool redownloadCompleted,
        CancellationToken cancellationToken)
    {
        long[] cids = [key.Cid];
        var active = await _tasks.GetActiveKeysAsync(cids, cancellationToken).ConfigureAwait(false);
        foreach (var entry in active)
        {
            if (entry.Key == key) return true;
        }
        if (redownloadCompleted) return false;

        var completed = await _history.GetCompletedKeysAsync(cids, cancellationToken).ConfigureAwait(false);
        return completed.Contains(key);
    }

    public async Task<DownloadDuplicateReview> ReviewDuplicatesAsync(
        IReadOnlyList<DownloadDuplicateKey> items,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var activeDuplicateIndices = new HashSet<int>();
        var completedDuplicateIndices = new HashSet<int>();
        var review = new DownloadDuplicateReview(activeDuplicateIndices, completedDuplicateIndices);
        if (items.Count == 0) return review;

        var pending = new Dictionary<DownloadDuplicateKey, int>(items.Count);
        var cids = new HashSet<long>();
        for (var id = 0; id < items.Count; id++)
        {
            var key = items[id];
            if (pending.TryAdd(key, id)) cids.Add(key.Cid);
            else
            {
                activeDuplicateIndices.Add(id);
                review.ActiveIds.TryAdd(key, null);
            }
        }

        var active = await _tasks.GetActiveKeysAsync(cids, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var (key, taskId) in active)
        {
            if (!pending.Remove(key, out var id)) continue;
            activeDuplicateIndices.Add(id);
            review.ActiveIds[key] = taskId;
        }

        if (pending.Count == 0) return review;

        if (active.Count > 0) cids = pending.Keys.Select(key => key.Cid).ToHashSet();
        var completed = await _history.GetCompletedKeysAsync(cids, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var key in completed)
        {
            if (pending.Remove(key, out var id)) completedDuplicateIndices.Add(id);
        }

        return review;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _admissionGate.Dispose();
        GC.SuppressFinalize(this);
    }
}
