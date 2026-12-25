using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Desktop;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.History;
using DownKyi.Core.BiliApi.History.Models;
using DownKyi.Core.Utils;
using DownKyi.Images;
using DownKyi.Presentation;
using DownKyi.Utils;

namespace DownKyi.Services.Media;

internal sealed record HistoryPageSnapshot(
    IReadOnlyList<HistoryMedia> Medias,
    long NextMax,
    long NextViewAt,
    bool HasMore);

internal interface IPersonalMediaCoordinator
{
    Task<IReadOnlyList<ToViewMedia>> LoadToViewAsync(CancellationToken cancellationToken);

    Task<HistoryPageSnapshot> LoadHistoryPageAsync(
        long max,
        long viewAt,
        int pageSize,
        CancellationToken cancellationToken);
}

internal sealed class PersonalMediaCoordinator : IPersonalMediaCoordinator
{
    private readonly ISettingsStore _settingsStore;
    private readonly IAppNavigationService _navigationService;
    private readonly IBilibiliApiClient _client;

    public PersonalMediaCoordinator(
        ISettingsStore settingsStore,
        IAppNavigationService navigationService,
        IBilibiliApiClient client)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<IReadOnlyList<ToViewMedia>> LoadToViewAsync(
        CancellationToken cancellationToken)
    {
        var items = await _client.GetToViewAsync(cancellationToken).ConfigureAwait(false);
        if (items == null || items.Count == 0)
        {
            return Array.Empty<ToViewMedia>();
        }

        var result = new List<ToViewMedia>(items.Count);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(new ToViewMedia(
                _navigationService,
                AppRoute.MyToViewVideo,
                _settingsStore)
            {
                Aid = item.Aid,
                Bvid = item.Bvid,
                UpMid = item.Owner?.Mid ?? -1,
                Cover = NormalizeImageAddress(item.Pic),
                Title = item.Title,
                UpName = item.Owner?.Name ?? string.Empty,
                UpHeader = item.Owner?.Face ?? string.Empty
            });
        }

        return result;
    }

    public async Task<HistoryPageSnapshot> LoadHistoryPageAsync(
        long max,
        long viewAt,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<(long Max, long ViewAt)> { (max, viewAt) };
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await _client.GetHistoryAsync(
                max, viewAt, pageSize, cancellationToken: cancellationToken).ConfigureAwait(false);
            var medias = MapHistoryPage(response?.List, DictionaryResource.GetString, cancellationToken);
            var next = (Max: response?.Cursor?.Max ?? 0, ViewAt: response?.Cursor?.ViewAt ?? 0);
            var hasMore = response?.List is { Count: > 0 } && next != default && visited.Add(next);
            if (medias.Count > 0 || !hasMore)
            {
                return new HistoryPageSnapshot(medias, next.Max, next.ViewAt, hasMore);
            }

            (max, viewAt) = next;
        }
    }

    internal IReadOnlyList<HistoryMedia> MapHistoryPage(
        IReadOnlyList<HistoryList>? items,
        Func<string, string> getString,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(getString);
        if (items == null || items.Count == 0)
        {
            return [];
        }

        string? finished = null;
        string? started = null;
        string? watched = null;
        var medias = new List<HistoryMedia>(items.Count);
        foreach (var history in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (history?.History == null || history.History.Business is not ("archive" or "pgc")
                || string.IsNullOrEmpty(history.Title))
            {
                continue;
            }

            var archive = history.History.Business == "archive";
            medias.Add(new HistoryMedia(_navigationService, AppRoute.MyHistory, _settingsStore)
            {
                Business = history.History.Business,
                Bvid = history.History.Bvid ?? string.Empty,
                Url = archive ? $"https://www.bilibili.com/video/{history.History.Bvid}" : history.Address,
                UpMid = history.AuthorMid,
                Cover = string.IsNullOrEmpty(history.Cover)
                    ? "avares://DownKyi.Desktop/Resources/video-placeholder.png"
                    : NormalizeImageAddress(history.Cover),
                Title = history.Title,
                SubTitle = history.ShowTitle ?? string.Empty,
                Duration = history.Duration,
                TagName = history.TagName ?? string.Empty,
                Partdesc = history.NewDesc ?? string.Empty,
                Progress = history.Progress switch
                {
                    -1 => finished ??= getString("HistoryFinished"),
                    0 => started ??= getString("HistoryStarted"),
                    _ => $"{watched ??= getString("HistoryWatch")} {Format.FormatDuration3(history.Progress)}"
                },
                Platform = GetPlatformIcon(history.History.Dt),
                UpName = history.AuthorFace != null ? history.AuthorName ?? string.Empty : string.Empty,
                UpHeader = history.AuthorFace ?? string.Empty,
                PartdescVisibility = !string.IsNullOrEmpty(history.NewDesc),
                UpAndTagVisibility = archive
            });
        }

        return medias;
    }

    private static string NormalizeImageAddress(string address)
    {
        return address.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? address
            : $"https:{address}";
    }

    private static VectorImage? GetPlatformIcon(int deviceType)
    {
        return deviceType switch
        {
            1 or 3 or 5 or 7 => NormalIcon.Current.PlatformMobile,
            2 => NormalIcon.Current.PlatformPC,
            4 or 6 => NormalIcon.Current.PlatformIpad,
            33 => NormalIcon.Current.PlatformTV,
            _ => null
        };
    }
}
