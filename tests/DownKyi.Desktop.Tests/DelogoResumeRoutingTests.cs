using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using DownKyi.Application.Desktop;
using DownKyi.Commands;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Utils;
using DownKyi.ViewModels.Toolbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class DelogoResumeRoutingTests
{
    private static readonly byte[] Image = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jCeoAAAAASUVORK5CYII=");

    [Theory]
    [InlineData(true, Architecture.X86, false)]
    [InlineData(true, Architecture.X64, true)]
    [InlineData(true, Architecture.Arm64, true)]
    [InlineData(false, Architecture.X86, true)]
    public void AutomaticTrackingDefaultsOffOnlyOnWindowsX86(bool isWindows, Architecture architecture, bool expected)
    {
        Assert.Equal(expected, DelogoViewModel.ShouldAutoTrackByDefault(isWindows, architecture));
    }

    [AvaloniaFact]
    public async Task MissingTrackingLibraryLeavesFixedRectangleAvailable()
    {
        DesktopTestResources.EnsureProductThemeResources();
        var rectangleCalls = 0;
        var trackCalls = 0;
        using var model = new DelogoViewModel(new InteractionStub(), new FilePickerStub(),
            (_, _, _) => Task.FromResult(new MemoryStream(Image, writable: false)),
            (_, _, _, _, _, _, _, _) => { rectangleCalls++; return Task.FromResult(true); },
            NullLogger<DelogoViewModel>.Instance,
            trackWatermarkAsync: (_, _, _, _, _, _, _, _, _) =>
            {
                trackCalls++;
                throw new TypeInitializationException("OpenCvSharp", new DllNotFoundException());
            },
            defaultAutoTrackMoving: false);

        await model.LoadDroppedVideoAsync("native-library-test.mp4").ConfigureAwait(true);
        Assert.False(model.AutoTrackMoving);
        await ExecuteAsync(model.DelogoCommand).ConfigureAwait(true);
        Assert.Equal(1, rectangleCalls);
        Assert.Equal(0, trackCalls);

        await ExecuteAsync(model.TrackWatermarkCommand).ConfigureAwait(true);
        Assert.Equal(1, trackCalls);
        Assert.Equal(DictionaryResource.GetString("DelogoTrackingNativeUnavailable",
            "Tracking's native library could not be loaded. Turn off tracking to use the fixed rectangle or brush."), model.ProgressText);
        model.AutoTrackMoving = false;
        await ExecuteAsync(model.DelogoCommand).ConfigureAwait(true);
        Assert.Equal(2, rectangleCalls);
    }

    [AvaloniaFact]
    public async Task ContinueRoutesToResumeAndPreservesTheEarlierTrackedFrames()
    {
        DesktopTestResources.EnsureProductThemeResources();
        var initial = Track(
            Frame(4, WatermarkFrameState.Tracked), Frame(5, WatermarkFrameState.Tracked),
            Frame(6, WatermarkFrameState.Uncertain), Frame(7, WatermarkFrameState.Uncertain),
            Frame(8, WatermarkFrameState.Uncertain));
        var continuation = Track(
            Frame(90, WatermarkFrameState.Tracked), Frame(91, WatermarkFrameState.Tracked),
            Frame(10, WatermarkFrameState.Tracked), Frame(11, WatermarkFrameState.Tracked),
            Frame(12, WatermarkFrameState.Tracked));
        var fullCalls = 0;
        var resumeCalls = 0;
        WatermarkTrack? suppliedPrior = null;
        WatermarkTrack? exported = null;
        using var model = new DelogoViewModel(new InteractionStub(), new FilePickerStub(),
            (_, _, _) => Task.FromResult(new MemoryStream(Image, writable: false)),
            (_, _, _, _, _, _, _, _) => Task.FromResult(true), NullLogger<DelogoViewModel>.Instance,
            trackWatermarkAsync: (_, _, _, _, _, _, _, _, _) => { fullCalls++; return Task.FromResult(initial); },
            delogoTrackedAsync: (_, _, track, _, _) => { exported = track; return Task.FromResult(true); },
            resumeWatermarkAsync: (_, _, _, _, _, _, time, prior, absent, _, _) =>
            {
                resumeCalls++;
                suppliedPrior = prior;
                Assert.Equal(TimeSpan.FromSeconds(2), time);
                Assert.False(absent);
                return Task.FromResult(continuation);
            });

        await model.LoadDroppedVideoAsync("resume-routing-test.mp4").ConfigureAwait(true);
        await ExecuteAsync(model.TrackWatermarkCommand).ConfigureAwait(true);
        Assert.Equal(1, fullCalls);
        Assert.Equal(0, resumeCalls);
        Assert.True(model.HasUnresolvedTrack);

        Assert.Equal(TimeSpan.FromSeconds(2), await model.SeekPreviewAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true));
        model.WatermarkArea = new Rect(10, 2, 1, 1);
        await ExecuteAsync(model.TrackWatermarkCommand).ConfigureAwait(true);
        Assert.Equal(1, fullCalls);
        Assert.Equal(1, resumeCalls);
        Assert.Same(initial, suppliedPrior);
        Assert.False(model.HasUnresolvedTrack);

        await ExecuteAsync(model.DelogoCommand).ConfigureAwait(true);
        Assert.NotNull(exported);
        Assert.Equal(new WatermarkPosition(4, 2), exported.FrameAt(TimeSpan.Zero).Position);
        Assert.Equal(new WatermarkPosition(5, 2), exported.FrameAt(TimeSpan.FromSeconds(1)).Position);
        Assert.Equal(new WatermarkPosition(10, 2), exported.FrameAt(TimeSpan.FromSeconds(2)).Position);
        Assert.Equal(new WatermarkPosition(12, 2), exported.FrameAt(TimeSpan.FromSeconds(4)).Position);
    }

    private static WatermarkTrack Track(params WatermarkFrame[] frames) => new(frames, [0d, 1d, 2d, 3d, 4d]);
    private static WatermarkFrame Frame(int x, WatermarkFrameState state) => new(new WatermarkPosition(x, 2), 1, 1, state);

    private static async Task ExecuteAsync(DownKyiAsyncDelegateCommand command)
    {
        Assert.True(command.CanExecute(null));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            if (!started) { started = true; return; }
            command.CanExecuteChanged -= handler;
            completed.TrySetResult();
        };
        command.CanExecuteChanged += handler;
        command.Execute(null);
        await completed.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
    }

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
