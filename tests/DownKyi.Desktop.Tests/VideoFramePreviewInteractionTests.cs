using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DownKyi.CustomControl;

namespace DownKyi.Desktop.Tests;

public sealed class VideoFramePreviewInteractionTests
{
    [AvaloniaFact]
    public void DrawingToVideoEdgesKeepsIntegerSelectionInsideEveryEdge()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(100, 100), new Vector(192, 192));
        var preview = new VideoFramePreview { Source = bitmap, WatermarkRect = new Rect(30, 30, 20, 20) };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            window.Show();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            var scale = Math.Min(preview.Bounds.Width / 100, preview.Bounds.Height / 100);
            var left = (preview.Bounds.Width - 100 * scale) / 2;
            var top = (preview.Bounds.Height - 100 * scale) / 2;
            var origin = preview.TranslatePoint(default, window)!.Value;
            var start = origin + new Vector(left + 0.2 * scale, top + 0.2 * scale);
            var end = origin + new Vector(left + 99.8 * scale, top + 99.8 * scale);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);

            Assert.Equal(new Rect(1, 1, 98, 98), preview.WatermarkRect);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void PaintedMaskUsesVideoPixelsEvenWhenTheBitmapDpiDiffers()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(100, 100), new Vector(192, 192));
        var preview = new VideoFramePreview { Source = bitmap, MaskSourceKey = "video", MaskPaintingEnabled = true, MaskBrushSize = 4 };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            window.Show();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            var scale = Math.Min(preview.Bounds.Width / 100, preview.Bounds.Height / 100);
            var left = (preview.Bounds.Width - 100 * scale) / 2;
            var top = (preview.Bounds.Height - 100 * scale) / 2;
            var origin = preview.TranslatePoint(default, window)!.Value;
            var point = origin + new Vector(left + 75 * scale, top + 75 * scale);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            var mask = Assert.IsType<PaintedMask>(preview.GetPaintedMask());
            Assert.Equal(100, mask.Width);
            Assert.Equal(100, mask.Height);
            Assert.Equal(255, mask.Pixels[75 * 100 + 75]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ReplacingAFrameKeepsZoomUntilTheVideoDimensionsChange()
    {
        using var first = new WriteableBitmap(new PixelSize(540, 960), new Vector(96, 96));
        using var next = new WriteableBitmap(new PixelSize(540, 960), new Vector(96, 96));
        using var differentSize = new WriteableBitmap(new PixelSize(720, 1280), new Vector(96, 96));
        var selection = new Rect(20, 20, 100, 100);
        var preview = new VideoFramePreview
        {
            Source = first,
            WatermarkRect = selection,
            IsZoomEnabled = true
        };
        var window = new Window { Width = 600, Height = 800, Content = preview };
        try
        {
            window.Show();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            preview.ChangeZoom(2);
            preview.Source = next;
            Assert.Equal(2, preview.ZoomFactor);
            Assert.Equal(selection, preview.WatermarkRect);
            preview.Source = differentSize;
            Assert.Equal(1, preview.ZoomFactor);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void DrawingAndZoomingKeepSelectionInOriginalVideoCoordinates()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(540, 960), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            WatermarkRect = new Rect(20, 20, 100, 100),
            IsZoomEnabled = true
        };
        var window = new Window { Width = 600, Height = 800, Content = preview };
        try
        {
            window.Show();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            var scale = Math.Min(preview.Bounds.Width / 540, preview.Bounds.Height / 960);
            var left = (preview.Bounds.Width - 540 * scale) / 2;
            var top = (preview.Bounds.Height - 960 * scale) / 2;
            var origin = preview.TranslatePoint(default, window)!.Value;
            var start = origin + new Vector(left + 400 * scale, top + 800 * scale);
            var end = origin + new Vector(left + 500 * scale, top + 850 * scale);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);

            var selection = Assert.IsType<Rect>(preview.WatermarkRect);
            Assert.Equal(400, selection.X, 1.5);
            Assert.Equal(800, selection.Y, 1.5);
            Assert.Equal(100, selection.Width, 1.5);
            Assert.Equal(50, selection.Height, 1.5);

            preview.ChangeZoom(2);
            Assert.Equal(2, preview.ZoomFactor);
            Assert.Equal(selection, preview.WatermarkRect);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();

            var panStart = origin + new Vector(100, 100);
            var panEnd = panStart + new Vector(50, 60);
            window.MouseDown(panStart, MouseButton.Right);
            window.MouseMove(panEnd, RawInputModifiers.RightMouseButton);
            window.MouseUp(panEnd, MouseButton.Right);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();

            var zoomedScale = scale * 2;
            var zoomedLeft = (preview.Bounds.Width - 540 * zoomedScale) / 2 + 50;
            var zoomedTop = (preview.Bounds.Height - 960 * zoomedScale) / 2 + 60;
            var zoomedStart = origin + new Vector(zoomedLeft + 200 * zoomedScale, zoomedTop + 400 * zoomedScale);
            var zoomedEnd = origin + new Vector(zoomedLeft + 250 * zoomedScale, zoomedTop + 450 * zoomedScale);
            window.MouseDown(zoomedStart, MouseButton.Left);
            window.MouseMove(zoomedEnd, RawInputModifiers.LeftMouseButton);
            window.MouseUp(zoomedEnd, MouseButton.Left);
            var zoomedSelection = Assert.IsType<Rect>(preview.WatermarkRect);
            Assert.Equal(200, zoomedSelection.X, 1.5);
            Assert.Equal(400, zoomedSelection.Y, 1.5);
            Assert.Equal(50, zoomedSelection.Width, 1.5);
            Assert.Equal(50, zoomedSelection.Height, 1.5);

            preview.ResetZoom();
            Assert.Equal(1, preview.ZoomFactor);
            Assert.Equal(zoomedSelection, preview.WatermarkRect);
        }
        finally
        {
            window.Close();
        }
    }
}
