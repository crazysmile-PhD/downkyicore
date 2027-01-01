using System;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;
using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;
using DownKyi.Platform;

namespace DownKyi.Services.Download;

internal sealed class DownloadCompletionProjector
{
    private readonly DownloadListState _downloadLists;
    private readonly DownloadTaskProjectionStore _projectionStore;
    private readonly IUiDispatcher _uiDispatcher;

    public DownloadCompletionProjector(
        DownloadListState downloadLists,
        DownloadTaskProjectionStore projectionStore,
        IUiDispatcher uiDispatcher)
    {
        _downloadLists = downloadLists ?? throw new ArgumentNullException(nameof(downloadLists));
        _projectionStore = projectionStore
            ?? throw new ArgumentNullException(nameof(projectionStore));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
    }

    public Task ProjectAsync(
        DownloadExecutionContext context,
        DownloadTask completedTask)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(completedTask);
        return _uiDispatcher.InvokeAsync(() =>
        {
            if (!_downloadLists.TryCountUnloadedCompletion())
            {
                _downloadLists.AddDownloaded(DownloadTaskProjectionMapper.ToDownloadedItem(
                    DownloadHistoryRecord.FromCompletedTask(completedTask)));
            }
            if (_projectionStore.TryRemoveDownloadingProjection(context.TaskId, out var downloadingItem))
            {
                _downloadLists.RemoveDownloading(downloadingItem);
            }
        });
    }
}
