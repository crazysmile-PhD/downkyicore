namespace DownKyi.Models;

internal enum DownloadStatus
{
    NotStarted,
    WaitForDownload,
    PauseStarted,
    Pause,

    Downloading,
    DownloadSucceed,
    DownloadFailed,
}
