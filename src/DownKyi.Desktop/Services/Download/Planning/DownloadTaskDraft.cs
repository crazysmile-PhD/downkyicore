using System;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Domain.Downloads;
using DownKyi.Models;

namespace DownKyi.Services.Download;

internal sealed record DownloadTaskDraft(DownloadBase DownloadBase, PlayStreamType PlayStreamType)
{
    public DownloadNfoRequest? NfoRequest { get; set; }

    public DownloadTask CreateTask(DateTimeOffset createdAtUtc) =>
        DownloadTask.Create(
            new DownloadTaskId(DownloadBase.Id),
            ToMetadata(DownloadBase),
            new DownloadPlan(DownloadBase.NeedDownloadContent, [], (int)PlayStreamType, NfoRequest),
            new DownloadOutput(DownloadBase.FilePath, DownloadBase.FileSize),
            createdAtUtc);

    private static DownloadTaskMetadata ToMetadata(DownloadBase downloadBase)
    {
        return new DownloadTaskMetadata(
            new DownloadMediaIdentity(
                downloadBase.Bvid,
                downloadBase.Avid,
                downloadBase.Cid,
                downloadBase.EpisodeId,
                downloadBase.Page,
                downloadBase.Order),
            downloadBase.MainTitle,
            downloadBase.Name,
            downloadBase.Duration,
            downloadBase.VideoCodecName,
            new DownloadQuality(downloadBase.Resolution.Id, downloadBase.Resolution.Name),
            new DownloadQuality(downloadBase.AudioCodec.Id, downloadBase.AudioCodec.Name),
            downloadBase.CoverUrl,
            downloadBase.PageCoverUrl,
            downloadBase.ZoneId);
    }
}
