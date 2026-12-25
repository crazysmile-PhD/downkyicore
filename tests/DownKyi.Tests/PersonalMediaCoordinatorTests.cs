using DownKyi.Core.BiliApi.History.Models;
using DownKyi.Services.Media;

namespace DownKyi.Tests;

public sealed class PersonalMediaCoordinatorTests
{
    [Fact]
    public async Task HistorySkipsFilteredPagesWhileTheCursorAdvances()
    {
        using var settings = new TestSettingsStore();
        var requests = new List<string>();
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) =>
            {
                requests.Add(request.RequestAddress);
                return Task.FromResult(requests.Count switch
                {
                    1 => """{"code":0,"data":{"cursor":{"max":10,"view_at":20},"list":[{"title":"note","history":{"business":"article"}}]}}""",
                    2 => """{"code":0,"data":{"cursor":{"max":11,"view_at":19},"list":[{"title":"video","history":{"business":"archive","bvid":"BV1test"}}]}}""",
                    _ => throw new InvalidOperationException("An extra page was requested.")
                });
            }
        };
        var coordinator = new PersonalMediaCoordinator(settings.Store, new TestNavigationService(), client);
        var page = await coordinator.LoadHistoryPageAsync(0, 0, 30, TestContext.Current.CancellationToken);
        Assert.Equal("video", Assert.Single(page.Medias).Title);
        Assert.Contains("max=10&view_at=20", requests[1], StringComparison.Ordinal);
        Assert.True(page.HasMore);
        Assert.Equal((11L, 19L), (page.NextMax, page.NextViewAt));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"max":10,"view_at":20}""")]
    public async Task HistoryDoesNotRepeatAPageWithoutAnAdvancingCursor(string cursor)
    {
        using var settings = new TestSettingsStore();
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (_, _) => Task.FromResult("""
                {"code":0,"data":{"cursor":CURSOR,"list":[{"title":"last","history":{"business":"pgc"}}]}}
                """.Replace("CURSOR", cursor, StringComparison.Ordinal))
        };
        var coordinator = new PersonalMediaCoordinator(settings.Store, new TestNavigationService(), client);
        var page = await coordinator.LoadHistoryPageAsync(10, 20, 30, TestContext.Current.CancellationToken);
        Assert.Equal("last", Assert.Single(page.Medias).Title);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task FilteredHistoryStopsIfTheServerCyclesBetweenCursors()
    {
        using var settings = new TestSettingsStore();
        var reads = 0;
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (_, _) => Task.FromResult(++reads switch
            {
                1 => """{"code":0,"data":{"cursor":{"max":30,"view_at":40},"list":[{"title":"post","history":{"business":"article"}}]}}""",
                2 => """{"code":0,"data":{"cursor":{"max":10,"view_at":20},"list":[{"title":"stream","history":{"business":"live"}}]}}""",
                _ => throw new InvalidOperationException("Following a repeated cursor.")
            })
        };
        var coordinator = new PersonalMediaCoordinator(settings.Store, new TestNavigationService(), client);
        var page = await coordinator.LoadHistoryPageAsync(10, 20, 30, TestContext.Current.CancellationToken);
        Assert.Empty(page.Medias);
        Assert.False(page.HasMore);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task PreCanceledToViewLoadDoesNotStartApiWork()
    {
        using var settings = new TestSettingsStore();
        var coordinator = new PersonalMediaCoordinator(
            settings.Store,
            new TestNavigationService(),
            new TestBilibiliApiClient());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.LoadToViewAsync(cancellation.Token));
    }

    [Fact]
    public async Task PreCanceledHistoryLoadDoesNotStartApiWork()
    {
        using var settings = new TestSettingsStore();
        var coordinator = new PersonalMediaCoordinator(
            settings.Store,
            new TestNavigationService(),
            new TestBilibiliApiClient());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.LoadHistoryPageAsync(0, 0, 30, cancellation.Token));
    }

    [Fact]
    public async Task HistoryMappingPreservesSupportedAddressAndNormalizesCover()
    {
        using var settings = new TestSettingsStore();
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (_, _) => Task.FromResult("""
                {"code":0,"data":{"cursor":{"max":10,"view_at":20},"list":[
                    {"title":"video","cover":"//example.invalid/cover.jpg","history":{"business":"archive","bvid":"BV1test"}}
                ]}}
                """)
        };
        var coordinator = new PersonalMediaCoordinator(settings.Store, new TestNavigationService(), client);

        var page = await coordinator.LoadHistoryPageAsync(0, 0, 30, TestContext.Current.CancellationToken);

        Assert.True(page.HasMore);
        Assert.Equal(10, page.NextMax);
        Assert.Equal(20, page.NextViewAt);
        var media = Assert.Single(page.Medias);
        Assert.Equal("https://www.bilibili.com/video/BV1test", media.Url);
        Assert.Equal("https://example.invalid/cover.jpg", media.Cover);
    }

    [Fact]
    public void HistoryMappingRejectsUnsupportedBusiness()
    {
        using var settings = new TestSettingsStore();
        var coordinator = new PersonalMediaCoordinator(settings.Store, new TestNavigationService(), new TestBilibiliApiClient());
        HistoryList[] items =
        [
            new() { Title = "article", History = new HistoryListHistory { Business = "article" } },
            new() { Title = string.Empty, History = new HistoryListHistory { Business = "archive" } }
        ];

        Assert.Empty(coordinator.MapHistoryPage(items, _ => throw new InvalidOperationException("No label expected."),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public void HistoryProgressReadsOnlyTheLabelsUsedOncePerPage()
    {
        using var settings = new TestSettingsStore();
        var coordinator = new PersonalMediaCoordinator(settings.Store, new TestNavigationService(), new TestBilibiliApiClient());
        var reads = new List<string>();
        string GetLabel(string key)
        {
            reads.Add(key);
            return key;
        }
        long[] progressValues = [-1, 0, 61, 72, 0, -1];
        var items = progressValues.Select(progress => new HistoryList
        {
            Title = "episode",
            Progress = progress,
            History = new HistoryListHistory { Business = "pgc" }
        }).ToArray();

        var page = coordinator.MapHistoryPage(items, GetLabel, TestContext.Current.CancellationToken);

        Assert.Equal(["HistoryFinished", "HistoryStarted", "HistoryWatch"], reads);
        Assert.Equal(["HistoryFinished", "HistoryStarted", "HistoryWatch 01:01", "HistoryWatch 01:12",
            "HistoryStarted", "HistoryFinished"], page.Select(item => item.Progress));
        reads.Clear();
        coordinator.MapHistoryPage([items[0]], GetLabel, TestContext.Current.CancellationToken);
        Assert.Equal(["HistoryFinished"], reads);
    }
}
