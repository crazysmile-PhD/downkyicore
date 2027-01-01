using DownKyi.Application.Settings;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Application.Downloads;

public interface IDownloadHistoryStore
{
    async Task<IReadOnlyList<DownloadDuplicateKey>> GetCompletedKeysAsync(
        IReadOnlyCollection<long> cids,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cids);
        if (cids.Count == 0) return [];
        var records = cids.Count == 1
            ? await GetHistoryByCidAsync(cids.First(), cancellationToken).ConfigureAwait(false)
            : await GetHistoryByCidsAsync(cids, cancellationToken).ConfigureAwait(false);
        return records.Select(record => DownloadDuplicateKey.From(record.Cid, record.EffectiveRequestedContent)).ToArray();
    }

    Task<OperationResult> AddHistoryAsync(
        DownloadHistoryRecord history,
        CancellationToken cancellationToken);

    async Task<int> GetHistoryPreviewCountAsync(int limit, CancellationToken cancellationToken)
    {
        var page = await GetHistoryPageAsync(null, limit, cancellationToken).ConfigureAwait(false);
        return page.Items.Count;
    }

    Task<DownloadHistoryPage> GetHistoryPageAsync(
        DownloadHistoryCursor? cursor,
        int pageSize,
        CancellationToken cancellationToken,
        DownloadFinishedSort sort = DownloadFinishedSort.DownloadDesc);

    async Task<IReadOnlyList<DownloadHistoryRecord>> GetHistoryByCidAsync(
        long cid,
        CancellationToken cancellationToken)
    {
        var records = new List<DownloadHistoryRecord>();
        DownloadHistoryCursor? cursor = null;
        do
        {
            var page = await GetHistoryPageAsync(cursor, 500, cancellationToken)
                .ConfigureAwait(false);
            records.AddRange(page.Items.Where(record => record.Cid == cid));
            cursor = page.NextCursor;
        }
        while (cursor != null);

        return records;
    }

    async Task<IReadOnlyList<DownloadHistoryRecord>> GetHistoryByCidsAsync(
        IReadOnlyCollection<long> cids,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cids);
        if (cids.Count == 0)
        {
            return [];
        }

        var requestedCids = cids.ToHashSet();
        var records = new List<DownloadHistoryRecord>();
        DownloadHistoryCursor? cursor = null;
        do
        {
            var page = await GetHistoryPageAsync(cursor, 500, cancellationToken)
                .ConfigureAwait(false);
            records.AddRange(page.Items.Where(record => requestedCids.Contains(record.Cid)));
            cursor = page.NextCursor;
        }
        while (cursor != null);

        return records;
    }

    Task<OperationResult> DeleteHistoryAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult> ClearHistoryAsync(CancellationToken cancellationToken);
}
