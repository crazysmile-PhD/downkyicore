using System;

namespace DownKyi.Services.Download;

internal sealed class DownloadPausedException : OperationCanceledException
{
    public DownloadPausedException() : base("Download was paused.") { }
    public DownloadPausedException(string message) : base(message) { }
    public DownloadPausedException(string message, Exception innerException) : base(message, innerException) { }
}
