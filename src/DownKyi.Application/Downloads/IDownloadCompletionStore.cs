using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Application.Downloads;

public interface IDownloadCompletionStore
{
    Task<IReadOnlyList<DownloadStagingCleanup>> GetPendingStagingCleanupAsync(
        CancellationToken cancellationToken);

    Task<OperationResult> CompleteStagingCleanupAsync(
        DownloadStagingCleanup cleanup,
        CancellationToken cancellationToken);

    Task<OperationResult> CompleteAsync(
        DownloadTask task,
        DownloadHistoryRecord history,
        long expectedVersion,
        CancellationToken cancellationToken);
}
