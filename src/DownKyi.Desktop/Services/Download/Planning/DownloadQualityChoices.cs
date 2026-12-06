using System;
using System.Linq;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Presentation;
using DownKyi.Services.Video;

namespace DownKyi.Services.Download;

internal static class DownloadQualityChoices
{
    public static DownloadContentConflictPromptItem CreatePrompt(
        string pageName, DownloadContentConflict conflict, PreparedDownloadPage page, int preferredCodec)
    {
        var availability = page.Page.PlaybackAvailability;
        if (availability == null) return new DownloadContentConflictPromptItem(pageName, conflict);
        var audio = conflict.AvailableContent.Audio
            ? PlaybackQualityCatalog.GetAudioQualities().Where(option => availability.Audio.Contains(option.Id)).ToArray()
            : [];
        var requiresEmbeddedAudio = conflict.AvailableContent.Video && conflict.AvailableContent.Audio && audio.Length == 0;
        var video = conflict.AvailableContent.Video
            ? VideoPagePlaybackMapper.GetVideoQualityList(availability.Video, preferredCodec)
                .Where(option => !string.IsNullOrEmpty(option.SelectedVideoCodec)
                    && (!requiresEmbeddedAudio || option.IsDurl)).ToArray()
            : [];
        var selectedAudio = audio.FirstOrDefault(option => option.Name == page.AudioQualityFormat)?.Id;
        return new DownloadContentConflictPromptItem(pageName, conflict, video, audio,
            conflict.AvailableContent.Video ? page.VideoQuality : null, selectedAudio);
    }

    public static PreparedDownloadPage Apply(
        PreparedDownloadPage page, DownloadContentConflictPromptItem item, DownloadQualityChoice choice)
    {
        var video = page.VideoQuality;
        if (choice.Video != null)
        {
            video = item.VideoOptions?.FirstOrDefault(option => SameVideo(option, choice.Video))
                ?? throw new InvalidOperationException("The selected video quality was not offered for this page.");
        }

        var audio = page.AudioQualityFormat;
        if (choice.AudioId is { } audioId)
        {
            audio = item.AudioOptions?.FirstOrDefault(option => option.Id == audioId)?.Name
                ?? throw new InvalidOperationException("The selected audio quality was not offered for this page.");
        }

        return page with
        {
            VideoQuality = video,
            AudioQualityFormat = audio,
            AvailableMedia = DownloadMediaCapabilities.From(page.Page.PlaybackAvailability, video, audio)
        };
    }

    private static bool SameVideo(VideoQuality left, VideoQuality right) =>
        left.Quality == right.Quality && left.IsDurl == right.IsDurl
        && string.Equals(left.SelectedVideoCodec, right.SelectedVideoCodec, StringComparison.Ordinal);
}
