using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DownKyi.CustomControl;

namespace DownKyi.Desktop.Tests;

public sealed class VideoFramePreviewEdgePanTests
{
    [AvaloniaFact]
    public void HoverNearAnEdgeMovesSlowlyAfterADelayAndStopsAtImageBounds()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 200), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = bitmap, IsZoomEnabled = true, MaskSourceKey = "video" };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            Show(window);
            preview.ChangeZoom(2);
            Render();
            var origin = preview.TranslatePoint(default, window)!.Value;
            var edge = origin + new Vector(preview.Bounds.Width - 2, preview.Bounds.Height / 2);
            window.MouseMove(edge, RawInputModifiers.None);
            Tick(preview);
            Assert.Equal(default, Pan(preview));
            ElapseDelay(preview);
            Tick(preview);
            Assert.InRange(Pan(preview).X, -4, -0.01);
            Assert.Equal(0, Pan(preview).Y);
            for (var i = 0; i < 300; i++) Tick(preview);
            var max = (200 * Math.Min(preview.Bounds.Width / 200, preview.Bounds.Height / 200) * 2 - preview.Bounds.Width) / 2;
            Assert.InRange(Pan(preview).X, -max - .001, -max + .001);
            var left = origin + new Vector(2, preview.Bounds.Height / 2);
            window.MouseMove(left, RawInputModifiers.None);
            ElapseDelay(preview);
            Tick(preview);
            Assert.True(Pan(preview).X > -max);
            var top = origin + new Vector(preview.Bounds.Width / 2, 2);
            window.MouseMove(top, RawInputModifiers.None);
            ElapseDelay(preview);
            Tick(preview);
            Assert.True(Pan(preview).Y > 0);
            var bottom = origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height - 2);
            window.MouseMove(bottom, RawInputModifiers.None);
            ElapseDelay(preview);
            Tick(preview);
            Assert.InRange(Pan(preview).Y, -.001, .001);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DrawingAndLeavingTheCanvasStopEdgeMovement()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 200), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = bitmap, IsZoomEnabled = true, MaskSourceKey = "video", MaskPaintingEnabled = true };
        var window = new Window { Width = 400, Height = 400, Content = new Border { Padding = new Thickness(15), Child = preview } };
        try
        {
            Show(window);
            preview.ChangeZoom(2);
            Render();
            var origin = preview.TranslatePoint(default, window)!.Value;
            var edge = origin + new Vector(preview.Bounds.Width - 2, preview.Bounds.Height / 2);
            window.MouseMove(edge, RawInputModifiers.None);
            ElapseDelay(preview);
            Tick(preview);
            var beforeDraw = Pan(preview);
            window.MouseDown(edge, MouseButton.Left);
            window.MouseMove(edge - new Vector(2, 2), RawInputModifiers.LeftMouseButton);
            ElapseDelay(preview);
            Tick(preview);
            Assert.Equal(beforeDraw, Pan(preview));
            window.MouseUp(edge - new Vector(2, 2), MouseButton.Left);
            Assert.NotNull(preview.GetPaintedMask());
            window.MouseMove(edge, RawInputModifiers.None);
            window.MouseMove(origin - new Vector(4, 0), RawInputModifiers.None);
            ElapseDelay(preview);
            Tick(preview);
            Assert.Equal(beforeDraw, Pan(preview));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void CenterAndUnzoomedCanvasStayStillAndDeactivationStopsMovement()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(200, 200), new Vector(96, 96));
        var preview = new VideoFramePreview { Source = bitmap, IsZoomEnabled = true };
        var window = new Window { Width = 400, Height = 400, Content = preview };
        try
        {
            Show(window);
            var origin = preview.TranslatePoint(default, window)!.Value;
            var edge = origin + new Vector(2, preview.Bounds.Height / 2);
            window.MouseMove(edge, RawInputModifiers.None);
            ElapseDelay(preview);
            Tick(preview);
            Assert.Equal(default, Pan(preview));
            preview.ChangeZoom(2);
            Render();
            window.MouseMove(origin + new Vector(preview.Bounds.Width / 2, preview.Bounds.Height / 2), RawInputModifiers.None);
            ElapseDelay(preview);
            Tick(preview);
            Assert.Equal(default, Pan(preview));
            window.MouseMove(edge, RawInputModifiers.None);
            ElapseDelay(preview);
            Method("EdgePanWindowDeactivated").Invoke(preview, new object?[] { null, EventArgs.Empty });
            Tick(preview);
            Assert.Equal(default, Pan(preview));
        }
        finally { window.Close(); }
    }

    private static Vector Pan(VideoFramePreview preview) => (Vector)Field("_pan").GetValue(preview)!;
    private static void ElapseDelay(VideoFramePreview preview) => Field("_edgePanEntered").SetValue(preview, Stopwatch.GetTimestamp() - Stopwatch.Frequency);
    private static void Tick(VideoFramePreview preview) => Method("EdgePanTick").Invoke(preview, new object?[] { null, EventArgs.Empty });
    private static FieldInfo Field(string name) => typeof(VideoFramePreview).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static MethodInfo Method(string name) => typeof(VideoFramePreview).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Show(Window window) { window.Show(); window.UpdateLayout(); Render(); }
    private static void Render() { AvaloniaHeadlessPlatform.ForceRenderTimerTick(1); Dispatcher.UIThread.RunJobs(); }
}
