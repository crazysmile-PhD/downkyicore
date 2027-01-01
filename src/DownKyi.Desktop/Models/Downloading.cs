using DownKyi.Core.BiliApi.VideoStream;

namespace DownKyi.Models;

internal class Downloading
{
    public string Id { get; set; } = null!;

    public PlayStreamType PlayStreamType { get; set; }

    public DownloadStatus DownloadStatus { get; set; }

    public string? DownloadContent { get; set; }

    public string? DownloadStatusTitle { get; set; }

    public float Progress { get; set; }

    public string? DownloadingFileSize { get; set; }

    public long MaxSpeed { get; set; }

    public string? SpeedDisplay { get; set; }

    public DownloadBase? DownloadBase { get; set; }
}
