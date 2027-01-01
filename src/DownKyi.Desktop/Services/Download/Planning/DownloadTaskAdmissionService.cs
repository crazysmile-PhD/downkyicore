using System;
using System.Collections.Generic;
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
    IReadOnlySet<int> CompletedDuplicateIndices);

internal sealed class DownloadTaskAdmissionService : IDisposable
{
    private readonly DownloadListState _downloadLists;
    private readonly IDownloadOutputReservationService _outputReservations;
    private readonly IDownloadDuplicateLookup _duplicates;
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
        IDownloadDuplicateLookup duplicates,
        DownloadTaskProjectionStore projections,
        DownloadCommittedTaskDispatcher committedTaskDispatcher,
        IDownloadRuntimeAvailability runtimeAvailability,
        IPhysicalOutputPathResolver physicalOutputPathResolver,
        IUiDispatcher? uiDispatcher = null)
    {
        _downloadLists = downloadLists ?? throw new ArgumentNullException(nameof(downloadLists));
        _outputReservations = outputReservations
            ?? throw new ArgumentNullException(nameof(outputReservations));
        _duplicates = duplicates ?? throw new ArgumentNullException(nameof(duplicates));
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

    public async ValueTask<bool> IsDuplicateAsync(
        DownloadDuplicateKey key,
        bool redownloadCompleted,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var kind = await _duplicates.FindDuplicateAsync(key, cancellationToken).ConfigureAwait(false);
        return kind == DownloadDuplicateKind.Active || (!redownloadCompleted && kind == DownloadDuplicateKind.Completed);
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
        var seen = new HashSet<DownloadDuplicateKey>(items.Count);
        for (var id = 0; id < items.Count; id++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = items[id];
            var kind = seen.Add(key)
                ? await _duplicates.FindDuplicateAsync(key, cancellationToken).ConfigureAwait(false)
                : DownloadDuplicateKind.Active;
            switch (kind)
            {
                case DownloadDuplicateKind.Active:
                    activeDuplicateIndices.Add(id);
                    break;
                case DownloadDuplicateKind.Completed:
                    completedDuplicateIndices.Add(id);
                    break;
            }
        }

        return new DownloadDuplicateReview(activeDuplicateIndices, completedDuplicateIndices);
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
