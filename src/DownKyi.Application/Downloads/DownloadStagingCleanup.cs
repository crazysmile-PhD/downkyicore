using DownKyi.Domain.Downloads;

namespace DownKyi.Application.Downloads;

// Completion transfers the private staging identity out of the active task.
// Keep it until physical cleanup is acknowledged, independently of history visibility.
public sealed record DownloadStagingCleanup(
    DownloadTaskId TaskId,
    string OutputBasePath,
    string StagingToken);
