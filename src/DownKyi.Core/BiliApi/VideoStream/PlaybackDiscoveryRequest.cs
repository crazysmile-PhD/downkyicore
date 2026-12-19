using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.VideoStream.Models;

namespace DownKyi.Core.BiliApi.VideoStream;

public sealed record PlaybackDiscoveryRequest(
    int PreferredVideoQuality,
    int PreferredAudioQuality,
    bool RequireVideo,
    bool RequireAudio)
{
    internal int? GetNextOrderedVideoProbe(PlayUrlAvailability? availability)
    {
        if (!RequireVideo)
        {
            return null;
        }

        foreach (var quality in PlaybackQualityCatalog.GetOrderedUpgradeProbeQualities(PreferredVideoQuality))
        {
            if (availability?.Video.Any(video => video.Quality == quality) == true)
            {
                break;
            }

            if (availability?.ProbedVideoQualities.Contains(quality) != true)
            {
                return quality;
            }
        }

        return null;
    }

    public int GetProbeQuality(PlayUrlAvailability? availability)
    {
        return GetNextOrderedVideoProbe(availability) ?? (NeedsDirectLargeViewProbe(availability)
            ? PlaybackQualityCatalog.LargeViewQuality
            : PlaybackQualityCatalog.MaximumProbeQuality);
    }

    public bool NeedsLargeViewFallbackProbe(PlayUrlAvailability availability, int alreadyProbedQuality)
    {
        ArgumentNullException.ThrowIfNull(availability);
        if (!RequireVideo
            || PreferredVideoQuality is not (125 or 126 or 127)
            || alreadyProbedQuality == PlaybackQualityCatalog.LargeViewQuality)
        {
            return false;
        }

        var match = PlaybackQualityCatalog.SelectVideoQuality(
            availability.Video.Select(video => video.Quality), PreferredVideoQuality);
        return match.Kind == PlaybackQualityMatchKind.Unavailable
            || (match.Kind == PlaybackQualityMatchKind.Lower
                && match.SelectedQuality < PlaybackQualityCatalog.LargeViewQuality);
    }

    public bool NeedsApiSupplement(PlayUrlAvailability availability)
    {
        ArgumentNullException.ThrowIfNull(availability);

        if (GetNextOrderedVideoProbe(availability) is not null)
        {
            return true;
        }

        if (NeedsDirectLargeViewProbe(availability))
        {
            return true;
        }

        var videoMatch = PlaybackQualityCatalog.SelectVideoQuality(
            availability.Video.Select(video => video.Quality),
            PreferredVideoQuality);
        if (RequireVideo && !videoMatch.SatisfiesWithoutConfirmation
            && PlaybackQualityCatalog.GetOrderedUpgradeProbeQualities(PreferredVideoQuality).Count == 0
            && !(PreferredVideoQuality == PlaybackQualityCatalog.LargeViewQuality
                && availability.ProbedVideoQualities.Contains(PlaybackQualityCatalog.LargeViewQuality)))
        {
            return true;
        }

        return NeedsMaximumAudioProbe(availability);
    }

    internal bool NeedsMaximumAudioProbe(PlayUrlAvailability availability)
    {
        ArgumentNullException.ThrowIfNull(availability);
        if (!RequireAudio || availability.ProbedVideoQualities.Contains(PlaybackQualityCatalog.MaximumProbeQuality))
        {
            return false;
        }

        var audioMatch = PlaybackQualityCatalog.SelectAudioQuality(
            availability.Audio,
            PreferredAudioQuality);
        if (audioMatch.SatisfiesWithoutConfirmation)
        {
            return false;
        }

        var combinedStreamMatch = PlaybackQualityCatalog.SelectVideoQuality(
            availability.Video
                .Where(video => video.StreamKind == PlayUrlStreamKind.Durl)
                .Select(video => video.Quality),
            PreferredVideoQuality);
        return !RequireVideo || !combinedStreamMatch.SatisfiesWithoutConfirmation;
    }

    private bool NeedsDirectLargeViewProbe(PlayUrlAvailability? availability) =>
        RequireVideo
        && PreferredVideoQuality == PlaybackQualityCatalog.LargeViewQuality
        && availability?.ProbedVideoQualities.Contains(PlaybackQualityCatalog.LargeViewQuality) != true
        && (availability is null || !availability.Video.Any(video => video.Quality == PreferredVideoQuality));
}
