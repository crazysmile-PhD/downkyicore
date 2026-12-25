using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DownKyi.Application.Desktop;
using DownKyi.CustomControl;
using DownKyi.ViewModels.Toolbox;
using DownKyi.Views.Toolbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class DelogoPreviewToolModeTests
{
    [AvaloniaFact]
    public async Task ReplayAfterTheLastFrameFallsBackStartsAtTheBeginning()
    {
        if (Environment.GetEnvironmentVariable("DOWNKYI_REQUIRE_LIBVLC_SMOKE") != "1")
            Assert.Skip("Set DOWNKYI_REQUIRE_LIBVLC_SMOKE=1 to run the native playback smoke test.");
        DesktopTestResources.EnsureProductThemeResources();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("downkyi-replay-");
        try
        {
            var raw = Path.Combine(folder.FullName, "input.rgb");
            var video = Path.Combine(folder.FullName, "input.mp4");
            await File.WriteAllBytesAsync(raw, new byte[128 * 72 * 3 * 30], token).ConfigureAwait(true);
            await DelogoLibVlcPlaybackSmokeTests.EncodeVideoAsync(raw, video, token).ConfigureAwait(true);
            using var bitmap = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(128, 72), new Vector(96, 96));
            using var stream = new MemoryStream();
            bitmap.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            var frame = stream.ToArray();
            var lastFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<MemoryStream> ReadFrame(string _, TimeSpan at, CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                if (at.TotalMilliseconds >= 2000) throw new InvalidOperationException("No frame at EOF.");
                if (at.TotalMilliseconds == 1990) lastFrame.TrySetResult();
                return Task.FromResult(new MemoryStream(frame, writable: false));
            }

            using var model = new DelogoViewModel(new InteractionStub(), new FilePickerStub(), ReadFrame,
                (_, _, _, _, _, _, _, _) => Task.FromResult(true), NullLogger<DelogoViewModel>.Instance);
            await model.LoadDroppedVideoAsync(video).ConfigureAwait(true);
            var window = new DelogoPreviewWindow { DataContext = model, Width = 1000, Height = 720 };
            try
            {
                window.Show();
                var button = window.FindControl<Button>("PlayPauseButton")!;
                var timeline = window.FindControl<Slider>("Timeline")!;
                async Task WaitForSessionAsync()
                {
                    while (!button.IsEnabled)
                        await Task.Delay(20, token).ConfigureAwait(true);
                }
                await WaitForSessionAsync().ConfigureAwait(true);
                Assert.Equal(2000, timeline.Maximum);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await lastFrame.Task.WaitAsync(token).ConfigureAwait(true);
                Assert.Equal(1990, timeline.Value);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForSessionAsync().ConfigureAwait(true);
                Assert.InRange(timeline.Value, 0, 1000);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static readonly byte[] Frame = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jCeoAAAAASUVORK5CYII=");

    [AvaloniaFact]
    public async Task StartingAnotherAssistDragCancelsThePendingSelectionBeforeRelease()
    {
        DesktopTestResources.EnsureProductThemeResources();
        using var model = CreateModel();
        await model.LoadDroppedVideoAsync("preview-assist.mp4").ConfigureAwait(true);
        var window = new DelogoPreviewWindow { DataContext = model, Width = 1000, Height = 720 };
        using var pending = new CancellationTokenSource();
        try
        {
            window.Show();
            model.SetPreviewSeeking(false);
            Settle(window);
            var view = window.FindControl<VideoFramePreview>("Preview")!;
            var assist = window.FindControl<RadioButton>("AssistMode")!;
            Assert.True(view.AssistSelectionEnabled);
            typeof(DelogoPreviewWindow).GetField("_assistCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, pending);

            var center = view.TranslatePoint(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            Assert.True(pending.IsCancellationRequested);
            Assert.True(assist.IsChecked);
            window.MouseUp(center, MouseButton.Left);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SelectingDrawingToolsKeepsAssistBrushEraserAndRectangleMutuallyExclusive()
    {
        DesktopTestResources.EnsureProductThemeResources();
        using var model = CreateModel();
        await model.LoadDroppedVideoAsync("preview-tools.mp4").ConfigureAwait(true);
        var window = new DelogoPreviewWindow { DataContext = model, Width = 1000, Height = 720 };
        try
        {
            window.Show();
            model.SetPreviewSeeking(false);
            Settle(window);
            var view = window.FindControl<VideoFramePreview>("Preview")!;
            var assist = window.FindControl<RadioButton>("AssistMode")!;
            var rectangle = window.FindControl<RadioButton>("RectangleMode")!;
            var draw = window.FindControl<RadioButton>("MaskPaintMode")!;
            var erase = window.FindControl<RadioButton>("MaskEraseMode")!;
            Assert.True(assist.IsChecked);
            Assert.True(view.AssistSelectionEnabled);
            Assert.False(view.MaskPaintingEnabled);

            Select(window, draw);
            Assert.True(draw.IsChecked);
            Assert.False(view.AssistSelectionEnabled);
            Assert.True(view.MaskPaintingEnabled);
            Assert.False(view.MaskEraseEnabled);
            Assert.False(view.IsPanMode);

            Select(window, erase);
            Assert.True(erase.IsChecked);
            Assert.True(view.MaskPaintingEnabled);
            Assert.True(view.MaskEraseEnabled);
            Assert.False(view.IsPanMode);

            Select(window, rectangle);
            Assert.True(rectangle.IsChecked);
            Assert.False(view.MaskPaintingEnabled);
            Assert.False(view.AssistSelectionEnabled);
            Assert.False(view.IsPanMode);
            Assert.False(erase.IsChecked);

            Select(window, assist);
            Assert.True(assist.IsChecked);
            Assert.True(view.AssistSelectionEnabled);
            Assert.False(view.MaskPaintingEnabled);
            Assert.False(rectangle.IsChecked);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CommonToolsRemainAccessibleAtMinimumWindowSize()
    {
        DesktopTestResources.EnsureProductThemeResources();
        using var model = CreateModel();
        await model.LoadDroppedVideoAsync("preview-small.mp4").ConfigureAwait(true);
        var window = new DelogoPreviewWindow { DataContext = model, Width = 420, Height = 360 };
        try
        {
            window.Show();
            model.SetPreviewSeeking(false);
            Settle(window);
            foreach (var name in new[] { "AssistMode", "RectangleMode", "MaskPaintMode", "MaskEraseMode" })
            {
                var tool = window.FindControl<RadioButton>(name);
                Assert.NotNull(tool);
                Assert.True(tool.IsEffectivelyVisible);
                var pos = tool.TranslatePoint(default, window);
                Assert.NotNull(pos);
                Assert.InRange(pos.Value.X, 0, window.ClientSize.Width - 1);
                Assert.InRange(pos.Value.Y, 0, window.ClientSize.Height - 1);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HoldingSpaceOverImageTemporarilyMovesInsteadOfPainting()
    {
        DesktopTestResources.EnsureProductThemeResources();
        using var model = CreateModel();
        await model.LoadDroppedVideoAsync("space-pan.mp4").ConfigureAwait(true);
        var window = new DelogoPreviewWindow { DataContext = model, Width = 1000, Height = 720 };
        try
        {
            window.Show();
            model.SetPreviewSeeking(false);
            Settle(window);
            var view = window.FindControl<VideoFramePreview>("Preview")!;
            Select(window, window.FindControl<RadioButton>("MaskPaintMode")!);
            view.ChangeZoom(2);
            Settle(window);
            var origin = view.TranslatePoint(default, window)!.Value;
            var center = origin + new Vector(view.Bounds.Width / 2, view.Bounds.Height / 2);
            var end = center + new Vector(30, 0);
            window.MouseMove(center, RawInputModifiers.None);
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            window.MouseDown(center, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Assert.Null(view.GetPaintedMask());
            Assert.True(view.MaskPaintingEnabled);
        }
        finally { window.Close(); }
    }

    private static void Select(Window window, RadioButton tool)
    {
        Assert.True(tool.IsEffectivelyEnabled);
        tool.IsChecked = true;
        Settle(window);
    }

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static DelogoViewModel CreateModel() => new(new InteractionStub(), new FilePickerStub(),
        (_, _, _) => Task.FromResult(new MemoryStream(Frame, writable: false)),
        (_, _, _, _, _, _, _, _) => Task.FromResult(true), NullLogger<DelogoViewModel>.Instance);

    private sealed class InteractionStub : IDesktopInteractionContext
    {
        public IUserNotificationService Notifications { get; } = new NotificationStub();
        public IAppNavigationService Navigation => null!;
        public IAppDialogService Dialogs => null!;
    }

    private sealed class NotificationStub : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised { add { } remove { } }
        public void Show(string message) { }
    }

    private sealed class FilePickerStub : IFilePickerService
    {
        public Task<string?> SelectFolderAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> SelectVideoAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> SelectVideosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
