using DownKyi.CustomControl;

namespace DownKyi.Desktop.Tests;

public sealed class WatermarkAssistTests
{
    [Theory]
    [InlineData(2000, 2000, true)]
    [InlineData(2001, 2000, false)]
    [InlineData(2, 2000, false)]
    [InlineData(int.MaxValue, int.MaxValue, false)]
    public void SupportedRegionUsesTheDetectorLimit(int width, int height, bool expected) =>
        Assert.Equal(expected, WatermarkAssist.IsSupportedRegion(width, height));

    [Fact]
    public void CancellationStopsDetectionBeforeAllocatingWorkingBuffers()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        var image = Image(40, 30, 80);

        Assert.Throws<OperationCanceledException>(() =>
            WatermarkAssist.Detect(image, 40, 30, 160, 0, 0, 40, 30, cancellation.Token));
    }

    [Fact]
    public void FindsLightStrokesAndNeverSelectsOutsideTheUserRectangle()
    {
        const int width = 80, height = 50, stride = width * 4;
        var image = Image(width, height, 80);
        Fill(image, width, 22, 15, 4, 17, 225);
        Fill(image, width, 40, 15, 4, 17, 225);
        Fill(image, width, 60, 15, 4, 17, 225);

        var mask = WatermarkAssist.Detect(image, width, height, stride, 15, 8, 40, 30, TestContext.Current.CancellationToken);

        Assert.NotNull(mask);
        Assert.Equal(255, mask[20 * width + 23]);
        Assert.Equal(255, mask[20 * width + 41]);
        Assert.Equal(0, mask[20 * width + 61]);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (x < 15 || x >= 55 || y < 8 || y >= 38) Assert.Equal(0, mask[y * width + x]);
    }

    [Fact]
    public void UniformFrameAndIsolatedNoiseProduceNoSelection()
    {
        const int width = 40, height = 30;
        var image = Image(width, height, 80);
        Fill(image, width, 20, 15, 1, 1, 255);
        Assert.Null(WatermarkAssist.Detect(image, width, height, width * 4, 0, 0, width, height, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void SelectionDoesNotExpandAcrossAnAdjacentUnselectedPixel()
    {
        const int width = 80, height = 50;
        var image = Image(width, height, 80);
        Fill(image, width, 22, 15, 4, 17, 225);

        var mask = WatermarkAssist.Detect(image, width, height, width * 4, 15, 8, 30, 30, TestContext.Current.CancellationToken);

        Assert.NotNull(mask);
        Assert.Equal(255, mask[20 * width + 22]);
        Assert.Equal(0, mask[20 * width + 21]);
    }

    [Fact]
    public void ClipsSelectionAndRejectsInvalidBuffers()
    {
        var image = Image(40, 30, 90);
        Fill(image, 40, 2, 5, 4, 15, 230);
        var mask = WatermarkAssist.Detect(image, 40, 30, 160, -10, 0, 25, 30, TestContext.Current.CancellationToken);
        Assert.NotNull(mask);
        Assert.Equal(255, mask[10 * 40 + 3]);
        Assert.Null(WatermarkAssist.Detect(image, 40, 30, 159, 0, 0, 20, 20, TestContext.Current.CancellationToken));
        Assert.Null(WatermarkAssist.Detect(image, 40, 30, 160, int.MaxValue, 0, 30, 20, TestContext.Current.CancellationToken));
    }

    private static byte[] Image(int width, int height, byte intensity)
    {
        var result = new byte[width * height * 4];
        Fill(result, width, 0, 0, width, height, intensity);
        return result;
    }

    private static void Fill(byte[] image, int width, int x, int y, int w, int h, byte intensity)
    {
        for (var row = y; row < y + h; row++)
            for (var col = x; col < x + w; col++)
            {
                var p = (row * width + col) * 4;
                image[p] = intensity;
                image[p + 1] = intensity;
                image[p + 2] = intensity;
                image[p + 3] = 255;
            }
    }
}
