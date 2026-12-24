using System.Collections.Generic;
using DownKyi.Presentation;

namespace DownKyi.Services.Video;

internal sealed record VideoDownloadSnapshot(VideoInfoView Video, IList<VideoSection> Sections)
{
    public static VideoDownloadSnapshot Capture(
        VideoInfoView video, IList<VideoSection> sections, bool isAll, out VideoPage? subtitlePage)
    {
        var copy = new VideoInfoView
        {
            Bvid = video.Bvid,
            IsInteractive = video.IsInteractive,
            CollectionTitle = video.CollectionTitle,
            CoverUrl = video.CoverUrl,
            UpperMid = video.UpperMid,
            TypeId = video.TypeId,
            Score = video.Score,
            Title = video.Title,
            VideoZone = video.VideoZone,
            CreateTime = video.CreateTime,
            PlayNumber = video.PlayNumber,
            DanmakuNumber = video.DanmakuNumber,
            LikeNumber = video.LikeNumber,
            CoinNumber = video.CoinNumber,
            FavoriteNumber = video.FavoriteNumber,
            ShareNumber = video.ShareNumber,
            ReplyNumber = video.ReplyNumber,
            Description = video.Description,
            UpName = video.UpName,
            UpHeader = video.UpHeader
        };
        var captured = new VideoSection[sections.Count];
        var selectedCount = 0;
        subtitlePage = null;
        for (var index = 0; index < sections.Count; index++)
        {
            var section = sections[index];
            var pages = new List<VideoPage>(isAll ? section.VideoPages.Count : 0);
            foreach (var page in section.VideoPages)
            {
                if (!isAll && !page.IsSelected)
                {
                    continue;
                }

                selectedCount++;
                subtitlePage = selectedCount == 1 ? page : null;
                pages.Add(page.CopyForDownload());
            }

            captured[index] = new VideoSection
            {
                Id = section.Id,
                Title = section.Title,
                IsSelected = section.IsSelected,
                SourcePageCount = section.SourcePageCount ?? section.VideoPages.Count,
                VideoPages = pages
            };
        }

        return new VideoDownloadSnapshot(copy, captured);
    }
}
