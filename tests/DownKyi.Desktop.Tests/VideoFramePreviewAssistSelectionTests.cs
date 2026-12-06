using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DownKyi.CustomControl;

namespace DownKyi.Desktop.Tests;

public sealed class VideoFramePreviewAssistSelectionTests
{
    [AvaloniaFact]
    public void AssistedSelectionUsesImageCoordinatesAndPreservesExistingMaskAndRectangle()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        var preview = new VideoFramePreview
        {
            Source = bitmap,
            MaskSourceKey = "video",
            AssistSelectionEnabled = true,
            MaskPaintingEnabled = true,
            IsZoomEnabled = true,
            WatermarkRect = new Rect(3, 4, 5, 6)
        };
        var mask = new byte[200 * 100];
        mask[0] = 255;
        preview.SetPaintedMask(200, 100, mask);
        var window = new Window { Width = 400, Height = 300, Content = preview };
        try
        {
            Show(window);
            Rect? result = null;
            var calls = 0;
            var starts = 0;
            preview.AssistSelectionStarted += (_, _) => starts++;
            preview.AssistSelectionCompleted += (_, rect) => { result = rect; calls++; };
            var scale = Math.Min(preview.Bounds.Width / 200, preview.Bounds.Height / 100);
            var origin = preview.TranslatePoint(default, window)!.Value;
            var left = (preview.Bounds.Width - 200 * scale) / 2;
            var top = (preview.Bounds.Height - 100 * scale) / 2;
            var start = origin + new Vector(left + 130 * scale, top + 70 * scale);
            var end = origin + new Vector(left + 30 * scale, top + 20 * scale);
            window.MouseDown(start, MouseButton.Left);
            Assert.Equal(1, starts);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Assert.Equal(0, calls);
            window.MouseUp(end, MouseButton.Left);
            Assert.Equal(1, calls);
            var selected = Assert.IsType<Rect>(result);
            Assert.Equal(30, selected.X, 5);
            Assert.Equal(20, selected.Y, 5);
            Assert.Equal(100, selected.Width, 5);
            Assert.Equal(50, selected.Height, 5);
            Assert.Equal(new Rect(3, 4, 5, 6), preview.WatermarkRect);
            Assert.Equal(mask, preview.GetPaintedMask()!.Pixels);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TinyDragAndCancelledSelectionDoNotRaiseEvent()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = bitmap, AssistSelectionEnabled = true };
        var window = new Window { Width = 400, Height = 300, Content = preview };
        try
        {
            Show(window);
            var count = 0;
            var starts = 0;
            preview.AssistSelectionStarted += (_, _) => starts++;
            preview.AssistSelectionCompleted += (_, _) => count++;
            var start = preview.TranslatePoint(new Point(preview.Bounds.Width / 2, preview.Bounds.Height / 2), window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            window.MouseUp(start, MouseButton.Left);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Vector(30, 30), RawInputModifiers.LeftMouseButton);
            preview.AssistSelectionEnabled = false;
            window.MouseUp(start + new Vector(30, 30), MouseButton.Left);
            Assert.Equal(2, starts);
            Assert.Equal(0, count);
            Assert.Null(preview.GetPaintedMask());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void PanGesturesTakePriorityOverAssistedSelection()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 100), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = bitmap, IsZoomEnabled = true, AssistSelectionEnabled = true };
        var window = new Window { Width = 400, Height = 300, Content = preview };
        try
        {
            Show(window);
            preview.ChangeZoom(2);
            Render();
            var count = 0;
            var starts = 0;
            preview.AssistSelectionStarted += (_, _) => starts++;
            preview.AssistSelectionCompleted += (_, _) => count++;
            var start = preview.TranslatePoint(new Point(preview.Bounds.Width / 2, preview.Bounds.Height / 2), window)!.Value;
            foreach (var (button, modifier) in new[]
                     {
                         (MouseButton.Right, RawInputModifiers.RightMouseButton),
                         (MouseButton.Middle, RawInputModifiers.MiddleMouseButton)
                     })
            {
                window.MouseDown(start, button);
                window.MouseMove(start + new Vector(30, 20), modifier);
                window.MouseUp(start + new Vector(30, 20), button);
            }
            preview.SetTemporaryPan(true);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Vector(20, 20), RawInputModifiers.LeftMouseButton);
            window.MouseUp(start + new Vector(20, 20), MouseButton.Left);
            preview.SetTemporaryPan(false);
            Assert.Equal(0, starts);
            Assert.Equal(0, count);
            Assert.Null(preview.GetPaintedMask());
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
