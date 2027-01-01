using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Services.Download;
using DownKyi.ViewModels.DownloadManager;

namespace DownKyi.Tests;

internal static class DownloadExecutionContextTestFactory
{
    public static Task AddDownloadingAsync(
        this DownloadTaskProjectionStore store,
        DownloadingItem item,
        CancellationToken cancellationToken = default) =>
        AddDownloadingAsync(store, item, null, cancellationToken);

    public static async Task AddDownloadingAsync(
        this DownloadTaskProjectionStore store,
        DownloadingItem item,
        DownloadNfoRequest? nfoRequest,
        CancellationToken cancellationToken)
    {
        var draft = new DownloadTaskDraft(item.DownloadBase, item.Downloading.PlayStreamType) { NfoRequest = nfoRequest };
        await store.AddDownloadingAsync(draft, cancellationToken).ConfigureAwait(true);
        store.TryAttachDownloadingProjection(new DownloadTaskId(item.DownloadBase.Id), item);
    }

    public static DownloadExecutionContext Create(
        DownloadingItem downloading,
        ApplicationSettings settings) => Create(
            downloading,
            settings,
            resolvedPlayUrl: null);

    public static DownloadExecutionContext Create(
        DownloadingItem downloading,
        ApplicationSettings settings,
        PlayUrl? resolvedPlayUrl,
        DownloadNfoRequest? nfoRequest = null)
    {
        ArgumentNullException.ThrowIfNull(downloading);
        ArgumentNullException.ThrowIfNull(settings);
        var draft = new DownloadTaskDraft(downloading.DownloadBase, downloading.Downloading.PlayStreamType)
        {
            NfoRequest = nfoRequest
        };
        var task = draft.CreateTask(DateTimeOffset.UnixEpoch);
        var context = new DownloadExecutionContext(
            task.Id,
            DownloadExecutionContextFactory.CreateInput(task, settings),
            static (_, token) => token.ThrowIfCancellationRequested());
        context.PlayUrl = resolvedPlayUrl;
        return context;
    }
}
