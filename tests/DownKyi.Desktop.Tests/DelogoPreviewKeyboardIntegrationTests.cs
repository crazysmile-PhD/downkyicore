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

public sealed class DelogoPreviewKeyboardIntegrationTests
{
    private static readonly byte[] Frame = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jCeoAAAAASUVORK5CYII=");

    [AvaloniaFact]
    public async Task WasdMovesViewWithKeyboardFocusEvenWithoutPointerOnCanvas()
    {
        DesktopTestResources.EnsureProductThemeResources();
        using var model = CreateModel();
        await model.LoadDroppedVideoAsync("keyboard-preview.mp4").ConfigureAwait(true);
        var window = new DelogoPreviewWindow { DataContext = model, Width = 1000, Height = 720 };
        try
        {
            window.Show();
            model.SetPreviewSeeking(false);
            Settle(window);
            var preview = window.FindControl<VideoFramePreview>("Preview")!;
            var tool = window.FindControl<RadioButton>("AssistMode")!;
            preview.ChangeZoom(4);
            Settle(window);
            Assert.True(tool.Focus());
            Assert.Equal(default, Pan(preview));
            window.KeyPress(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            Assert.True(Pan(preview).Y > 0);
            var afterPress = Pan(preview);
            KeyboardTick(preview);
            Assert.True(Pan(preview).Y > afterPress.Y);
            window.KeyRelease(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            var afterRelease = Pan(preview);
            KeyboardTick(preview);
            Assert.Equal(afterRelease, Pan(preview));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task TextBoxInputAndModifiedShortcutsDoNotMoveCanvas()
    {
        DesktopTestResources.EnsureProductThemeResources();
        using var model = CreateModel();
        await model.LoadDroppedVideoAsync("keyboard-text.mp4").ConfigureAwait(true);
        var window = new DelogoPreviewWindow { DataContext = model, Width = 1000, Height = 720 };
        try
        {
            window.Show();
            model.SetPreviewSeeking(false);
            var root = Assert.IsType<Grid>(window.Content);
            var input = new TextBox { Width = 100, Height = 30 };
            root.Children.Add(input);
            Settle(window);
            var preview = window.FindControl<VideoFramePreview>("Preview")!;
            preview.ChangeZoom(4);
            Settle(window);
            KeyEventArgs? observed = null;
            input.AddHandler(InputElement.KeyDownEvent, (_, e) => observed = e, RoutingStrategies.Bubble, true);
            Assert.True(input.Focus());
            window.KeyPress(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            window.KeyRelease(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            Assert.NotNull(observed);
            Assert.False(observed.Handled);
            Assert.Equal(default, Pan(preview));

            Assert.True(window.FindControl<RadioButton>("AssistMode")!.Focus());
            window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
            window.KeyRelease(Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
            Assert.Equal(default, Pan(preview));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task WindowDeactivationHandlerStopsTheHeldKeyboardMotion()
    {
        DesktopTestResources.EnsureProductThemeResources();
        using var model = CreateModel();
        await model.LoadDroppedVideoAsync("keyboard-deactivation.mp4").ConfigureAwait(true);
        var window = new DelogoPreviewWindow { DataContext = model, Width = 1000, Height = 720 };
        try
        {
            window.Show();
            model.SetPreviewSeeking(false);
            Settle(window);
            var preview = window.FindControl<VideoFramePreview>("Preview")!;
            preview.ChangeZoom(4);
            Settle(window);
            Assert.True(window.FindControl<RadioButton>("AssistMode")!.Focus());
            window.KeyPress(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            Assert.True(Pan(preview).Y > 0);
            typeof(DelogoPreviewWindow).GetMethod("PreviewDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, new object?[] { window, EventArgs.Empty });
            var stopped = Pan(preview);
            KeyboardTick(preview);
            Assert.Equal(stopped, Pan(preview));
            Assert.False(preview.SetKeyboardPanKey(Key.W, false));
        }
        finally { window.Close(); }
    }

    private static Vector Pan(VideoFramePreview preview) =>
        (Vector)typeof(VideoFramePreview).GetField("_pan", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(preview)!;

    private static void KeyboardTick(VideoFramePreview preview) =>
        typeof(VideoFramePreview).GetMethod("KeyboardPanTick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(preview, new object?[] { null, EventArgs.Empty });

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static DelogoViewModel CreateModel() => new(new InteractionStub(), new FilePickerStub(),
        (_, _, _) => Task.FromResult(new MemoryStream(Frame, writable: false)),
        (_, _, _, _, _, _, _, _) => Task.FromResult(true), NullLogger<DelogoViewModel>.Instance)
    { AutoTrackMoving = false };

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
