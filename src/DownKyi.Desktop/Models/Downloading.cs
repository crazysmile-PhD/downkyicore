using System.Collections.Generic;
using DownKyi.Core.BiliApi.VideoStream;

namespace DownKyi.Models;

internal class Downloading
{
    public string Id { get; set; } = null!;


    public IDictionary<string, string> DownloadFiles { get; internal set; } = new Dictionary<string, string>();

    public IList<string> DownloadedFiles { get; internal set; } = new List<string>();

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
