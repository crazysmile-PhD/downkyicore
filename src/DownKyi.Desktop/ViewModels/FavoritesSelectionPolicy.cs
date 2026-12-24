using System.Collections.Generic;
using System.Linq;
using DownKyi.Presentation;
using DownKyi.Services.Media;

namespace DownKyi.ViewModels;

internal static class FavoritesSelectionPolicy
{
    public static void SetAllAvailableSelected(
        IEnumerable<FavoritesMedia> medias,
        bool selected)
    {
        foreach (var media in medias)
        {
            if (!media.IsUnavailable)
            {
                media.IsSelected = selected;
            }
        }
    }

    public static bool AreAllAvailableSelected(IEnumerable<FavoritesMedia> medias)
    {
        var hasAvailable = false;
        foreach (var media in medias)
        {
            if (media.IsUnavailable)
            {
                continue;
            }

            if (!media.IsSelected)
            {
                return false;
            }

            hasAvailable = true;
        }

        return hasAvailable;
    }

    public static IReadOnlyList<ContentDownloadItem> CreateDownloadItems(
        IEnumerable<FavoritesMedia> medias,
        bool onlySelected)
    {
        return medias
            .Where(media => !media.IsUnavailable && (!onlySelected || media.IsSelected))
            .Select(media => ContentDownloadItem.TryCreate(
                media.Bvid,
                media.IsSelected,
                media.Title))
            .OfType<ContentDownloadItem>()
            .ToArray();
    }
}
