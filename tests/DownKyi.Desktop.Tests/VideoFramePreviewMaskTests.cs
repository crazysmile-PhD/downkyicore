using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DownKyi.CustomControl;

namespace DownKyi.Desktop.Tests;

public sealed class VideoFramePreviewMaskTests
{
    [AvaloniaFact]
    public void BrushAndEraserUseVideoPixelsAcrossZoomAndPan()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video-a",
            IsZoomEnabled = true,
            MaskPaintingEnabled = true,
            MaskBrushSize = 8
        };
        var window = new Window { Width = 400, Height = 300, Content = preview };
        try
        {
            Show(window);
            var scale = Math.Min(preview.Bounds.Width / 200, preview.Bounds.Height / 100);
            var left = (preview.Bounds.Width - 200 * scale) / 2;
            var top = (preview.Bounds.Height - 100 * scale) / 2;
            var origin = preview.TranslatePoint(default, window)!.Value;
            var start = origin + new Vector(left + 30 * scale, top + 50 * scale);
            var end = origin + new Vector(left + 80 * scale, top + 50 * scale);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            var first = Assert.IsType<PaintedMask>(preview.GetPaintedMask());
            Assert.Equal(255, first.Pixels[50 * first.Width + 55]);
            Assert.Equal(0, first.Pixels[30 * first.Width + 55]);
            // The returned buffer must not mutate the live selection.
            first.Pixels[50 * first.Width + 55] = 0;
            Assert.Equal(255, preview.GetPaintedMask()!.Pixels[50 * first.Width + 55]);

            preview.ChangeZoom(2);
            Render();
            var panStart = origin + new Vector(100, 100);
            var panEnd = panStart + new Vector(30, 0);
            window.MouseDown(panStart, MouseButton.Right);
            window.MouseMove(panEnd, RawInputModifiers.RightMouseButton);
            window.MouseUp(panEnd, MouseButton.Right);
            Render();
            var zoomedScale = scale * 2;
            var zoomedLeft = (preview.Bounds.Width - 200 * zoomedScale) / 2 + 30;
            var zoomedTop = (preview.Bounds.Height - 100 * zoomedScale) / 2;
            var eraser = origin + new Vector(zoomedLeft + 55 * zoomedScale, zoomedTop + 50 * zoomedScale);
            preview.MaskEraseEnabled = true;
            window.MouseDown(eraser, MouseButton.Left);
            window.MouseUp(eraser, MouseButton.Left);
            Assert.Equal(0, preview.GetPaintedMask()!.Pixels[50 * 200 + 55]);
            Assert.Equal(255, preview.GetPaintedMask()!.Pixels[50 * 200 + 40]);
            preview.ResetZoom();
            Assert.Equal(255, preview.GetPaintedMask()!.Pixels[50 * 200 + 40]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void VideoIdentityAndFrameDimensionsPreventMaskReuseOnAnotherVideo()
    {
        using var first = new WriteableBitmap(new PixelSize(40, 30), new Vector(96, 96));
        using var nextFrame = new WriteableBitmap(new PixelSize(40, 30), new Vector(96, 96));
        using var differentSize = new WriteableBitmap(new PixelSize(41, 30), new Vector(96, 96));
        using var preview = new VideoFramePreview { Source = first, MaskSourceKey = "video-a" };
        var pixels = new byte[40 * 30]; pixels[25] = 255;
        preview.SetPaintedMask(40, 30, pixels);
        pixels[25] = 0;
        preview.Source = nextFrame;
        Assert.Equal(255, preview.GetPaintedMask()!.Pixels[25]);
        Assert.Throws<ArgumentException>(() => preview.SetPaintedMask(41, 30, new byte[41 * 30]));
        preview.MaskSourceKey = "video-b";
        Assert.Null(preview.GetPaintedMask());
        preview.SetPaintedMask(40, 30, Enumerable.Repeat((byte)1, 40 * 30).ToArray());
        Assert.Equal(255, preview.GetPaintedMask()!.Pixels[0]);
        preview.Source = differentSize;
        Assert.Null(preview.GetPaintedMask());
        preview.MaskSourceKey = null;
        Assert.Throws<ArgumentException>(() => preview.SetPaintedMask(41, 30, new byte[41 * 30]));
    }

    [AvaloniaFact]
    public void ChangingVideoDuringStrokeCancelsItAndOutsideMovesCannotPaintNewVideo()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(100, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video-a",
            MaskPaintingEnabled = true,
            MaskBrushSize = 8
        };
        var window = new Window { Width = 300, Height = 300, Content = preview };
        try
        {
            Show(window);
            var origin = preview.TranslatePoint(default, window)!.Value;
            var center = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2);
            window.MouseDown(center, MouseButton.Left);
            Assert.NotNull(preview.GetPaintedMask());
            preview.MaskSourceKey = "video-b";
            window.MouseMove(origin + new Vector(preview.Bounds.Width - 1, preview.Bounds.Height - 1),
                RawInputModifiers.LeftMouseButton);
            window.MouseUp(center, MouseButton.Left);
            Assert.Null(preview.GetPaintedMask());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void StrokeCrossingImageBoundaryIsClippedToPixels()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(100, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video-a",
            MaskPaintingEnabled = true,
            MaskBrushSize = 10
        };
        var window = new Window { Width = 300, Height = 300, Content = preview };
        try
        {
            Show(window);
            var origin = preview.TranslatePoint(default, window)!.Value;
            var center = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2);
            window.MouseDown(center, MouseButton.Left);
            window.MouseMove(origin + new Vector(preview.Bounds.Width + 100, preview.Bounds.Height + 100),
                RawInputModifiers.LeftMouseButton);
            window.MouseUp(center, MouseButton.Left);
            var mask = Assert.IsType<PaintedMask>(preview.GetPaintedMask());
            Assert.Equal(10000, mask.Pixels.Length);
            Assert.Equal(255, mask.Pixels[^1]);
            preview.ClearPaintedMask();
            Assert.Null(preview.GetPaintedMask());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DisablingPaintingDuringStrokeFinishesItAndPreservesTheResult()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(100, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video-a",
            MaskPaintingEnabled = true,
            MaskBrushSize = 8
        };
        var window = new Window { Width = 300, Height = 300, Content = preview };
        try
        {
            Show(window);
            var origin = preview.TranslatePoint(default, window)!.Value;
            var center = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2);
            var end = origin + new Vector(preview.Bounds.Width - 10, preview.Bounds.Height - 10);
            var changes = 0;
            preview.PaintedMaskChanged += (_, _) => changes++;
            window.MouseDown(center, MouseButton.Left);
            preview.MaskPaintingEnabled = false;
            var before = preview.GetPaintedMask()!.Pixels;
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.Equal(before, preview.GetPaintedMask()!.Pixels);
            Assert.Equal(1, changes);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DetachingAndReattachingPreservesMaskAndAllowsFurtherPainting()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(100, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video-a",
            MaskPaintingEnabled = true,
            MaskBrushSize = 8
        };
        var window = new Window { Width = 300, Height = 300, Content = preview };
        try
        {
            Show(window);
            var pixels = new byte[10000]; pixels[5050] = 255;
            preview.SetPaintedMask(100, 100, pixels);
            window.Content = null;
            Render();
            window.Content = preview;
            window.UpdateLayout();
            Render();
            Assert.Equal(255, preview.GetPaintedMask()!.Pixels[5050]);
            var origin = preview.TranslatePoint(default, window)!.Value;
            var point = origin + new Vector(preview.Bounds.Width / 4, preview.Bounds.Height / 4);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.Equal(255, preview.GetPaintedMask()!.Pixels[2525]);
            Assert.Equal(255, preview.GetPaintedMask()!.Pixels[5050]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DisposingTwiceReleasesTheMaskAndRejectsNewPainting()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(20, 20), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = bitmap, MaskSourceKey = "video-a" };
        var pixels = new byte[400];
        pixels[42] = 255;
        preview.SetPaintedMask(20, 20, pixels);

        preview.Dispose();
        preview.Dispose();

        Assert.Null(preview.GetPaintedMask());
        Assert.Throws<ObjectDisposedException>(() => preview.SetPaintedMask(20, 20, pixels));
    }

    private static void Show(Window window)
    {
        window.Show();
        window.UpdateLayout();
        Render();
    }

    private static void Render()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
    }
}
