using DownKyi.Application.Desktop;
using DownKyi.Presentation;
using DownKyi.Services;
using DownKyi.ViewModels;
using ApiFavoritesMedia = DownKyi.Core.BiliApi.Favorites.Models.FavoritesMedia;

namespace DownKyi.Tests;

public sealed class FavoritesServiceTests
{
    [Fact]
    public void UnavailableMediaKeepsMetadataAndCannotOpenOrBeSelected()
    {
        using var settings = new TestSettingsStore();
        var navigation = new TestNavigationService();
        var service = new FavoritesService(
            settings.Store,
            navigation,
            new TestBilibiliApiClient());
        var source = new ApiFavoritesMedia
        {
            Id = 170001,
            Bvid = "BV17x411w7KC",
            Title = "原始标题（接口可用时）",
            Cover = "https://example.invalid/cover.jpg",
            Attr = 9,
            FavTime = 1_700_000_000
        };

        var mapped = Assert.Single(service.MapFavoritesMedia(
            [source],
            AppRoute.PublicFavorites,
            CancellationToken.None));
        mapped.IsSelected = true;
        mapped.TitleCommand.Execute(null);

        Assert.True(mapped.IsUnavailable);
        Assert.False(mapped.IsSelected);
        Assert.Equal(source.Title, mapped.Title);
        Assert.Equal(source.Cover, mapped.Cover);
        Assert.Empty(navigation.Requests);
    }

    [Fact]
    public void UnavailableMediaWithoutTitleGetsStatusFallback()
    {
        using var settings = new TestSettingsStore();
        var service = new FavoritesService(
            settings.Store,
            new TestNavigationService(),
            new TestBilibiliApiClient());

        var mapped = service.MapFavoritesMedia(
            [
                new ApiFavoritesMedia { Attr = 1 },
                new ApiFavoritesMedia { Attr = 1, Title = "original" },
                new ApiFavoritesMedia { Attr = 1, Title = " " }
            ],
            AppRoute.MyFavorites,
            CancellationToken.None);

        Assert.Equal([FavoritesService.UnavailableMediaTitle, "original", FavoritesService.UnavailableMediaTitle],
            mapped.Select(item => item.Title));
    }

    [Fact]
    public void SelectionAndDownloadsExcludeUnavailableMedia()
    {
        using var settings = new TestSettingsStore();
        var available = new FavoritesMedia(
            new TestNavigationService(),
            AppRoute.MyFavorites,
            settings.Store)
        {
            Bvid = "BV17x411w7KC"
        };
        var unavailable = new FavoritesMedia(
            new TestNavigationService(),
            AppRoute.MyFavorites,
            settings.Store)
        {
            Bvid = "BV1T6PQzQEUf",
            IsUnavailable = true
        };

        FavoritesSelectionPolicy.SetAllAvailableSelected([available, unavailable], selected: true);
        var download = Assert.Single(FavoritesSelectionPolicy.CreateDownloadItems([available, unavailable], onlySelected: false));

        Assert.True(available.IsSelected);
        Assert.False(unavailable.IsSelected);
        Assert.False(FavoritesSelectionPolicy.AreAllAvailableSelected([]));
        Assert.False(FavoritesSelectionPolicy.AreAllAvailableSelected([unavailable]));
        Assert.True(FavoritesSelectionPolicy.AreAllAvailableSelected([available, unavailable]));
        Assert.Equal(
            "BV17x411w7KC",
            Assert.IsType<DownKyi.Application.Media.BilibiliBvidInput>(download.Input).Bvid);
    }

    [Fact]
    public void SelectedFavoritesOmitUncheckedRowsAndInvalidInputs()
    {
        using var settings = new TestSettingsStore();
        var navigation = new TestNavigationService();
        FavoritesMedia[] rows =
        [
            new(navigation, AppRoute.MyFavorites, settings.Store) { Bvid = "BV1T6PQzQEUf", Title = "first" },
            new(navigation, AppRoute.MyFavorites, settings.Store) { Bvid = "invalid", IsSelected = true },
            new(navigation, AppRoute.MyFavorites, settings.Store) { Bvid = "BV17x411w7KC", Title = "last", IsSelected = true }
        ];

        Assert.False(FavoritesSelectionPolicy.AreAllAvailableSelected(rows));
        Assert.Equal("last", Assert.Single(FavoritesSelectionPolicy.CreateDownloadItems(rows, onlySelected: true)).DisplayName);
        Assert.Equal(["first", "last"], FavoritesSelectionPolicy.CreateDownloadItems(rows, onlySelected: false)
            .Select(item => item.DisplayName));

        FavoritesSelectionPolicy.SetAllAvailableSelected(rows, selected: false);
        Assert.Empty(FavoritesSelectionPolicy.CreateDownloadItems(rows, onlySelected: true));
    }
}
