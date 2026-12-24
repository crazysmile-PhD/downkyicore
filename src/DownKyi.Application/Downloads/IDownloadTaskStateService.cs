using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Application.Downloads;

public interface IDownloadTaskStateService : IDownloadTaskSchedulerService
{
    Task<OperationResult<DownloadTask>> StartAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> ResumeAndStartAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> QueueResumeAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> ConfirmPausedAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> RetryAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> RecoverInterruptedAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> ReconcileInterruptedAsync(
        DownloadTaskId taskId,
        long snapshotVersion,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> FailAsync(
        DownloadTaskId taskId,
        DownloadFailure failure,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> FailIfRunnableAsync(
        DownloadTaskId taskId,
        DownloadFailure failure,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> FailIfDispatchableAsync(
        DownloadTaskId taskId,
        DownloadFailure failure,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> ConfirmPausedIfPausingAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> DiscardUnpublishedArtifactsAndFailAsync(
        DownloadTaskId taskId,
        DownloadFailure failure,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> CompleteAsync(
        DownloadTaskId taskId,
        DownloadCompletion completion,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> RecordTransferFileAsync(
        DownloadTaskId taskId,
        string key,
        string filePath,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> ClaimTransferFileAsync(
        DownloadTaskId taskId,
        string key,
        string filePath,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> ClaimTransferFilesAsync(
        DownloadTaskId taskId,
        IReadOnlyCollection<KeyValuePair<string, string>> files,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> InvalidateCompletedFileAsync(
        DownloadTaskId taskId,
        string key,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> InvalidateCompletedFilesAsync(
        DownloadTaskId taskId,
        IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> CompleteTransferFileAsync(
        DownloadTaskId taskId,
        string key,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> RecordPublishedArtifactAsync(
        DownloadTaskId taskId,
        DownloadPublishingArtifact publishing,
        string path,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> BeginPublishingArtifactAsync(
        DownloadTaskId taskId,
        DownloadPublishingArtifact publishing,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> ClearPublishingArtifactAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> SetBackendIdentityAsync(
        DownloadTaskId taskId,
        string? backendIdentity,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> UpdateActivityAsync(
        DownloadTaskId taskId,
        string? activeContent,
        string? statusText,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> UpdateProgressAsync(
        DownloadTaskId taskId,
        DownloadProgress progress,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> UpdateOutputFileSizeAsync(
        DownloadTaskId taskId,
        string? fileSizeText,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> CancelAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);

    Task<OperationResult<DownloadTask>> DeleteAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken);
}
