using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DownKyi.CustomControl;

namespace DownKyi.Desktop.Tests;

public sealed class VideoFramePreviewKeyboardPanTests
{
    [AvaloniaFact]
    public void WasdPansInTheRequestedDirectionAndStopsOnRelease()
    {
        using var image = new WriteableBitmap(new PixelSize(200, 200), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = image, IsZoomEnabled = true };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            Show(window);
            Assert.False(preview.SetKeyboardPanKey(Key.A, true));
            preview.ChangeZoom(2);
            Render();
            Assert.True(preview.SetKeyboardPanKey(Key.A, true));
            Assert.True(Pan(preview).X > 0);
            var first = Pan(preview);
            Assert.True(preview.SetKeyboardPanKey(Key.A, true));
            Assert.Equal(first, Pan(preview));
            Tick(preview);
            Assert.True(Pan(preview).X > first.X);
            Assert.True(preview.SetKeyboardPanKey(Key.A, false));
            var stopped = Pan(preview);
            Tick(preview);
            Assert.Equal(stopped, Pan(preview));
            Assert.False(preview.SetKeyboardPanKey(Key.A, false));

            Assert.True(preview.SetKeyboardPanKey(Key.D, true));
            Assert.True(Pan(preview).X < stopped.X);
            Assert.True(preview.SetKeyboardPanKey(Key.D, false));
            Assert.True(preview.SetKeyboardPanKey(Key.W, true));
            Assert.True(Pan(preview).Y > 0);
            Assert.True(preview.SetKeyboardPanKey(Key.W, false));
            Assert.True(preview.SetKeyboardPanKey(Key.S, true));
            Assert.Equal(0, Pan(preview).Y);
            Assert.True(preview.SetKeyboardPanKey(Key.S, false));
            Assert.False(preview.SetKeyboardPanKey(Key.Q, true));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DrawingDisablesHeldAndNewKeyboardMovement()
    {
        using var image = new WriteableBitmap(new PixelSize(200, 200), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = image, IsZoomEnabled = true, MaskPaintingEnabled = true, MaskSourceKey = "video" };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            Show(window);
            preview.ChangeZoom(2);
            Render();
            var origin = preview.TranslatePoint(default, window)!.Value;
            var center = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2);
            window.MouseMove(center, RawInputModifiers.None);
            Assert.True(preview.SetKeyboardPanKey(Key.D, true));
            var before = Pan(preview);
            window.MouseDown(center, MouseButton.Left);
            Assert.False(preview.SetKeyboardPanKey(Key.D, true));
            Tick(preview);
            Assert.Equal(before, Pan(preview));
            window.MouseMove(center + new Vector(5, 5), RawInputModifiers.LeftMouseButton);
            window.MouseUp(center + new Vector(5, 5), MouseButton.Left);
            Assert.NotNull(preview.GetPaintedMask());
            Assert.False(preview.SetKeyboardPanKey(Key.D, false));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MovingThePointerToAnEdgeWhileHoldingAKeyDoesNotStartEdgePanning()
    {
        using var image = new WriteableBitmap(new PixelSize(200, 200), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = image, IsZoomEnabled = true };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            Show(window);
            preview.ChangeZoom(2);
            Render();
            var origin = preview.TranslatePoint(default, window)!.Value;
            var center = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2);
            window.MouseMove(center, RawInputModifiers.None);
            Assert.True(preview.SetKeyboardPanKey(Key.W, true));
            window.MouseMove(origin + new Vector(preview.Bounds.Width - 2, preview.Bounds.Height / 2), RawInputModifiers.None);
            Assert.Equal(default, (Vector)Field("_edgePanVelocity").GetValue(preview)!);
            var before = Pan(preview);
            Method("EdgePanTick").Invoke(preview, new object?[] { null, EventArgs.Empty });
            Assert.Equal(before, Pan(preview));
            Tick(preview);
            Assert.Equal(before.X, Pan(preview).X);
            Assert.True(Pan(preview).Y > before.Y);
            Assert.True(preview.SetKeyboardPanKey(Key.W, false));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DeactivationAndResetStopHeldKeys()
    {
        using var image = new WriteableBitmap(new PixelSize(200, 200), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = image, IsZoomEnabled = true };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            Show(window);
            preview.ChangeZoom(2);
            Render();
            Assert.True(preview.SetKeyboardPanKey(Key.W, true));
            Deactivate(preview);
            var stopped = Pan(preview);
            Tick(preview);
            Assert.Equal(stopped, Pan(preview));
            Assert.False(preview.SetKeyboardPanKey(Key.W, false));
            Assert.True(preview.SetKeyboardPanKey(Key.A, true));
            preview.ResetZoom();
            Tick(preview);
            Assert.Equal(default, Pan(preview));
            Assert.False(preview.SetKeyboardPanKey(Key.A, false));
        }
        finally { window.Close(); }
    }

    private static Vector Pan(VideoFramePreview preview) => (Vector)Field("_pan").GetValue(preview)!;
    private static void Tick(VideoFramePreview preview) => Method("KeyboardPanTick").Invoke(preview, new object?[] { null, EventArgs.Empty });
    private static void Deactivate(VideoFramePreview preview) => Method("EdgePanWindowDeactivated").Invoke(preview, new object?[] { null, EventArgs.Empty });
    private static FieldInfo Field(string name) => typeof(VideoFramePreview).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static MethodInfo Method(string name) => typeof(VideoFramePreview).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Show(Window window) { window.Show(); window.UpdateLayout(); Render(); }
    private static void Render() { AvaloniaHeadlessPlatform.ForceRenderTimerTick(1); Dispatcher.UIThread.RunJobs(); }
}
