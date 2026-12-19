namespace DownKyi.Core.BiliApi.VideoStream.Models;

public enum PlayUrlStreamKind
{
    Dash,
    Durl
}

public sealed record PlayUrlVideoAvailability(
    int Quality,
    int CodecId,
    PlayUrlStreamKind StreamKind,
    string Description);

public sealed record PlayUrlAvailability(
    IReadOnlyList<PlayUrlVideoAvailability> Video,
    IReadOnlyList<int> Audio)
{
    public bool HasPlayableMedia => Video.Count > 0 || Audio.Count > 0;

    public IReadOnlyList<int> ProbedVideoQualities { get; init; } = [];

    public PlayUrlAvailability WithVideoQualityProbe(int quality) => this with
    {
        ProbedVideoQualities = ProbedVideoQualities.Append(quality).Distinct().ToArray()
    };

    public static PlayUrlAvailability From(PlayUrl playUrl)
    {
        ArgumentNullException.ThrowIfNull(playUrl);

        var video = playUrl.Dash.Video
            .Where(HasUsableAddress)
            .Select(stream => new PlayUrlVideoAvailability(
                stream.Id,
                stream.CodecId,
                PlayUrlStreamKind.Dash,
                GetDescription(playUrl, stream.Id)))
            .ToList();
        if (HasUsableDurl(playUrl))
        {
            video.Add(new PlayUrlVideoAvailability(
                playUrl.Quality,
                playUrl.VideoCodecid,
                PlayUrlStreamKind.Durl,
                GetDescription(playUrl, playUrl.Quality)));
        }

        var audio = playUrl.Dash.Audio
            .Where(HasUsableAddress)
            .Select(stream => stream.Id)
            .Concat((playUrl.Dash.Dolby?.Audio ?? [])
                .Where(HasUsableAddress)
                .Select(stream => stream.Id))
            .Concat(HasUsableAddress(playUrl.Dash.Flac?.Audio)
                ? [playUrl.Dash.Flac!.Audio!.Id]
                : [])
            .Where(id => id > 0)
            .Distinct()
            .OrderByDescending(id => id)
            .ToArray();

        return new PlayUrlAvailability(
            video
                .Where(stream => stream.Quality > 0 && stream.CodecId > 0)
                .DistinctBy(stream => (
                    stream.Quality,
                    stream.CodecId,
                    stream.StreamKind))
                .OrderByDescending(stream => stream.Quality)
                .ThenBy(stream => stream.CodecId)
                .ThenBy(stream => stream.StreamKind)
                .ToArray(),
            audio);
    }

    public static PlayUrlAvailability Combine(PlayUrl primary, PlayUrl? supplement = null)
    {
        ArgumentNullException.ThrowIfNull(primary);
        var primaryAvailability = From(primary);
        if (supplement == null)
        {
            return primaryAvailability;
        }

        return Combine(primaryAvailability, From(supplement));
    }

    public static PlayUrlAvailability Combine(PlayUrlAvailability primaryAvailability, PlayUrlAvailability supplementAvailability)
    {
        ArgumentNullException.ThrowIfNull(primaryAvailability);
        ArgumentNullException.ThrowIfNull(supplementAvailability);
        return new PlayUrlAvailability(
            primaryAvailability.Video
                .Concat(supplementAvailability.Video)
                .DistinctBy(video => (video.Quality, video.CodecId, video.StreamKind))
                .OrderByDescending(video => video.Quality)
                .ThenBy(video => video.CodecId)
                .ThenBy(video => video.StreamKind)
                .ToArray(),
            primaryAvailability.Audio
                .Concat(supplementAvailability.Audio)
                .Distinct()
                .OrderByDescending(id => id)
                .ToArray())
        {
            ProbedVideoQualities = primaryAvailability.ProbedVideoQualities
                .Concat(supplementAvailability.ProbedVideoQualities)
                .Distinct()
                .ToArray()
        };
    }

    public static bool HasUsableAddress(PlayUrlDashVideo? media)
    {
        return media != null
               && (HasUsableAddress(media.BaseAddress)
                   || media.BackupUrl.Any(HasUsableAddress));
    }

    public static bool HasUsableDurl(PlayUrl playUrl)
    {
        ArgumentNullException.ThrowIfNull(playUrl);
        return playUrl.Durl.Count > 0
               && playUrl.Durl.All(durl => durl != null
                   && (HasUsableAddress(durl.SourceAddress)
                       || durl.BackupUrl.Any(HasUsableAddress)))
               && !playUrl.Durl.GroupBy(durl => durl.Order).Any(group => group.Count() > 1);
    }

    private static bool HasUsableAddress(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string GetDescription(PlayUrl playUrl, int quality)
    {
        return playUrl.SupportFormats
                   .FirstOrDefault(format => format.Quality == quality)
                   ?.NewDescription
               ?? string.Empty;
    }
}
