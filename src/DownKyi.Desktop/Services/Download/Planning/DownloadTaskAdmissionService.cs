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
    IReadOnlySet<string> ActiveDuplicateIds,
    IReadOnlySet<string> CompletedDuplicateIds);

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
        DownloadingItem item,
        CancellationToken cancellationToken,
        bool redownloadCompleted = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _admissionGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            var key = DuplicateKey.From(item.DownloadBase.Cid, item.DownloadBase.NeedDownloadContent);
            var requestedClaims = DownloadActionClaims.From(
                item.DownloadBase.NeedDownloadContent,
                includesNfo: item.Metadata != null);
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
                if (_uiDispatcher == null) _downloadLists.AddDownloading(item);
                else presentation = _uiDispatcher.InvokeAsync(() =>
                {
                    // A fast worker can finish before the UI processes this addition.
                    if (!_disposed && _projections.TryGetSnapshot(taskId, out _))
                    {
                        _downloadLists.AddDownloading(item);
                    }
                });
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
        DuplicateKey key, DownloadingItem item, DownloadActionClaims claims, bool redownloadCompleted,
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

    private async Task<bool> IsDuplicateAsync(
        DuplicateKey key,
        bool redownloadCompleted,
        CancellationToken cancellationToken)
    {
        var active = await _tasks.GetUnfinishedByCidAsync(key.Cid, cancellationToken).ConfigureAwait(false);
        if (active.Any(task => DuplicateKey.From(task.Metadata.Media.Cid, task.Plan.RequestedContent) == key))
        {
            return true;
        }

        if (redownloadCompleted) return false;

        var completed = await _history.GetByCidAsync(key.Cid, cancellationToken).ConfigureAwait(false);
        return completed.Any(record => DuplicateKey.From(record.Cid, record.EffectiveRequestedContent) == key);
    }

    public async Task<DownloadDuplicateReview> ReviewDuplicatesAsync(
        IReadOnlyList<DownloadingItem> items,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var activeDuplicateIds = new HashSet<string>(StringComparer.Ordinal);
        var completedDuplicateIds = new HashSet<string>(StringComparer.Ordinal);
        var review = new DownloadDuplicateReview(activeDuplicateIds, completedDuplicateIds);
        if (items.Count == 0) return review;

        var pending = new Dictionary<DuplicateKey, string>(items.Count);
        var cids = new HashSet<long>();
        foreach (var item in items)
        {
            var download = item.DownloadBase;
            var key = DuplicateKey.From(download.Cid, download.NeedDownloadContent);
            if (pending.TryAdd(key, download.Id)) cids.Add(key.Cid);
            else activeDuplicateIds.Add(download.Id);
        }

        var active = await _tasks.GetUnfinishedByCidsAsync(cids, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var task in active)
        {
            var key = DuplicateKey.From(task.Metadata.Media.Cid, task.Plan.RequestedContent);
            if (pending.Remove(key, out var id)) activeDuplicateIds.Add(id);
        }

        if (pending.Count == 0) return review;

        if (active.Count > 0) cids = pending.Keys.Select(key => key.Cid).ToHashSet();
        var completed = await _history.GetByCidsAsync(cids, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var record in completed)
        {
            var key = DuplicateKey.From(record.Cid, record.EffectiveRequestedContent);
            if (pending.Remove(key, out var id)) completedDuplicateIds.Add(id);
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

    private readonly record struct DuplicateKey(
        long Cid,
        bool Audio,
        bool Video,
        bool Danmaku,
        bool Subtitle,
        bool Cover)
    {
        public static DuplicateKey From(long cid, DownloadContentSelection content)
        {
            return new DuplicateKey(
                cid,
                content.Audio,
                content.Video,
                content.Danmaku,
                content.Subtitle,
                content.Cover);
        }
    }
}
