using System.Globalization;

namespace DownKyi.Application.Media;

public static class BilibiliInputParser
{
    public static BilibiliInput? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var value = input.Trim();
        return value.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? ParseUri(value) : ParseBare(value);
    }

    private static BilibiliInput? ParseBare(string value)
    {
        if (ParseVideoId(value) is { } video)
        {
            return video;
        }

        if (ParseBangumiId(value) is { } bangumi)
        {
            return bangumi;
        }

        if (BilibiliInputSyntax.TryParsePositivePrefixedId(value, "md", out var mediaId))
        {
            return new BilibiliBangumiMediaInput(mediaId);
        }

        if (ParseFavoritesId(value) is { } favorites)
        {
            return favorites;
        }

        return BilibiliInputSyntax.TryParsePositivePrefixedId(value, "uid:", out var mid)
            || BilibiliInputSyntax.TryParsePositivePrefixedId(value, "uid", out mid)
            ? new BilibiliUserSpaceInput(mid)
            : null;
    }

    private static BilibiliInput? ParseUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !TryGetSegments(uri, out var segments))
        {
            return null;
        }

        BilibiliInput? input;
        if (string.Equals(uri.IdnHost, "b23.tv", StringComparison.OrdinalIgnoreCase))
        {
            input = segments.Length == 1 && ParseBare(segments[0]) is BilibiliMediaInput media
                ? media
                : null;
        }
        else if (string.Equals(uri.IdnHost, "space.bilibili.com", StringComparison.OrdinalIgnoreCase))
        {
            return ParseUserSpacePath(segments);
        }
        else
        {
            input = IsWebHost(uri.IdnHost) ? ParseWebPath(uri, segments) : null;
        }

        if (input is not BilibiliVideoInput video || uri.Query.Length == 0)
        {
            return input;
        }

        return TryGetPositiveQueryId(uri, "p", out var page) && page is not > int.MaxValue
            ? video with { Page = (int?)page }
            : null;
    }

    private static BilibiliUserSpaceInput? ParseUserSpacePath(string[] segments)
    {
        var supportedPath = segments.Length == 1
            || (segments.Length == 3
                && string.Equals(segments[1], "upload", StringComparison.Ordinal)
                && string.Equals(segments[2], "video", StringComparison.Ordinal));
        return supportedPath
            && long.TryParse(segments[0], NumberStyles.None, CultureInfo.InvariantCulture, out var mid)
            && mid > 0
                ? new BilibiliUserSpaceInput(mid)
                : null;
    }

    private static BilibiliInput? ParseWebPath(Uri uri, ReadOnlySpan<string> segments)
    {
        if (segments is ["s", "video", ..] or ["zh-Hans" or "zh-Hant", ..])
        {
            segments = segments[1..];
        }

        return segments switch
        {
            ["video", var videoId] => ParseVideoId(videoId),
            ["bangumi", "play", var bangumiId] => ParseBangumiId(bangumiId),
            ["bangumi", "media", var mediaId]
                when BilibiliInputSyntax.TryParsePositivePrefixedId(mediaId, "md", out var id) =>
                new BilibiliBangumiMediaInput(id),
            ["cheese", "play", var cheeseId] => ParseCheeseId(cheeseId),
            ["medialist", "detail" or "play", var favoriteId] => ParseFavoritesId(favoriteId),
            ["medialist", "play", var favoriteId, var bvid] when BilibiliInputSyntax.IsBvid(bvid) =>
                ParseFavoritesId(favoriteId),
            ["list", var listId] => ParseList(uri, listId),
            _ => null
        };
    }

    private static BilibiliInput? ParseVideoId(string value)
    {
        if (BilibiliInputSyntax.IsBvid(value))
        {
            return new BilibiliBvidInput(value);
        }

        return BilibiliInputSyntax.TryParsePositivePrefixedId(value, "av", out var avid)
            ? new BilibiliAvidInput(avid)
            : null;
    }

    private static BilibiliInput? ParseBangumiId(string value)
    {
        if (BilibiliInputSyntax.TryParsePositivePrefixedId(value, "ss", out var seasonId))
        {
            return new BilibiliBangumiSeasonInput(seasonId);
        }

        return BilibiliInputSyntax.TryParsePositivePrefixedId(value, "ep", out var episodeId)
            ? new BilibiliBangumiEpisodeInput(episodeId)
            : null;
    }

    private static BilibiliInput? ParseCheeseId(string value)
    {
        if (BilibiliInputSyntax.TryParsePositivePrefixedId(value, "ss", out var seasonId))
        {
            return new BilibiliCheeseSeasonInput(seasonId);
        }

        return BilibiliInputSyntax.TryParsePositivePrefixedId(value, "ep", out var episodeId)
            ? new BilibiliCheeseEpisodeInput(episodeId)
            : null;
    }

    private static BilibiliFavoritesInput? ParseFavoritesId(string value)
    {
        return BilibiliInputSyntax.TryParsePositivePrefixedId(value, "ml", out var mediaId)
            ? new BilibiliFavoritesInput(mediaId)
            : null;
    }

    private static BilibiliInput? ParseList(Uri uri, string value)
    {
        if (ParseFavoritesId(value) is { } favorites)
        {
            return favorites;
        }

        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var mid) || mid <= 0)
        {
            return null;
        }

        if (!TryGetPositiveQueryId(uri, "sid", out var seriesId))
        {
            return null;
        }

        return seriesId.HasValue
            ? new BilibiliSeriesInput(mid, seriesId.Value)
            : new BilibiliPublicationInput(mid);
    }

    private static bool TryGetPositiveQueryId(Uri uri, string name, out long? value)
    {
        value = null;
        var query = uri.Query.AsSpan().TrimStart('?');
        try
        {
            foreach (var range in query.Split('&'))
            {
                var item = query[range];
                var separator = item.IndexOf('=');
                var key = separator < 0 ? item : item[..separator];
                if (!DecodeQueryComponent(key).Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (value.HasValue || separator < 0
                    || !long.TryParse(DecodeQueryComponent(item[(separator + 1)..]),
                        NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    || id <= 0)
                {
                    return false;
                }

                value = id;
            }
        }
        catch (UriFormatException)
        {
            return false;
        }

        return true;
    }

    private static ReadOnlySpan<char> DecodeQueryComponent(ReadOnlySpan<char> value)
    {
        return value.Contains('%') ? Uri.UnescapeDataString(value) : value;
    }

    private static bool IsWebHost(string value)
    {
        return string.Equals(value, "bilibili.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "www.bilibili.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "m.bilibili.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetSegments(Uri uri, out string[] segments)
    {
        segments = [];
        var path = uri.AbsolutePath;
        if (path.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            for (var index = 0; index < segments.Length; index++)
            {
                var segment = Uri.UnescapeDataString(segments[index]);
                if (segment.AsSpan().ContainsAny('/', '\\'))
                {
                    return false;
                }

                segments[index] = segment;
            }
        }
        catch (UriFormatException)
        {
            return false;
        }

        return true;
    }
}
