using System;
using System.Linq;
using DownKyi.Application.Desktop;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;

namespace DownKyi.Services;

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
        switch (ParseInput(input))
        {
            case BilibiliMediaInput media:
                NavigateToVideo(parentRoute, media, suppressDuplicateVideoNavigation);
                break;
            case BilibiliSeriesInput series:
                _navigationService.Navigate(new AppNavigationRequest(
                    AppRoute.SeasonsSeries,
                    parentRoute,
                    new SeriesNavigationPayload(series.Mid, series.SeriesId)));
                break;
            case BilibiliPublicationInput publication:
                _navigationService.Navigate(new AppNavigationRequest(
                    AppRoute.Publication,
                    parentRoute,
                    PublicationNavigationPayload.All(publication.Mid)));
                break;
            case BilibiliUserSpaceInput user:
                NavigateToUserSpace(user.Mid);
                break;
            case BilibiliFavoritesInput favorites:
                _navigationService.Navigate(new AppNavigationRequest(
                    AppRoute.PublicFavorites,
                    parentRoute,
                    favorites.MediaId));
                break;
            default:
                return false;
        }

        return true;
    }

    private static BilibiliInput? ParseInput(string input)
    {
        var value = input.Trim();
        var direct = BilibiliInputParser.Parse(value);
        if (direct != null && !value.Any(char.IsWhiteSpace) && !value.Contains('】', StringComparison.Ordinal))
        {
            return direct;
        }

        string? link = null;
        Range? previous = null;
        var count = 0;
        var standalone = false;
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

            var end = separator + 3;
            while (end < value.Length && !char.IsWhiteSpace(value[end]) && value[end] != '】')
            {
                end++;
            }

            if (previous is { } prior && !KeepSameLink(value, prior, start, ref link))
            {
                return null;
            }

            if (count++ == 0)
            {
                standalone = start == 0;
            }

            previous = new Range(start, end);
            offset = end;
        }

        if (previous is not { } last)
        {
            return null;
        }

        if (count == 1 && standalone)
        {
            return direct;
        }

        return KeepSameLink(value, last, value.Length, ref link) ? BilibiliInputParser.Parse(link) : null;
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

    private void NavigateToVideo(
        AppRoute parentRoute,
        BilibiliMediaInput input,
        bool suppressDuplicate)
    {
        _navigationService.Navigate(new AppNavigationRequest(
            AppRoute.VideoDetail,
            parentRoute,
            new VideoNavigationPayload(input, suppressDuplicate)));
    }

    private void NavigateToUserSpace(long mid)
    {
        var route = _settingsStore.Current.User.Mid == mid
            ? AppRoute.MySpace
            : AppRoute.UserSpace;
        _navigationService.Navigate(new AppNavigationRequest(route, AppRoute.Index, mid));
    }
}
