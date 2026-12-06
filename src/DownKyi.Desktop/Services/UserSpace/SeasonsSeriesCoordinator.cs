using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Downloads;
using DownKyi.Core.BiliApi.Users;
using DownKyi.Core.BiliApi.Users.Models;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Services.Download;
using DownKyi.Services.Media;

namespace DownKyi.Services.UserSpace;

internal enum SeasonsSeriesKind
{
    Season = 1,
    Series = 2
}

internal sealed record SeasonsSeriesDownloadItem(
    string Bvid,
    bool IsSelected,
    string? DisplayName = null,
    string? CollectionTitle = null);

internal sealed record SeasonsSeriesPageSnapshot(
    IReadOnlyList<SpaceSeasonsSeriesArchives> Archives,
    string Title,
    int TotalCount);

internal interface ISeasonsSeriesCoordinator
{
    Task<SeasonsSeriesPageSnapshot> LoadPageAsync(
        long mid,
        long id,
        SeasonsSeriesKind kind,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<ContentDownloadBatchResult?> AddToDownloadAsync(
        IReadOnlyList<SeasonsSeriesDownloadItem> items,
        bool onlySelected,
        CancellationToken cancellationToken,
        IProgress<ContentDownloadBatchProgress>? progress = null);

    Task<ContentDownloadBatchResult?> AddAllToDownloadAsync(
        long mid, long id, SeasonsSeriesKind kind, int pageSize, string title,
        CancellationToken cancellationToken);
}

internal sealed class SeasonsSeriesCoordinator : ISeasonsSeriesCoordinator
{
    private readonly IContentDownloadCoordinator _downloadCoordinator;
    private readonly IBilibiliApiClient _client;
    private readonly IAddToDownloadServiceFactory? _downloadFactory;
    private readonly IContentDownloadBatchProcessor? _batchProcessor;
    private readonly IDownloadBatchSubmitter? _batchSubmitter;

    public SeasonsSeriesCoordinator(
        IContentDownloadCoordinator downloadCoordinator,
        IBilibiliApiClient client,
        IAddToDownloadServiceFactory? downloadFactory = null,
        IContentDownloadBatchProcessor? batchProcessor = null,
        IDownloadBatchSubmitter? batchSubmitter = null)
    {
        _downloadCoordinator = downloadCoordinator ?? throw new ArgumentNullException(nameof(downloadCoordinator));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _downloadFactory = downloadFactory;
        _batchProcessor = batchProcessor;
        _batchSubmitter = batchSubmitter;
    }

    public async Task<SeasonsSeriesPageSnapshot> LoadPageAsync(
        long mid,
        long id,
        SeasonsSeriesKind kind,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (kind)
        {
            case SeasonsSeriesKind.Season:
                var season = await _client.GetSeasonsDetailAsync(
                    mid,
                    id,
                    page,
                    pageSize,
                    cancellationToken).ConfigureAwait(false);
                if (season == null)
                {
                    throw new InvalidOperationException("The requested Bilibili season returned no data.");
                }

                return new SeasonsSeriesPageSnapshot(
                    season.Archives,
                    season.Meta.Name,
                    season.Meta.Total);
            case SeasonsSeriesKind.Series:
                var meta = await _client.GetSeriesMetaAsync(id, cancellationToken)
                    .ConfigureAwait(false);
                if (meta == null)
                {
                    throw new InvalidOperationException("The requested Bilibili series returned no data.");
                }

                if (meta.Meta.Mid != mid || meta.Meta.SeriesId != id)
                {
                    throw new InvalidOperationException("The requested Bilibili series did not match the supplied uploader and series IDs.");
                }

                return await LoadSeriesPageAsync(mid, id, page, pageSize, meta.Meta.Name, meta.Meta.Total,
                    cancellationToken).ConfigureAwait(false);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private async Task<SeasonsSeriesPageSnapshot> LoadSeriesPageAsync(
        long mid, long id, int page, int pageSize, string title, int totalCount,
        CancellationToken cancellationToken)
    {
        var series = await _client.GetSeriesDetailAsync(mid, id, page, pageSize, cancellationToken)
            .ConfigureAwait(false);
        if (series == null)
        {
            throw new InvalidOperationException("The requested Bilibili series returned no data.");
        }

        return new SeasonsSeriesPageSnapshot(series.Archives, title, totalCount);
    }

    public Task<ContentDownloadBatchResult?> AddToDownloadAsync(
        IReadOnlyList<SeasonsSeriesDownloadItem> items,
        bool onlySelected,
        CancellationToken cancellationToken,
        IProgress<ContentDownloadBatchProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        return _downloadCoordinator.AddAsync(
            CreateDownloadItems(items),
            onlySelected,
            cancellationToken,
            progress);
    }

    public async Task<ContentDownloadBatchResult?> AddAllToDownloadAsync(
        long mid, long id, SeasonsSeriesKind kind, int pageSize, string title,
        CancellationToken cancellationToken)
    {
        var factory = _downloadFactory ?? throw new InvalidOperationException("Download preparation is unavailable.");
        var processor = _batchProcessor ?? throw new InvalidOperationException("Download preparation is unavailable.");
        var submitter = _batchSubmitter ?? throw new InvalidOperationException("Download preparation is unavailable.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        cancellationToken.ThrowIfCancellationRequested();
        var session = factory.Create(PlayStreamType.Video);
        var selected = await session.SelectDownloadAsync(cancellationToken: cancellationToken).ConfigureAwait(true);
        if (selected is not { Outcome: DownloadSelectionOutcome.Accepted, Selection: { } selection })
        {
            return null;
        }

        await submitter.SubmitAsync(string.IsNullOrWhiteSpace(title) ? $"{kind} {id}" : title,
            async (progress, batchToken) =>
            {
                var items = new List<ContentDownloadItem>();
                var discoveredCount = 0;
                var totalCount = 0;
                var invalidCount = 0;
                var seriesTitle = string.Empty;
                for (var page = 1; ; page++)
                {
                    var snapshot = kind == SeasonsSeriesKind.Series && page > 1
                        ? await LoadSeriesPageAsync(mid, id, page, pageSize, seriesTitle, totalCount, batchToken)
                            .ConfigureAwait(false)
                        : await LoadPageAsync(mid, id, kind, page, pageSize, batchToken).ConfigureAwait(false);
                    batchToken.ThrowIfCancellationRequested();
                    if (kind == SeasonsSeriesKind.Series) seriesTitle = snapshot.Title;
                    foreach (var archive in snapshot.Archives)
                    {
                        var item = ContentDownloadItem.TryCreate(archive.Bvid, true, archive.Title,
                            string.IsNullOrWhiteSpace(title) ? snapshot.Title : title);
                        if (item == null) invalidCount++;
                        else items.Add(item);
                    }

                    discoveredCount += snapshot.Archives.Count;
                    totalCount = snapshot.TotalCount;
                    progress.Report(new ContentDownloadBatchProgress(discoveredCount, Math.Max(totalCount, discoveredCount)));
                    if (snapshot.Archives.Count == 0 && discoveredCount < totalCount)
                    {
                        throw new FormatException("The collection returned an incomplete archive list.");
                    }
                    if (snapshot.Archives.Count == 0 || discoveredCount >= totalCount) break;
                }

                if (items.Count == 0)
                {
                    return new ContentDownloadBatchResult(0, invalidCount);
                }

                var result = await processor.ExecuteBatchAsync(
                    new ContentDownloadBatchRequest(session, items.ToArray(), selection), progress, batchToken)
                    .ConfigureAwait(false);
                return result is { } value ? value with { SkippedCount = value.SkippedCount + invalidCount } : null;
            }, cancellationToken).ConfigureAwait(false);
        return new ContentDownloadBatchResult(0, 0, Submitted: true);
    }

    private static ContentDownloadItem[] CreateDownloadItems(
        IEnumerable<SeasonsSeriesDownloadItem> items) =>
        items.Select(static item => ContentDownloadItem.TryCreate(
                item.Bvid,
                item.IsSelected,
                item.DisplayName,
                item.CollectionTitle))
            .OfType<ContentDownloadItem>()
            .ToArray();
}
