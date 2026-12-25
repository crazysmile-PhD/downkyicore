using System;
using DownKyi.Application.Desktop;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;

namespace DownKyi.Services;

internal interface IVideoNavigationTarget
{
    bool ShouldSuppressNavigation(VideoNavigationPayload payload);
}

internal class SearchService
{
    private readonly IAppNavigationService _navigationService;
    private readonly ISettingsStore _settingsStore;

    public SearchService(ISettingsStore settingsStore, IAppNavigationService navigationService)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
    }

    public bool BiliInput(
        string input,
        AppRoute parentRoute,
        bool suppressDuplicateVideoNavigation = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        var request = ParseInput(input) switch
        {
            BilibiliMediaInput media => new AppNavigationRequest(
                AppRoute.VideoDetail, parentRoute, new VideoNavigationPayload(media, suppressDuplicateVideoNavigation)),
            BilibiliSeriesInput series => new AppNavigationRequest(
                AppRoute.SeasonsSeries, parentRoute, new SeriesNavigationPayload(series.Mid, series.SeriesId)),
            BilibiliPublicationInput publication => new AppNavigationRequest(
                AppRoute.Publication, parentRoute, PublicationNavigationPayload.All(publication.Mid)),
            BilibiliUserSpaceInput user => new AppNavigationRequest(
                _settingsStore.Current.User.Mid == user.Mid ? AppRoute.MySpace : AppRoute.UserSpace,
                AppRoute.Index, user.Mid),
            BilibiliFavoritesInput favorites => new AppNavigationRequest(
                AppRoute.PublicFavorites, parentRoute, favorites.MediaId),
            _ => null
        };
        if (request == null)
        {
            return false;
        }

        if (request.Parameter is VideoNavigationPayload { SuppressDuplicate: true } video &&
            _navigationService.GetActiveView(AppNavigationRegion.Main) is IVideoNavigationTarget target &&
            target.ShouldSuppressNavigation(video))
        {
            return true;
        }

        _navigationService.Navigate(request);
        return true;
    }

    internal static BilibiliInput? ParseInput(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var value = input.Trim();
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character) || character == '】')
            {
                return ParseSharedLink(value);
            }
        }

        var direct = BilibiliInputParser.Parse(value);
        return direct == null && value.AsSpan().ContainsAny('【', '(') ? ParseSharedLink(value) : direct;
    }

    private static BilibiliInput? ParseSharedLink(string value)
    {
        string? link = null;
        Range? previous = null;
        for (var offset = 0; offset < value.Length;)
        {
            var separator = value.IndexOf("://", offset, StringComparison.Ordinal);
            if (separator < 0)
            {
                break;
            }

            var start = separator;
            while (start > offset && (char.IsAsciiLetterOrDigit(value[start - 1])
                                      || value[start - 1] is '+' or '-' or '.'))
            {
                start--;
            }

            if (start == separator || (start > 0 && !char.IsWhiteSpace(value[start - 1])
                                                 && value[start - 1] is not ('【' or '】' or '(')))
            {
                return null;
            }

            var end = FindTokenEnd(value, separator + 3);

            if (previous is { } prior && !KeepSameLink(value, prior, start, ref link))
            {
                return null;
            }

            previous = new Range(start, end);
            offset = end;
        }

        if (previous is not { } last)
        {
            return null;
        }

        if (link == null && last.Start.Value == 0)
        {
            return BilibiliInputParser.Parse(value);
        }

        if (!KeepSameLink(value, last, value.Length, ref link) || link == null)
        {
            return null;
        }

        var parsed = BilibiliInputParser.Parse(link);
        if (parsed != null)
        {
            return parsed;
        }

        var lastParameter = link.AsSpan().LastIndexOfAny('&', '=', '#');
        if (lastParameter < 0)
        {
            return null;
        }

        var endOfQuery = FindTokenEnd(link, lastParameter + 1);
        if (endOfQuery == link.Length)
        {
            return null;
        }

        var candidate = BilibiliInputParser.Parse(link[..endOfQuery]);
        return candidate is BilibiliSeriesInput or BilibiliVideoInput { Page: not null } ? candidate : null;
    }

    private static int FindTokenEnd(string value, int start)
    {
        while (start < value.Length && !char.IsWhiteSpace(value[start]) && value[start] != '】')
        {
            start++;
        }

        return start;
    }

    private static bool KeepSameLink(string value, Range token, int boundary, ref string? link)
    {
        var start = token.Start.Value;
        var end = token.End.Value;
        if (value.AsSpan(start, end - start).IndexOfAny('?', '#') >= 0)
        {
            end = boundary;
        }

        var candidate = value.AsSpan(start, end - start).Trim();
        if (link != null)
        {
            return candidate.SequenceEqual(link.AsSpan());
        }

        link = candidate.ToString();
        return true;
    }
}
