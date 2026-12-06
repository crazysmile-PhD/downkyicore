using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.VideoStream.Models;

namespace DownKyi.Core.BiliApi.VideoStream;

public sealed record PlaybackDiscoveryRequest(
    int PreferredVideoQuality,
    int PreferredAudioQuality,
    bool RequireVideo,
    bool RequireAudio)
{
    public bool RequireExactMatch { get; init; }

    public bool NeedsApiSupplement(PlayUrlAvailability availability)
    {
        ArgumentNullException.ThrowIfNull(availability);

        var videoMatch = PlaybackQualityCatalog.SelectVideoQuality(
            availability.Video.Select(video => video.Quality),
            PreferredVideoQuality);
        if (RequireVideo && !(RequireExactMatch
                ? videoMatch.Kind == PlaybackQualityMatchKind.Exact
                : videoMatch.SatisfiesWithoutConfirmation))
        {
            return true;
        }

        if (!RequireAudio)
        {
            return false;
        }

        var audioMatch = PlaybackQualityCatalog.SelectAudioQuality(
            availability.Audio,
            PreferredAudioQuality);
        if (RequireExactMatch
            ? audioMatch.Kind == PlaybackQualityMatchKind.Exact
            : audioMatch.SatisfiesWithoutConfirmation)
        {
            return false;
        }

        var combinedStreamMatch = PlaybackQualityCatalog.SelectVideoQuality(
            availability.Video
                .Where(video => video.StreamKind == PlayUrlStreamKind.Durl)
                .Select(video => video.Quality),
            PreferredVideoQuality);
        return !RequireVideo || !(RequireExactMatch
            ? combinedStreamMatch.Kind == PlaybackQualityMatchKind.Exact
            : combinedStreamMatch.SatisfiesWithoutConfirmation);
    }
}
