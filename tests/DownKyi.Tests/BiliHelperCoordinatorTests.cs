using DownKyi.Services.Toolbox;

namespace DownKyi.Tests;

public sealed class BiliHelperCoordinatorTests
{
    private readonly BiliHelperCoordinator _coordinator = new();

    [Theory]
    [InlineData(1)]
    [InlineData(170001)]
    [InlineData(455017605)]
    [InlineData(2251799813685247L)]
    public void VideoIdentifierConversionRoundTrips(long avid)
    {
        var bvid = _coordinator.ConvertAvidToBvid($"av{avid}");

        Assert.NotNull(bvid);
        Assert.Equal($"av{avid}", _coordinator.ConvertBvidToAvid(bvid));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-video-id")]
    [InlineData("BV17x411w7K0")]
    [InlineData("https://www.bilibili.com/video/BV17x411w7KI")]
    [InlineData("BV27x411w7KC")]
    [InlineData("BV1FFFFFFFFF")]
    [InlineData("av2251799813855249")]
    public void InvalidVideoIdentifierReturnsNull(string? input)
    {
        Assert.Null(_coordinator.ConvertAvidToBvid(input));
        Assert.Null(_coordinator.ConvertBvidToAvid(input));
    }

    [Fact]
    public async Task DanmakuLookupPreservesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => _coordinator.FindDanmakuSenderAsync("ffffffff", cancellation.Token));
    }
}
