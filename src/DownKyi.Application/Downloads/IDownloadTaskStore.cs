using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Application.Downloads;

public interface IDownloadTaskStore
{
    async Task<IReadOnlyList<(DownloadDuplicateKey Key, DownloadTaskId Id)>> GetActiveKeysAsync(
        IReadOnlyCollection<long> cids,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cids);
        if (cids.Count == 0) return [];
        var records = cids.Count == 1
            ? await GetUnfinishedByCidAsync(cids.First(), cancellationToken).ConfigureAwait(false)
            : await GetUnfinishedByCidsAsync(cids, cancellationToken).ConfigureAwait(false);
        return records.Select(task => (
            DownloadDuplicateKey.From(task.Metadata.Media.Cid, task.Plan.RequestedContent), task.Id)).ToArray();
    }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<OperationResult> AddAsync(DownloadTask task, CancellationToken cancellationToken);

    Task<OperationResult> UpdateAsync(
        DownloadTask task,
        long expectedVersion,
        CancellationToken cancellationToken);

    Task<OperationResult> UpdateFromAsync(
        DownloadTask previous,
        DownloadTask task,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentOutOfRangeException.ThrowIfNotEqual(task.Id, previous.Id);
        return UpdateAsync(task, previous.Version, cancellationToken);
    }

    Task<DownloadTask?> FindAsync(DownloadTaskId taskId, CancellationToken cancellationToken);

    async Task<IReadOnlyList<DownloadTaskId>> GetInterruptedIdsAsync(CancellationToken cancellationToken) =>
        (await GetUnfinishedAsync(cancellationToken).ConfigureAwait(false))
        .Where(task => task.Phase is DownloadPhase.Downloading or DownloadPhase.Pausing)
        .Select(task => task.Id)
        .ToArray();

    Task<IReadOnlyList<DownloadTask>> GetUnfinishedAsync(CancellationToken cancellationToken);

    async Task<IReadOnlyList<DownloadTask>> GetUnfinishedByCidAsync(
        long cid,
        CancellationToken cancellationToken) =>
        (await GetUnfinishedAsync(cancellationToken).ConfigureAwait(false))
        .Where(task => task.Metadata.Media.Cid == cid)
        .ToArray();

    async Task<IReadOnlyList<DownloadTask>> GetUnfinishedByCidsAsync(
        IReadOnlyCollection<long> cids,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cids);
        if (cids.Count == 0)
        {
            return [];
        }

        var requestedCids = cids.ToHashSet();
        return (await GetUnfinishedAsync(cancellationToken).ConfigureAwait(false))
            .Where(task => requestedCids.Contains(task.Metadata.Media.Cid))
            .ToArray();
    }

    Task<bool> IsOutputPathReservedAsync(
        string basePath,
        bool ignoreCase,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> GetActiveOutputReservationKeysAsync(
        bool ignoreCase,
        CancellationToken cancellationToken);

    async Task<bool> IsOutputDirectoryReservedAsync(
        string directory,
        bool ignoreCase,
        CancellationToken cancellationToken) =>
        (await GetActiveOutputReservationKeysAsync(ignoreCase, cancellationToken).ConfigureAwait(false))
        .Any(key => DownloadOutputPathKey.IsSameOrDescendant(key, directory, ignoreCase));

    async Task<bool> HasOutputClaimConflictAsync(
        string basePath,
        long requestedCid,
        DownloadActionClaims requestedClaims,
        bool ignoreCase,
        CancellationToken cancellationToken)
    {
        var key = DownloadOutputPathKey.Create(basePath, ignoreCase);
        var requestedOwnership = new DownloadOutputOwnership(requestedCid, requestedClaims);
        return (await GetUnfinishedAsync(cancellationToken).ConfigureAwait(false)).Any(task =>
            string.Equals(
                DownloadOutputPathKey.Create(task.Output.BasePath, ignoreCase),
                key,
                StringComparison.Ordinal)
            && new DownloadOutputOwnership(
                    task.Metadata.Media.Cid,
                    task.Plan.ActionClaims)
                .ConflictsWith(requestedOwnership));
    }

    Task<OperationResult> DeleteAsync(DownloadTaskId taskId, CancellationToken cancellationToken);

    Task<IReadOnlyList<QuarantinedDownloadRecord>> GetQuarantinedRecordsAsync(
        CancellationToken cancellationToken);
}
