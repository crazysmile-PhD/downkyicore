using DownKyi.Domain.Downloads;

namespace DownKyi.Application.Downloads;

public interface IDownloadTaskLookup
{
    Task<IReadOnlyList<(DownloadDuplicateKey Key, DownloadTaskId Id)>> GetActiveKeysAsync(
        IReadOnlyCollection<long> cids,
        CancellationToken cancellationToken);

    Task<DownloadTask?> FindAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<DownloadTaskId>> GetInterruptedIdsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<DownloadTask>> GetUnfinishedAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<DownloadTask>> GetUnfinishedByCidAsync(
        long cid,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<DownloadTask>> GetUnfinishedByCidsAsync(
        IReadOnlyCollection<long> cids,
        CancellationToken cancellationToken);
}
