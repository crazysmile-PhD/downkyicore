using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DownKyi.CustomControl;

namespace DownKyi.Desktop.Tests;

public sealed class VideoFramePreviewPanTests
{
    [AvaloniaFact]
    public void ConsecutiveZoomCommandsBeforeRenderKeepTheSameVideoPixelAtTheCenter()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        using var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video",
            IsZoomEnabled = true,
            MaskPaintingEnabled = true,
            MaskBrushSize = 4
        };
        var window = new Window { Width = 400, Height = 300, Content = preview };
        try
        {
            Show(window);
            preview.ChangeZoom(2);
            preview.ChangeZoom(1.25);
            Render();
            var center = preview.TranslatePoint(new Point(preview.Bounds.Width / 2, preview.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            var result = Assert.IsType<PaintedMask>(preview.GetPaintedMask());
            Assert.Equal(255, result.Pixels[50 * 200 + 100]);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void RightAndMiddleButtonsPanWhileBrushIsEnabled()
    {
        foreach (var (button, modifier) in new[]
                 {
                     (MouseButton.Right, RawInputModifiers.RightMouseButton),
                     (MouseButton.Middle, RawInputModifiers.MiddleMouseButton)
                 })
        {
            using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
            var preview = new VideoFramePreview
            {
                Source = bitmap,
                MaskSourceKey = "video",
                IsZoomEnabled = true,
                MaskPaintingEnabled = true,
                MaskBrushSize = 4
            };
            var window = new Window { Width = 400, Height = 300, Content = preview };
            try
            {
                Show(window); preview.ChangeZoom(2); Render();
                var origin = preview.TranslatePoint(default, window)!.Value;
                var center = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2);
                window.MouseDown(center, button);
                window.MouseMove(center + new Vector(40, 20), modifier);
                window.MouseUp(center + new Vector(40, 20), button);
                Assert.Null(preview.GetPaintedMask());
                Render();
                window.MouseDown(center, MouseButton.Left);
                window.MouseUp(center, MouseButton.Left);
                var result = Assert.IsType<PaintedMask>(preview.GetPaintedMask());
                var scale = Math.Min(preview.Bounds.Width / 200, preview.Bounds.Height / 100) * 2;
                var x = (int)Math.Floor(100 - 40 / scale);
                var y = (int)Math.Floor(50 - 20 / scale);
                Assert.Equal(255, result.Pixels[y * 200 + x]);
                Assert.Equal(0, result.Pixels[50 * 200 + 100]);
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaFact]
    public void WheelZoomKeepsImagePointUnderPointerWhileBrushIsEnabled()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video",
            IsZoomEnabled = true,
            MaskPaintingEnabled = true,
            MaskBrushSize = 4
        };
        var window = new Window { Width = 400, Height = 300, Content = preview };
        try
        {
            Show(window); preview.ChangeZoom(2); Render();
            var origin = preview.TranslatePoint(default, window)!.Value;
            var anchor = origin + new Vector(preview.Bounds.Width / 2 + 20, preview.Bounds.Height / 2 + 10);
            var scale = Math.Min(preview.Bounds.Width / 200, preview.Bounds.Height / 100) * 2;
            var x = (int)Math.Floor(100 + 20 / scale);
            var y = (int)Math.Floor(50 + 10 / scale);
            window.MouseWheel(anchor, new Vector(0, 1), RawInputModifiers.None);
            Render();
            window.MouseDown(anchor, MouseButton.Left);
            window.MouseUp(anchor, MouseButton.Left);
            var result = Assert.IsType<PaintedMask>(preview.GetPaintedMask());
            Assert.Equal(255, result.Pixels[y * 200 + x]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void HandToolMovesImageInsteadOfPaintingAndPreservesVideoCoordinates()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video",
            IsZoomEnabled = true,
            MaskPaintingEnabled = true,
            IsPanMode = true,
            MaskBrushSize = 4,
            ShowWatermarkRect = false
        };
        var window = new Window { Width = 400, Height = 300, Content = preview };
        try
        {
            Show(window);
            preview.ChangeZoom(2);
            Render();
            var origin = preview.TranslatePoint(default, window)!.Value;
            var center = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2);
            var destination = center + new Vector(40, 20);
            window.MouseDown(center, MouseButton.Left);
            window.MouseMove(destination, RawInputModifiers.LeftMouseButton);
            window.MouseUp(destination, MouseButton.Left);
            Assert.Null(preview.GetPaintedMask());
            preview.IsPanMode = false;
            Render();
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            var result = Assert.IsType<PaintedMask>(preview.GetPaintedMask());
            var scale = Math.Min(preview.Bounds.Width / 200, preview.Bounds.Height / 100) * 2;
            var expectedX = (int)Math.Floor(100 - 40 / scale);
            var expectedY = (int)Math.Floor(50 - 20 / scale);
            Assert.Equal(255, result.Pixels[expectedY * 200 + expectedX]);
            Assert.Equal(0, result.Pixels[50 * 200 + 100]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TemporaryPanTakesPriorityOverBrushAndReturnsToBrushOnRelease()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video",
            IsZoomEnabled = true,
            MaskPaintingEnabled = true,
            MaskBrushSize = 6
        };
        var window = new Window { Width = 400, Height = 300, Content = preview };
        try
        {
            Show(window); preview.ChangeZoom(2); Render();
            var origin = preview.TranslatePoint(default, window)!.Value;
            var center = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2);
            preview.SetTemporaryPan(true);
            window.MouseDown(center, MouseButton.Left);
            window.MouseMove(center + new Vector(30, 10), RawInputModifiers.LeftMouseButton);
            preview.SetTemporaryPan(false);
            window.MouseUp(center + new Vector(30, 10), MouseButton.Left);
            Assert.Null(preview.GetPaintedMask());
            Render();
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Assert.NotNull(preview.GetPaintedMask());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void RectangleDragCommitsOnceAfterPointerRelease()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(100, 100), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = bitmap, WatermarkRect = new Rect(20, 20, 20, 20), IsZoomEnabled = true };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            Show(window);
            var changes = 0;
            preview.PropertyChanged += (_, args) => { if (args.Property == VideoFramePreview.WatermarkRectProperty) changes++; };
            var scale = Math.Min(preview.Bounds.Width / 100, preview.Bounds.Height / 100);
            var left = (preview.Bounds.Width - 100 * scale) / 2;
            var top = (preview.Bounds.Height - 100 * scale) / 2;
            var origin = preview.TranslatePoint(default, window)!.Value;
            var start = origin + new Vector(left + 30 * scale, top + 30 * scale);
            window.MouseDown(start, MouseButton.Left);
            for (var i = 1; i <= 20; i++) window.MouseMove(start + new Vector(i, i), RawInputModifiers.LeftMouseButton);
            Assert.Equal(0, changes);
            Assert.Equal(new Rect(20, 20, 20, 20), preview.WatermarkRect);
            window.MouseUp(start + new Vector(20, 20), MouseButton.Left);
            Assert.Equal(1, changes);
            Assert.True(preview.WatermarkRect!.Value.X > 20);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LongDiagonalBrushStrokeIsContinuous()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(1920, 1080), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = bitmap, MaskSourceKey = "video", MaskPaintingEnabled = true, MaskBrushSize = 12 };
        var window = new Window { Width = 960, Height = 540, Content = preview };
        try
        {
            Show(window);
            var scale = Math.Min(preview.Bounds.Width / 1920, preview.Bounds.Height / 1080);
            var left = (preview.Bounds.Width - 1920 * scale) / 2;
            var top = (preview.Bounds.Height - 1080 * scale) / 2;
            var origin = preview.TranslatePoint(default, window)!.Value;
            var start = origin + new Vector(left + 100 * scale, top + 100 * scale);
            var end = origin + new Vector(left + 1700 * scale, top + 900 * scale);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            var result = Assert.IsType<PaintedMask>(preview.GetPaintedMask());
            for (var i = 1; i < 10; i++)
            {
                var x = 100 + 160 * i;
                var y = 100 + 80 * i;
                Assert.Equal(255, result.Pixels[y * 1920 + x]);
            }
            Assert.Equal(0, result.Pixels[800 * 1920 + 200]);
        }
        finally { window.Close(); }
    }

    private static void Show(Window window)
    {
        window.Show(); window.UpdateLayout(); Render();
    }

    private static void Render()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
    }
}
