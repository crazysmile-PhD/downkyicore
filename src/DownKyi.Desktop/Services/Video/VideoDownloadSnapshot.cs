using System.Collections.Generic;
using System.Linq;
using DownKyi.Core.BiliApi.Models;
using DownKyi.Presentation;

namespace DownKyi.Services.Video;

internal sealed record VideoDownloadSnapshot(VideoInfoView Video, IList<VideoSection> Sections)
{
    public static VideoDownloadSnapshot Capture(VideoInfoView video, IList<VideoSection> sections)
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
        return new VideoDownloadSnapshot(copy, sections.Select(section => new VideoSection
        {
            Id = section.Id,
            Title = section.Title,
            IsSelected = section.IsSelected,
            VideoPages = section.VideoPages.Select(CopyPage).ToArray()
        }).ToArray());
    }

    private static VideoPage CopyPage(VideoPage page)
    {
        var quality = page.VideoQuality is { } originalQuality
            ? new VideoQuality
            {
                IsDurl = originalQuality.IsDurl,
                Quality = originalQuality.Quality,
                QualityFormat = originalQuality.QualityFormat,
                SelectedVideoCodec = originalQuality.SelectedVideoCodec
            }
            : null;
        var copy = new VideoPage
        {
            PlaybackAddress = page.PlaybackAddress,
            PlaybackAvailability = page.PlaybackAvailability is { } availability
                ? availability with
                {
                    Video = availability.Video.ToArray(),
                    Audio = availability.Audio.ToArray(),
                    ProbedVideoQualities = availability.ProbedVideoQualities.ToArray()
                }
                : null,
            Avid = page.Avid,
            Bvid = page.Bvid,
            IsInteractive = page.IsInteractive,
            Cid = page.Cid,
            EpisodeId = page.EpisodeId,
            SourceEpisodeId = page.SourceEpisodeId,
            Owner = page.Owner is { } owner
                ? new VideoOwner { Mid = owner.Mid, Name = owner.Name, Face = owner.Face }
                : null,
            PublishTime = page.PublishTime,
            OriginalPublishTime = page.OriginalPublishTime,
            FirstFrame = page.FirstFrame,
            Page = page.Page,
            IsSelected = page.IsSelected,
            Order = page.Order,
            Name = page.Name,
            Duration = page.Duration,
            AudioQualityFormat = page.AudioQualityFormat,
            VideoQuality = quality,
            LoadTagsAsync = page.LoadTagsAsync
        };
        if (page.AudioQualityMatch is { } audioMatch)
        {
            copy.SetAutomaticAudioQuality(page.AudioQualityFormat, audioMatch);
        }

        if (page.VideoQualityMatch is { } videoMatch)
        {
            copy.SetAutomaticVideoQuality(quality, videoMatch);
        }

        return copy;
    }
}
