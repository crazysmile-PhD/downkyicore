using System.Collections.Concurrent;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DownKyi.Application.Desktop;
using DownKyi.Commands;
using DownKyi.CustomControl;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Platform;
using DownKyi.ViewModels;
using DownKyi.ViewModels.Toolbox;
using DownKyi.Views.Toolbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class DelogoPreviewLifetimeTests
{
    [AvaloniaFact]
    public async Task FailedOrCanceledSelectionKeepsTheCompletePreviewAndReplacementDisposesItsBitmap()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var view = fixture.Child;
        var originalPath = fixture.PathFor("original.mp4");
        var original = await fixture.LoadPreviewAsync(originalPath).ConfigureAwait(true);
        view.WatermarkArea = new Rect(13, 17, 91, 75);
        var geometry = view.WatermarkArea;

        var failed = fixture.Select(fixture.PathFor("failed.mp4"));
        var failedFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        Assert.True(failedFrame.Token.CanBeCanceled);
        failedFrame.Fail();
        await failed.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(originalPath, view.VideoPath);
        Assert.Same(original, view.Source);
        Assert.Equal(new PixelSize(1, 1), original.PixelSize);

        await fixture.Select(null).WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(originalPath, view.VideoPath);
        Assert.Same(original, view.Source);
        Assert.Equal(2, fixture.Runner.Calls.Length);

        var replacementPath = fixture.PathFor("replacement.mp4");
        var published = new List<(string? Path, object? Frame)>();
        view.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(view.VideoPath) or nameof(view.Source))
            {
                published.Add((view.VideoPath, view.Source));
            }
        };
        var replacement = await fixture.LoadPreviewAsync(replacementPath).ConfigureAwait(true);
        Assert.NotEmpty(published);
        Assert.All(published, selection =>
        {
            Assert.Equal(replacementPath, selection.Path);
            Assert.Same(replacement, selection.Frame);
        });
        Assert.Equal(replacementPath, view.VideoPath);
        Assert.Equal(geometry, view.WatermarkArea);
        AssertDisposed(original);

        view.Dispose();
        Assert.Null(view.Source);
        Assert.False(view.SelectVideoCommand.CanExecute(null));
        AssertDisposed(replacement);
    }

    [AvaloniaFact]
    public async Task LeavingParentCancelsPreviewAndRejectsLateSuccessWhileReturningAllowsANewSelection()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var view = fixture.Child;
        var originalPath = fixture.PathFor("original.mp4");
        var original = await fixture.LoadPreviewAsync(originalPath).ConfigureAwait(true);
        var completion = fixture.Select(fixture.PathFor("late.mp4"));
        var request = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);

        fixture.Navigation.Navigate(new AppNavigationRequest(AppRoute.Index));
        Assert.Same(view, fixture.Navigation.GetActiveView(AppNavigationRegion.Toolbox));
        Assert.True(request.Token.IsCancellationRequested);
        await request.SucceedAsync().ConfigureAwait(true);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Same(original, view.Source);
        Assert.Equal(originalPath, view.VideoPath);
        Assert.True(request.Stream!.IsDisposed);

        fixture.Navigation.GoBack(AppNavigationRegion.Main);
        await DrainAsync().ConfigureAwait(true);
        fixture.OpenDelogo();
        Assert.NotSame(view, fixture.Child);
        AssertDisposed(original);
        var current = await fixture.LoadPreviewAsync(fixture.PathFor("current.mp4")).ConfigureAwait(true);
        Assert.Same(current, fixture.Child.Source);
    }

    [AvaloniaFact]
    public async Task SwitchingToolsOrDisposingNavigationCancelsPreviewAndDoesNotPublishLateResults()
    {
        foreach (var switchTool in new[] { true, false })
        {
            var fixture = new Fixture();
            await using var cleanup = fixture.ConfigureAwait(true);
            await fixture.EnterDelogoAsync().ConfigureAwait(true);
            var view = fixture.Child;
            var completion = fixture.Select(fixture.PathFor("late.mp4"));
            var request = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);

            if (switchTool)
            {
                fixture.Parent.LeftTabHeadersCommand.Execute(fixture.Parent.TabHeaders.Single(tab => tab.Id == 2));
            }
            else
            {
                fixture.Navigation.Dispose();
            }

            Assert.True(request.Token.IsCancellationRequested);
            await request.SucceedAsync().ConfigureAwait(true);
            await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Null(view.Source);
            Assert.Equal(string.Empty, view.VideoPath);
            Assert.False(view.SelectVideoCommand.CanExecute(null));
            Assert.True(request.Stream!.IsDisposed);
        }
    }

    [AvaloniaFact]
    public async Task LeavingWhilePickerIsPendingPreservesTheOldSelectionAndDoesNotStartALateFrame()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var view = fixture.Child;
        var originalPath = fixture.PathFor("original.mp4");
        var original = await fixture.LoadPreviewAsync(originalPath).ConfigureAwait(true);
        var pickerResult = fixture.Picker.Defer();
        var completion = fixture.StartSelect();
        var pickerToken = fixture.Picker.Tokens[^1];

        fixture.Navigation.Navigate(new AppNavigationRequest(AppRoute.Index));
        Assert.True(pickerToken.IsCancellationRequested);
        pickerResult.SetResult(fixture.PathFor("late.mp4"));
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Single(fixture.Runner.Calls);
        Assert.Equal(originalPath, view.VideoPath);
        Assert.Same(original, view.Source);
    }

    [AvaloniaFact]
    public async Task PreviewCancellationDoesNotCancelRunningDelogoAndKeepsCoordinates()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var view = fixture.Child;
        var originalPath = fixture.PathFor("original.mp4");
        await fixture.LoadPreviewAsync(originalPath).ConfigureAwait(true);
        view.WatermarkArea = new Rect(13, 17, 91, 75);
        var previewCompletion = fixture.Select(fixture.PathFor("pending.mp4"));
        var preview = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        var delogoCompletion = fixture.StartDelogo();
        var delogo = await fixture.Runner.NextDelogoAsync().ConfigureAwait(true);

        Assert.True(preview.Token.IsCancellationRequested);
        Assert.Equal(originalPath, delogo.Input);
        Assert.Equal(fixture.PathFor("original_delogo.mp4"), delogo.Output);
        Assert.Equal(new Rect(13, 17, 91, 75), delogo.Area);
        fixture.Navigation.Navigate(new AppNavigationRequest(AppRoute.Index));
        Assert.False(delogo.Token.IsCancellationRequested);
        await preview.SucceedAsync().ConfigureAwait(true);
        await previewCompletion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(delogo.Response.Task.IsCompleted);
        await delogo.SucceedAsync().ConfigureAwait(true);
        await delogoCompletion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(originalPath, view.VideoPath);
        Assert.Equal(new Rect(13, 17, 91, 75), view.WatermarkArea);
        Assert.True(preview.Stream!.IsDisposed);
    }

    [AvaloniaFact]
    public async Task DelogoReportsProgressCanBeCanceledAndDoesNotReuseExistingOutput()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var view = fixture.Child;
        var original = fixture.PathFor("original.webm");
        var existing = fixture.PathFor("original_delogo.webm");
        await File.WriteAllTextAsync(existing, "existing", TestContext.Current.CancellationToken).ConfigureAwait(true);
        await fixture.LoadPreviewAsync(original).ConfigureAwait(true);

        var completion = fixture.StartDelogo();
        var delogo = await fixture.Runner.NextDelogoAsync().ConfigureAwait(true);
        Assert.Equal(fixture.PathFor("original_delogo_2.webm"), delogo.Output);
        Assert.True(view.IsDelogoRunning);
        Assert.NotEmpty(view.ProgressText);

        delogo.Append!("frame= 50 time=00:00:02.00 speed=1.5x");
        await DrainAsync().ConfigureAwait(true);
        Assert.Contains("00:00:02.00", view.ProgressText, StringComparison.Ordinal);
        Assert.Contains("1.5x", view.ProgressText, StringComparison.Ordinal);

        view.CancelDelogoCommand.Execute(null);
        Assert.True(delogo.Token.IsCancellationRequested);
        delogo.Response.SetCanceled(delogo.Token);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(view.IsDelogoRunning);
        Assert.Equal("existing", await File.ReadAllTextAsync(existing, TestContext.Current.CancellationToken).ConfigureAwait(true));
    }

    [AvaloniaFact]
    public async Task EditingATrackedSelectionPreservesEarlierFramesForReview()
    {
        var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        WatermarkTrack? exportedTrack = null;
        TimeSpan? trackedTime = null;
        byte[]? trackedPreview = null;
        var fixture = new Fixture(
            (_, bytes, _, _, _, _, time, _, _) => { trackedTime = time; trackedPreview = bytes; return response.Task; },
            (_, _, track, _, _) => { exportedTrack = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("moving.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        model.UpdatePlaybackFrame(model.VideoPath!, [20, 30, 40, 255], 1, 1, 4);
        Assert.IsType<WriteableBitmap>(model.Source);
        var view = new ViewDelogo { DataContext = model };
        var window = new Window { Width = 1000, Height = 800, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            var preview = Assert.Single(view.GetVisualDescendants().OfType<VideoFramePreview>());
            await fixture.SeekPreviewAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
            model.WatermarkArea = new Rect(2, 3, 1, 1);
            var completion = fixture.StartTracking();
            Assert.True(model.IsDelogoRunning);
            var selectedFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
            Assert.Equal(TimeSpan.FromMilliseconds(500), selectedFrame.Timestamp);
            Assert.Null(trackedPreview);
            await selectedFrame.SucceedAsync().ConfigureAwait(true);
            var track = new WatermarkTrack([new(2, 3), new(7, 9)], [0, 1], 1, 1);
            response.SetResult(track);
            await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(TimeSpan.FromMilliseconds(500), trackedTime);
            Assert.NotEmpty(trackedPreview!);
            Assert.True(model.HasWatermarkTrack);
            await fixture.SeekPreviewAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
            await DrainAsync().ConfigureAwait(true);
            Assert.Equal(new Rect(7, 9, 1, 1), model.WatermarkArea);
            Assert.Equal(model.WatermarkArea, preview.WatermarkRect);
            Assert.True(model.HasWatermarkTrack);

            await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Same(track, exportedTrack);
            preview.WatermarkRect = new Rect(8, 9, 1, 1);
            await DrainAsync().ConfigureAwait(true);
            Assert.True(model.HasWatermarkTrack);
            Assert.True(model.HasUnresolvedTrack);
            Assert.False(model.CanExportTracked);
            Assert.Equal(TimeSpan.FromSeconds(1), model.FirstTrackIssue);
            Assert.Equal(new Rect(8, 9, 1, 1), model.WatermarkArea);
            model.MarkAbsentCommand.Execute(null);
            await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(WatermarkFrameState.Tracked, exportedTrack!.FrameAt(TimeSpan.Zero).State);
            Assert.Equal(WatermarkFrameState.Absent, exportedTrack.FrameAt(TimeSpan.FromSeconds(1)).State);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FailedTrackingDoesNotSilentlyFallBackToFixedPositionRemoval()
    {
        var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => response.Task);
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("uncertain.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var completion = fixture.StartTracking();
        var selectedFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await selectedFrame.SucceedAsync().ConfigureAwait(true);
        response.SetException(new WatermarkTrackingException("not found", 20));
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(model.HasWatermarkTrack);
        Assert.True(model.HasTrackToClear);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(model.IsDelogoRunning);
        model.ClearWatermarkTrackCommand.Execute(null);
        Assert.False(model.HasTrackToClear);
    }

    [AvaloniaFact]
    public async Task AUserCanSkipAnAbsentGapAndResumeWithoutLosingTheEarlierTrack()
    {
        var tracks = new Queue<WatermarkTrack>();
        tracks.Enqueue(RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain));
        tracks.Enqueue(RepairTrack(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked));
        WatermarkTrack? exported = null;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(tracks.Dequeue()),
            (_, _, track, _, _) => { exported = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("manual-gap.mp4")).ConfigureAwait(true);
        var model = fixture.Child;

        var first = fixture.StartTracking();
        var firstFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await firstFrame.SucceedAsync().ConfigureAwait(true);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(model.HasUnresolvedTrack);
        Assert.Equal(TimeSpan.FromSeconds(1), model.FirstTrackIssue);
        Assert.False(model.CanExportTracked);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Null(exported);

        await fixture.SeekPreviewAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        model.WatermarkArea = new Rect(9, 12, 2, 1);
        Assert.True(model.HasUnresolvedTrack);
        model.MarkGapAbsent = true;
        var second = fixture.StartTracking();
        var selected = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(3), selected.Timestamp);
        await selected.SucceedAsync().ConfigureAwait(true);
        await second.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(model.HasUnresolvedTrack);
        Assert.True(model.CanExportTracked);

        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.NotNull(exported);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.Zero).State);
        Assert.Equal(WatermarkFrameState.Absent, exported.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Absent, exported.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.FromSeconds(3)).State);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [AvaloniaFact]
    public async Task ManualReviewUsesTheFrameDecodedAtTheSelectedMillisecond()
    {
        var frames = new[]
        {
            new WatermarkFrame(new WatermarkPosition(0, 0), 1, 1, WatermarkFrameState.Tracked),
            new WatermarkFrame(new WatermarkPosition(1, 1), 1, 1, WatermarkFrameState.Uncertain),
            new WatermarkFrame(new WatermarkPosition(2, 2), 1, 1, WatermarkFrameState.Uncertain)
        };
        var partial = new WatermarkTrack(frames, new[] { 0d, 1d / 30, 2d / 30 });
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(partial));
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("fractional-review.mp4")).ConfigureAwait(true);
        var tracking = fixture.StartTracking();
        var selected = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await selected.SucceedAsync().ConfigureAwait(true);
        await tracking.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        var model = fixture.Child;
        model.SetPreviewPosition(TimeSpan.FromMilliseconds(33), isPlayback: true);
        Assert.Equal(new Rect(0, 0, 1, 1), model.WatermarkArea);
        var playbackStatus = model.PreviewTrackStatus;
        model.SetPreviewPosition(TimeSpan.FromMilliseconds(33));
        Assert.Equal(new Rect(1, 1, 1, 1), model.WatermarkArea);
        Assert.NotEqual(playbackStatus, model.PreviewTrackStatus);
    }

    [AvaloniaFact]
    public async Task AUserCanMarkTheRemainingVideoAbsentAndExport()
    {
        var partial = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);
        WatermarkTrack? exported = null;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(partial),
            (_, _, track, _, _) => { exported = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("manual-end.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var tracking = fixture.StartTracking();
        var selected = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await selected.SucceedAsync().ConfigureAwait(true);
        await tracking.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(model.HasUnresolvedTrack);
        model.MarkAbsentCommand.Execute(null);
        Assert.False(model.HasUnresolvedTrack);
        Assert.True(model.CanExportTracked);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.NotNull(exported);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Absent, exported.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Absent, exported.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [AvaloniaFact]
    public async Task PreviewContinueKeepsTheManuallyMovedSelection()
    {
        var tracks = new Queue<WatermarkTrack>();
        tracks.Enqueue(RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain));
        tracks.Enqueue(RepairTrack(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked));
        Rect? selectedArea = null;
        var fixture = new Fixture((_, _, x, y, width, height, _, _, _) =>
        {
            if (tracks.Count == 1) selectedArea = new Rect(x, y, width, height);
            return Task.FromResult(tracks.Dequeue());
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("manual-preview.mp4")).ConfigureAwait(true);
        var first = fixture.StartTracking();
        var firstFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await firstFrame.SucceedAsync().ConfigureAwait(true);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        var model = fixture.Child;
        var popup = new DelogoPreviewWindow { DataContext = model };
        popup.Show();
        try
        {
            model.SetPreviewSeeking(false);
            await fixture.SeekPreviewAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
            model.WatermarkArea = new Rect(9, 12, 2, 1);
            model.MarkGapAbsent = true;
            var button = popup.FindControl<Button>("TrackWatermarkButton")!;
            var resumed = fixture.StartTrackingFromPreview(button);
            var frame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
            Assert.Equal(TimeSpan.FromSeconds(3), frame.Timestamp);
            await frame.SucceedAsync().ConfigureAwait(true);
            await resumed.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(new Rect(9, 12, 2, 1), selectedArea);
            Assert.False(model.HasUnresolvedTrack);
        }
        finally
        {
            popup.Close();
        }
    }

    [AvaloniaFact]
    public async Task AUserCanFlagAProblemEvenAfterAutomaticTrackingFinished()
    {
        var complete = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        WatermarkTrack? exported = null;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(complete),
            (_, _, track, _, _) => { exported = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("manual-issue.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var tracking = fixture.StartTracking();
        var selected = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await selected.SucceedAsync().ConfigureAwait(true);
        await tracking.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(model.CanMarkManualIssue);

        await fixture.SeekPreviewAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        model.MarkIssueHereCommand.Execute(null);
        Assert.True(model.HasUnresolvedTrack);
        Assert.Equal(TimeSpan.FromSeconds(2), model.FirstTrackIssue);
        model.MarkAbsentCommand.Execute(null);
        Assert.True(model.CanExportTracked);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.NotNull(exported);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Absent, exported.FrameAt(TimeSpan.FromSeconds(2)).State);
    }

    [AvaloniaFact]
    public async Task SmallPreviewKeepsTheImageAndTimelineVisibleDuringManualReview()
    {
        var partial = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(partial));
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("small-review.mp4")).ConfigureAwait(true);
        var tracking = fixture.StartTracking();
        var selected = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await selected.SucceedAsync().ConfigureAwait(true);
        await tracking.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        var popup = new DelogoPreviewWindow { DataContext = fixture.Child, Width = 420, Height = 360 };
        popup.Show();
        try
        {
            popup.UpdateLayout();
            var image = popup.FindControl<VideoFramePreview>("Preview")!;
            var timeline = popup.FindControl<Slider>("Timeline")!;
            Assert.True(image.Bounds.Height >= 70, $"Preview height was {image.Bounds.Height}.");
            Assert.True(timeline.Bounds.Width >= 40, $"Timeline width was {timeline.Bounds.Width}.");
        }
        finally
        {
            popup.Close();
        }
    }

    private static WatermarkTrack RepairTrack(params WatermarkFrameState[] states) => new(
        states.Select((state, i) => new WatermarkFrame(new WatermarkPosition(i, i), 1, 1, state)).ToArray(),
        Enumerable.Range(0, states.Length).Select(i => (double)i).ToArray());

    [AvaloniaFact]
    public async Task TrackingCanBeCanceledWhileTheSelectedFrameIsLoading()
    {
        var trackingStarted = false;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) =>
        {
            trackingStarted = true;
            return Task.FromResult(new WatermarkTrack([new(0, 0)], [0], 1, 1));
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("cancel-frame.mp4")).ConfigureAwait(true);
        var completion = fixture.StartTracking();
        var frame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        fixture.Child.CancelDelogoCommand.Execute(null);
        Assert.True(frame.Token.IsCancellationRequested);
        await frame.SucceedAsync().ConfigureAwait(true);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(trackingStarted);
        Assert.False(fixture.Child.IsDelogoRunning);
        Assert.True(frame.Stream!.IsDisposed);
    }

    [AvaloniaFact]
    public async Task CanceledTrackingDoesNotAcceptALateSuccessfulResult()
    {
        var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture((_, _, _, _, _, _, _, _, token) =>
        {
            started.SetResult(token);
            return response.Task;
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("cancel-late-tracking.mp4")).ConfigureAwait(true);

        var completion = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        var token = await started.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        fixture.Child.CancelDelogoCommand.Execute(null);
        Assert.True(token.IsCancellationRequested);
        response.SetResult(RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked));
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(fixture.Child.IsDelogoRunning);
        Assert.False(fixture.Child.HasWatermarkTrack);
        Assert.False(fixture.Child.CanExportTracked);
    }

    [AvaloniaFact]
    public async Task CanceledResumeKeepsTheExistingUnresolvedTrack()
    {
        var prior = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);
        var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, token) =>
        {
            if (++calls == 1) return Task.FromResult(prior);
            started.SetResult(token);
            return response.Task;
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("cancel-resume.mp4")).ConfigureAwait(true);
        var initial = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await initial.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        await fixture.SeekPreviewAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        fixture.Child.MarkGapAbsent = true;

        var completion = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        var token = await started.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        fixture.Child.CancelDelogoCommand.Execute(null);
        Assert.True(token.IsCancellationRequested);
        response.SetResult(RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked));
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(fixture.Child.HasUnresolvedTrack);
        Assert.Equal(TimeSpan.FromSeconds(1), fixture.Child.FirstTrackIssue);
        Assert.False(fixture.Child.CanExportTracked);
    }

    [AvaloniaFact]
    public async Task CancelingRetrackingPreservesThePreviouslyCompletedTrack()
    {
        var original = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        WatermarkTrack? exported = null;
        var calls = 0;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, token) =>
        {
            if (++calls == 1) return Task.FromResult(original);
            started.SetResult(token);
            return response.Task;
        }, (_, _, track, _, _) =>
        {
            exported = track;
            return Task.FromResult(true);
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("cancel-retracking.mp4")).ConfigureAwait(true);
        var initial = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await initial.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(fixture.Child.CanExportTracked);

        var completion = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        var token = await started.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        fixture.Child.CancelDelogoCommand.Execute(null);
        Assert.True(token.IsCancellationRequested);
        response.SetResult(RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked));
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(fixture.Child.CanExportTracked);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Same(original, exported);
    }

    [AvaloniaFact]
    public async Task FailedRetrackingCannotExportThePreviousTrackWithoutReview()
    {
        var original = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var calls = 0;
        var removalStarted = false;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) =>
            ++calls == 1 ? Task.FromResult(original) : Task.FromException<WatermarkTrack>(
                new WatermarkTrackingException("not found")), (_, _, _, _, _) =>
        {
            removalStarted = true;
            return Task.FromResult(true);
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("failed-retracking.mp4")).ConfigureAwait(true);
        var initial = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await initial.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        var retry = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await retry.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(fixture.Child.HasWatermarkTrack);
        Assert.False(fixture.Child.CanExportTracked);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(removalStarted);
    }

    [AvaloniaFact]
    public async Task CancelingRetrackingPreservesThePreviousTrackAfterALateExpectedFailure()
    {
        foreach (var failure in new Exception[]
                 { new WatermarkTrackingException("not found"), new IOException("read failed"), new InvalidOperationException("frame unavailable") })
        {
            var original = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
            var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            WatermarkTrack? exported = null;
            var calls = 0;
            var fixture = new Fixture((_, _, _, _, _, _, _, _, token) =>
            {
                if (++calls == 1) return Task.FromResult(original);
                started.SetResult(token);
                return response.Task;
            }, (_, _, track, _, _) =>
            {
                exported = track;
                return Task.FromResult(true);
            });
            await using var cleanup = fixture.ConfigureAwait(true);
            await fixture.EnterDelogoAsync().ConfigureAwait(true);
            await fixture.LoadPreviewAsync(fixture.PathFor("cancel-late-failure.mp4")).ConfigureAwait(true);
            var initial = fixture.StartTracking();
            await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
            await initial.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

            var retry = fixture.StartTracking();
            await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
            var token = await started.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            fixture.Child.CancelDelogoCommand.Execute(null);
            Assert.True(token.IsCancellationRequested);
            response.SetException(failure);
            await retry.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

            Assert.True(fixture.Child.CanExportTracked);
            await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Same(original, exported);
        }
    }

    [AvaloniaFact]
    public async Task CancelingAutomaticTrackingCannotStartRemovalAfterALateSuccessfulResult()
    {
        var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removalStarted = false;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, token) =>
        {
            started.SetResult(token);
            return response.Task;
        }, (_, _, _, _, _) =>
        {
            removalStarted = true;
            return Task.FromResult(true);
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("cancel-auto-tracking.mp4")).ConfigureAwait(true);
        fixture.Child.AutoTrackMoving = true;

        var completion = fixture.StartDelogo();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        var token = await started.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        fixture.Child.CancelDelogoCommand.Execute(null);
        Assert.True(token.IsCancellationRequested);
        response.SetResult(RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked));
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(fixture.Child.IsDelogoRunning);
        Assert.False(fixture.Child.HasWatermarkTrack);
        Assert.False(removalStarted);
    }

    [AvaloniaFact]
    public async Task RemovalAutomaticallyTracksBeforeProcessingWhenEnabled()
    {
        var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        WatermarkTrack? processed = null;
        var fixture = new Fixture(
            (_, _, _, _, _, _, _, _, _) => response.Task,
            (_, _, track, _, _) => { processed = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("automatic.mp4")).ConfigureAwait(true);
        fixture.Child.AutoTrackMoving = true;
        var completion = fixture.StartDelogo();
        Assert.True(fixture.Child.IsDelogoRunning);
        Assert.Null(processed);
        var selectedFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await selectedFrame.SucceedAsync().ConfigureAwait(true);
        var track = new WatermarkTrack([new(1, 1), new(2, 2)], [0, 1], 5, 5);
        response.SetResult(track);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Same(track, processed);
    }

    [AvaloniaFact]
    public async Task AutomaticTrackingFailureNeverStartsFixedRemoval()
    {
        var response = new TaskCompletionSource<WatermarkTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        var trackedRemovalStarted = false;
        var fixture = new Fixture(
            (_, _, _, _, _, _, _, _, _) => response.Task,
            (_, _, _, _, _) => { trackedRemovalStarted = true; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("tracking-failure.mp4")).ConfigureAwait(true);
        fixture.Child.AutoTrackMoving = true;
        var completion = fixture.StartDelogo();
        var selectedFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await selectedFrame.SucceedAsync().ConfigureAwait(true);
        response.SetException(new WatermarkTrackingException("not found", 20));
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(trackedRemovalStarted);
        Assert.Equal(0, fixture.Runner.DelogoCount);
        Assert.True(fixture.Child.HasTrackToClear);
    }

    [AvaloniaFact]
    public async Task BothPreviewAreasAcceptDroppedFilesAndLoadThemWithoutOpeningThePicker()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var model = fixture.Child;
        var view = new ViewDelogo { DataContext = model };
        var popup = new DelogoPreviewWindow { DataContext = model };
        var zones = new[]
        {
            (view.FindControl<Border>("NameVideoPreview")!, view.FindControl<Border>("NameDropHighlight")!),
            (popup.FindControl<Border>("PreviewDropZone")!, popup.FindControl<Border>("PreviewDropHighlight")!)
        };

        foreach (var (zone, highlight) in zones)
        {
            var preview = Assert.IsType<Grid>(zone.Child).Children.OfType<VideoFramePreview>().Single();
            var path = fixture.PathFor($"dropped-{Guid.NewGuid():N}.mp4");
            await File.WriteAllTextAsync(path, "fixture", TestContext.Current.CancellationToken).ConfigureAwait(true);
            using var file = Assert.IsAssignableFrom<IStorageFile>(
                await popup.StorageProvider.TryGetFileFromPathAsync(path).ConfigureAwait(true));
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(file));
            var enter = new DragEventArgs(DragDrop.DragEnterEvent, transfer, preview, default, KeyModifiers.None);
            preview.RaiseEvent(enter);
            Assert.Equal(DragDropEffects.Copy, enter.DragEffects);
            Assert.True(highlight.IsVisible);

            var over = new DragEventArgs(DragDrop.DragOverEvent, transfer, preview, default, KeyModifiers.None);
            preview.RaiseEvent(over);
            Assert.Equal(DragDropEffects.Copy, over.DragEffects);
            Assert.True(highlight.IsVisible);

            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(model.VideoPath) && model.VideoPath == path) loaded.TrySetResult();
            }
            model.PropertyChanged += OnChanged;
            try
            {
                var drop = new DragEventArgs(DragDrop.DropEvent, transfer, preview, default, KeyModifiers.None);
                preview.RaiseEvent(drop);
                Assert.Equal(DragDropEffects.Copy, drop.DragEffects);
                Assert.False(highlight.IsVisible);
                var frame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
                Assert.Equal(path, frame.Input);
                await frame.SucceedAsync().ConfigureAwait(true);
                await loaded.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
                Assert.True(model.HasPreview);
                Assert.NotNull(model.Source);
            }
            finally
            {
                model.PropertyChanged -= OnChanged;
            }
        }

        Assert.Empty(fixture.Picker.Tokens);
    }

    [AvaloniaFact]
    public async Task ANewDropCancelsAnEarlierPreviewAndKeepsTheNewestVideo()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var model = fixture.Child;
        var first = model.LoadDroppedVideoAsync(fixture.PathFor("first.mp4"));
        var firstFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        var secondPath = fixture.PathFor("second.mp4");
        var second = model.LoadDroppedVideoAsync(secondPath);
        var secondFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);

        Assert.True(firstFrame.Token.IsCancellationRequested);
        await secondFrame.SucceedAsync().ConfigureAwait(true);
        await second.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        await firstFrame.SucceedAsync().ConfigureAwait(true);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(secondPath, model.VideoPath);
        Assert.True(firstFrame.Stream!.IsDisposed);
    }

    [AvaloniaFact]
    public async Task DroppingMultipleFilesShowsAnErrorAndDoesNotStartLoading()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var view = new ViewDelogo { DataContext = fixture.Child };
        var zone = view.FindControl<Border>("NameVideoPreview")!;
        var firstPath = fixture.PathFor("first.mp4");
        var secondPath = fixture.PathFor("second.mp4");
        await File.WriteAllTextAsync(firstPath, "fixture", TestContext.Current.CancellationToken).ConfigureAwait(true);
        await File.WriteAllTextAsync(secondPath, "fixture", TestContext.Current.CancellationToken).ConfigureAwait(true);
        var storageWindow = new Window();
        using var firstFile = Assert.IsAssignableFrom<IStorageFile>(
            await storageWindow.StorageProvider.TryGetFileFromPathAsync(firstPath).ConfigureAwait(true));
        using var secondFile = Assert.IsAssignableFrom<IStorageFile>(
            await storageWindow.StorageProvider.TryGetFileFromPathAsync(secondPath).ConfigureAwait(true));
        using var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateFile(firstFile));
        transfer.Add(DataTransferItem.CreateFile(secondFile));
        var drop = new DragEventArgs(DragDrop.DropEvent, transfer, zone, default, KeyModifiers.None);

        zone.RaiseEvent(drop);

        Assert.Equal(DragDropEffects.None, drop.DragEffects);
        Assert.NotEmpty(fixture.Child.ProgressText);
        Assert.Empty(fixture.Runner.Calls);
    }

    [AvaloniaFact]
    public async Task SeekingKeepsTheLatestRequestedFrameAndTheWatermarkSelection()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var path = fixture.PathFor("video.mp4");
        var original = await fixture.LoadPreviewAsync(path).ConfigureAwait(true);
        var model = fixture.Child;
        model.WatermarkArea = new Rect(10, 20, 30, 40);

        var first = model.SeekPreviewAsync(TimeSpan.FromSeconds(3));
        var firstFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        var second = model.SeekPreviewAsync(TimeSpan.FromSeconds(17));
        var secondFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);

        Assert.True(firstFrame.Token.IsCancellationRequested);
        Assert.Equal(path, secondFrame.Input);
        Assert.Equal(TimeSpan.FromSeconds(17), secondFrame.Timestamp);
        await secondFrame.SucceedAsync().ConfigureAwait(true);
        await second.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        await firstFrame.SucceedAsync().ConfigureAwait(true);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(path, model.VideoPath);
        Assert.Equal(new Rect(10, 20, 30, 40), model.WatermarkArea);
        AssertDisposed(original);
        Assert.True(firstFrame.Stream!.IsDisposed);
        Assert.NotNull(model.Source);
    }

    [AvaloniaFact]
    public async Task TrackingWaitsUntilTheSelectedPreviewFrameIsReady()
    {
        var track = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(track));
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("seeking.mp4")).ConfigureAwait(true);
        var model = fixture.Child;

        model.SetPreviewSeeking(true);
        Assert.False(model.CanTrackWatermark);
        var previousCalls = fixture.Runner.Calls.Length;
        await fixture.StartTracking().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(previousCalls, fixture.Runner.Calls.Length);
        Assert.False(model.IsDelogoRunning);

        model.SetPreviewSeeking(false);
        Assert.True(model.CanTrackWatermark);
        var tracking = fixture.StartTracking();
        var frame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await frame.SucceedAsync().ConfigureAwait(true);
        await tracking.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(model.HasWatermarkTrack);
    }

    [AvaloniaFact]
    public async Task SeekingPastTheLastFrameRetriesEarlierAndReportsTheUsablePosition()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("slow-video.mp4")).ConfigureAwait(true);

        var seek = fixture.Child.SeekPreviewAsync(TimeSpan.FromSeconds(15), retryEarlier: true);
        var pastEnd = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(15), pastEnd.Timestamp);
        pastEnd.Fail();
        var retry = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromMilliseconds(14990), retry.Timestamp);
        retry.Fail();
        var beforeLast = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromMilliseconds(14980), beforeLast.Timestamp);
        await beforeLast.SucceedAsync().ConfigureAwait(true);

        Assert.Equal(TimeSpan.FromMilliseconds(14980), await seek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.NotNull(fixture.Child.Source);
    }

    [AvaloniaFact]
    public async Task ANewSeekCancelsAnEarlierEndOfVideoRetry()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("retry-cancel.mp4")).ConfigureAwait(true);

        var first = fixture.Child.SeekPreviewAsync(TimeSpan.FromSeconds(15), retryEarlier: true);
        var pastEnd = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        pastEnd.Fail();
        var retry = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        var second = fixture.Child.SeekPreviewAsync(TimeSpan.FromSeconds(3));
        var current = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        Assert.True(retry.Token.IsCancellationRequested);
        await current.SucceedAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(3), await second.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        await retry.SucceedAsync().ConfigureAwait(true);
        Assert.Null(await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.True(retry.Stream!.IsDisposed);
    }

    [AvaloniaFact]
    public async Task ASuccessfulSeekClearsAnEarlierPreviewError()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("seek-recovery.mp4")).ConfigureAwait(true);

        var failedSeek = fixture.Child.SeekPreviewAsync(TimeSpan.FromSeconds(15));
        var failed = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        failed.Fail();
        Assert.Null(await failedSeek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.NotEmpty(fixture.Child.ProgressText);

        var recoveredSeek = fixture.Child.SeekPreviewAsync(TimeSpan.FromSeconds(3));
        var recovered = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await recovered.SucceedAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(3), await recoveredSeek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Empty(fixture.Child.ProgressText);
    }

    [AvaloniaFact]
    public async Task FailedSeekCannotUseTheOldImageForTrackingOrManualEditsAndRetryRestoresThem()
    {
        var complete = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Tracked);
        WatermarkTrack? exported = null;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(complete),
            (_, _, track, _, _) => { exported = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("failed-seek-tracked.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var tracking = fixture.StartTracking();
        var first = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await first.SucceedAsync().ConfigureAwait(true);
        await tracking.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        model.SetPreviewPosition(TimeSpan.FromSeconds(2));
        model.SetPreviewSeeking(true);
        var seek = model.SeekPreviewAsync(TimeSpan.FromSeconds(2));
        var failed = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        failed.Fail();
        Assert.Null(await seek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        model.SetPreviewSeeking(false);

        Assert.False(model.CanTrackWatermark);
        Assert.True(model.CanExportTracked);
        var area = model.WatermarkArea;
        model.MarkIssueHereCommand.Execute(null);
        model.WatermarkArea = new Rect(8, 9, 1, 1);
        model.LogoX = 7;
        Assert.False(model.HasUnresolvedTrack);
        Assert.Equal(area, model.WatermarkArea);
        Assert.Equal((int)area.X, model.LogoX);
        var calls = fixture.Runner.Calls.Length;
        await fixture.StartTracking().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(calls, fixture.Runner.Calls.Length);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Same(complete, exported);

        var retry = model.SeekPreviewAsync(TimeSpan.FromSeconds(2));
        var recovered = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await recovered.SucceedAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(2), await retry.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.True(model.CanTrackWatermark);
        model.MarkIssueHereCommand.Execute(null);
        Assert.True(model.HasUnresolvedTrack);
    }

    [AvaloniaFact]
    public async Task FailedSeekCannotMarkAnUnresolvedTailAbsentAndLoadingANewVideoRestoresTracking()
    {
        var partial = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain);
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(partial));
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("failed-seek-partial.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var tracking = fixture.StartTracking();
        var first = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await first.SucceedAsync().ConfigureAwait(true);
        await tracking.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        model.SetPreviewPosition(TimeSpan.FromSeconds(2));
        model.SetPreviewSeeking(true);
        var seek = model.SeekPreviewAsync(TimeSpan.FromSeconds(2));
        var failed = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        failed.Fail();
        Assert.Null(await seek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        model.SetPreviewSeeking(false);
        model.MarkAbsentCommand.Execute(null);
        Assert.True(model.HasUnresolvedTrack);
        Assert.False(model.CanTrackWatermark);

        await fixture.LoadPreviewAsync(fixture.PathFor("new-after-failure.mp4")).ConfigureAwait(true);
        Assert.True(model.CanTrackWatermark);
        Assert.False(model.HasWatermarkTrack);
        Assert.Equal(TimeSpan.Zero, model.PreviewPosition);
    }

    [AvaloniaFact]
    public async Task AStaleFailedSeekCannotInvalidateANewerSuccessfulPreview()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("stale-failure.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var oldSeek = model.SeekPreviewAsync(TimeSpan.FromSeconds(2));
        var oldFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        var currentSeek = model.SeekPreviewAsync(TimeSpan.FromSeconds(3));
        var currentFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        Assert.True(oldFrame.Token.IsCancellationRequested);
        await currentFrame.SucceedAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(3), await currentSeek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        oldFrame.Fail();
        Assert.Null(await oldSeek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Equal(TimeSpan.FromSeconds(3), model.PreviewPosition);
        Assert.True(model.CanTrackWatermark);
        Assert.Empty(model.ProgressText);
    }

    [AvaloniaFact]
    public async Task AFrameFinishingAfterTheSelectedPositionChangesCannotReplaceThePreview()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var original = await fixture.LoadPreviewAsync(fixture.PathFor("stale-position.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var oldSeek = model.SeekPreviewAsync(TimeSpan.FromSeconds(2));
        var oldFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        model.SetPreviewPosition(TimeSpan.FromSeconds(3));
        await oldFrame.SucceedAsync().ConfigureAwait(true);
        Assert.Null(await oldSeek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Same(original, model.Source);
        Assert.False(model.CanTrackWatermark);
        Assert.True(oldFrame.Stream!.IsDisposed);

        var seek = model.SeekPreviewAsync(TimeSpan.FromSeconds(3));
        var current = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await current.SucceedAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(3), await seek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.True(model.CanTrackWatermark);
    }

    [AvaloniaFact]
    public async Task MarkingAnAbsentGapCannotCrossAResolvedFrameOrStartTracking()
    {
        var partial = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);
        var trackerCalls = 0;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) =>
        {
            trackerCalls++;
            return Task.FromResult(partial);
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("gap-crosses-tracked.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var tracking = fixture.StartTracking();
        var first = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await first.SucceedAsync().ConfigureAwait(true);
        await tracking.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(model.HasUnresolvedTrack);
        Assert.Equal(1, trackerCalls);

        var seek = model.SeekPreviewAsync(TimeSpan.FromSeconds(4));
        var frame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await frame.SucceedAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(4), await seek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        model.MarkGapAbsent = true;
        var calls = fixture.Runner.Calls.Length;
        var blocked = fixture.StartTracking();
        await DrainAsync().ConfigureAwait(true);
        Assert.Equal(calls, fixture.Runner.Calls.Length);
        await blocked.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(1, trackerCalls);
        Assert.True(model.HasUnresolvedTrack);
        Assert.True(model.MarkGapAbsent);
        Assert.NotEmpty(model.ProgressText);
    }

    [AvaloniaFact]
    public async Task AUserCanCorrectAnAbsentFrameBySelectingItAsTheNewAnchor()
    {
        var tracks = new Queue<WatermarkTrack>();
        tracks.Enqueue(RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Absent, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain));
        tracks.Enqueue(RepairTrack(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked));
        WatermarkTrack? exported = null;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(tracks.Dequeue()),
            (_, _, track, _, _) => { exported = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("correct-absent-anchor.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var first = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        await fixture.SeekPreviewAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        model.MarkGapAbsent = true;
        var resumed = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await resumed.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(model.HasUnresolvedTrack);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.NotNull(exported);
        Assert.Equal(WatermarkFrameState.Absent, exported.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.FromSeconds(3)).State);
    }

    [AvaloniaFact]
    public Task EditingAnAbsentFrameInACompleteTailPreservesEarlierTrack() =>
        CheckEditingACompleteAbsentFrameAsync(
            [WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Absent,
                WatermarkFrameState.Absent, WatermarkFrameState.Absent], 3);

    [AvaloniaFact]
    public Task EditingACompleteAbsentFramePreservesTheLaterTrackedSection() =>
        CheckEditingACompleteAbsentFrameAsync(
            [WatermarkFrameState.Tracked, WatermarkFrameState.Absent, WatermarkFrameState.Absent,
                WatermarkFrameState.Tracked, WatermarkFrameState.Tracked], 1);

    [AvaloniaFact]
    public async Task UserCanReopenAnAbsentTailAndTrackItAgain()
    {
        var original = RepairTrack(WatermarkFrameState.Tracked, WatermarkFrameState.Absent,
            WatermarkFrameState.Absent, WatermarkFrameState.Absent, WatermarkFrameState.Absent);
        var resumed = RepairTrack(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var responses = new Queue<WatermarkTrack>([original, resumed]);
        WatermarkTrack? exported = null;
        var fixture = new Fixture((_, _, _, _, _, _, _, _, _) => Task.FromResult(responses.Dequeue()),
            (_, _, track, _, _) => { exported = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("reopen-absent-tail.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var first = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        await fixture.SeekPreviewAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        Assert.True(model.CanReopenAbsent);
        Assert.False(model.CanMarkManualIssue);
        model.SetPreviewSeeking(true);
        model.ReopenAbsentCommand.Execute(null);
        Assert.False(model.HasUnresolvedTrack);
        model.SetPreviewSeeking(false);
        model.ReopenAbsentCommand.Execute(null);
        Assert.True(model.HasUnresolvedTrack);
        Assert.Equal(TimeSpan.FromSeconds(2), model.FirstTrackIssue);
        var retrack = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await retrack.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(model.HasUnresolvedTrack);

        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.NotNull(exported);
        Assert.Equal(WatermarkFrameState.Absent, exported.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Tracked, exported.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    private static async Task CheckEditingACompleteAbsentFrameAsync(WatermarkFrameState[] states, int selectedIndex)
    {
        var original = RepairTrack(states);
        var resumedFrames = states.Select((_, index) => new WatermarkFrame(
            new WatermarkPosition(index == selectedIndex ? 9 : index, index == selectedIndex ? 12 : index),
            index == selectedIndex ? 2 : 1, 1,
            index == selectedIndex ? WatermarkFrameState.Tracked : WatermarkFrameState.Uncertain)).ToArray();
        var resumed = new WatermarkTrack(resumedFrames, Enumerable.Range(0, states.Length).Select(index => (double)index).ToArray());
        var responses = new Queue<WatermarkTrack>([original, resumed]);
        Rect? actualAnchor = null;
        TimeSpan? actualTime = null;
        WatermarkTrack? exported = null;
        var fixture = new Fixture((_, _, x, y, width, height, time, _, _) =>
        {
            if (responses.Count == 1) { actualAnchor = new Rect(x, y, width, height); actualTime = time; }
            return Task.FromResult(responses.Dequeue());
        }, (_, _, track, _, _) => { exported = track; return Task.FromResult(true); });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("edit-complete-absent.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var first = fixture.StartTracking();
        await (await fixture.Runner.NextFrameAsync().ConfigureAwait(true)).SucceedAsync().ConfigureAwait(true);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(model.HasUnresolvedTrack);

        var view = new ViewDelogo { DataContext = model };
        var window = new Window { Width = 1000, Height = 800, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            var preview = Assert.Single(view.GetVisualDescendants().OfType<VideoFramePreview>());
            var selectedTime = TimeSpan.FromSeconds(selectedIndex);
            await fixture.SeekPreviewAsync(selectedTime).ConfigureAwait(true);
            preview.WatermarkRect = new Rect(9, 12, 2, 1);
            await DrainAsync().ConfigureAwait(true);
            Assert.Equal(new Rect(9, 12, 2, 1), model.WatermarkArea);
            Assert.True(model.HasUnresolvedTrack);
            Assert.Equal(selectedTime, model.FirstTrackIssue);

            var retry = fixture.StartTracking();
            var anchorFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
            Assert.Equal(selectedTime, anchorFrame.Timestamp);
            await anchorFrame.SucceedAsync().ConfigureAwait(true);
            await retry.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(new Rect(9, 12, 2, 1), actualAnchor);
            Assert.Equal(selectedTime, actualTime);
            Assert.False(model.HasUnresolvedTrack);
            await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.NotNull(exported);
            for (var index = 0; index < states.Length; index++)
            {
                var frame = exported.FrameAt(TimeSpan.FromSeconds(index));
                Assert.Equal(index == selectedIndex ? WatermarkFrameState.Tracked : states[index], frame.State);
                Assert.Equal(index == selectedIndex ? new WatermarkPosition(9, 12) : new WatermarkPosition(index, index), frame.Position);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ClosingPreviewDuringPlaybackReloadsAnEditableFrame()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var path = fixture.PathFor("close-playing.mp4");
        await fixture.LoadPreviewAsync(path).ConfigureAwait(true);
        var model = fixture.Child;
        var popup = new DelogoPreviewWindow { DataContext = model };
        popup.Show();
        model.SetPreviewPosition(TimeSpan.FromSeconds(1), isPlayback: true);
        model.UpdatePlaybackFrame(path, [20, 30, 40, 255], 1, 1, 4);
        Assert.False(model.CanTrackWatermark);
        popup.Close();

        var request = await fixture.Runner.NextFrameAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(1), request.Timestamp);
        await request.SucceedAsync().ConfigureAwait(true);
        await DrainAsync().ConfigureAwait(true);
        Assert.True(model.CanTrackWatermark);
    }

    [AvaloniaFact]
    public async Task PlaybackFramesReuseTheImageAndKeepSourceCoordinates()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var path = fixture.PathFor("video.mp4");
        await fixture.LoadPreviewAsync(path).ConfigureAwait(true);
        var model = fixture.Child;
        model.WatermarkArea = new Rect(1, 1, 2, 2);
        var pixels = new byte[64];
        pixels[0] = 42;
        pixels[32] = 99;

        model.UpdatePlaybackFrame(path, pixels, 2, 2, 32);
        var frame = Assert.IsType<WriteableBitmap>(model.Source);
        Assert.False(model.CanTrackWatermark);
        Assert.True(model.CanNavigatePreview);
        Assert.Equal(new PixelSize(2, 2), frame.PixelSize);
        Assert.Equal(1, model.FrameRevision);
        Assert.Equal(new Rect(1, 1, 2, 2), model.WatermarkArea);
        model.UpdatePlaybackFrame(path, pixels, 2, 2, 32);
        Assert.Equal(2, model.FrameRevision);
        Assert.Same(frame, model.Source);
        model.UpdatePlaybackFrame(fixture.PathFor("old.mp4"), pixels, 2, 2, 32);
        Assert.Equal(2, model.FrameRevision);
        Assert.Same(frame, model.Source);
        await fixture.SeekPreviewAsync(TimeSpan.Zero).ConfigureAwait(true);
        Assert.True(model.CanTrackWatermark);
    }

    [AvaloniaFact]
    public async Task PaintedMaskSurvivesReopeningPreviewAndCanBeCleared()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("mask-reopen.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        Assert.True(model.SetPaintedMask(1, 1, [255]));
        var first = new DelogoPreviewWindow { DataContext = model };
        first.Show();
        Assert.Equal(255, first.FindControl<VideoFramePreview>("Preview")!.GetPaintedMask()!.Pixels[0]);
        first.Close();
        Assert.True(model.HasPaintedMask);

        var second = new DelogoPreviewWindow { DataContext = model };
        try
        {
            second.Show();
            var preview = second.FindControl<VideoFramePreview>("Preview")!;
            Assert.Equal(255, preview.GetPaintedMask()!.Pixels[0]);
            model.SetPreviewSeeking(false);
            preview.ClearPaintedMask();
            Assert.False(model.HasPaintedMask);
        }
        finally { second.Close(); }
    }

    [AvaloniaFact]
    public async Task ReloadingSameVideoPathAlsoClearsMaskInOpenPreview()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var path = fixture.PathFor("same-path.mp4");
        await fixture.LoadPreviewAsync(path).ConfigureAwait(true);
        var model = fixture.Child;
        var popup = new DelogoPreviewWindow { DataContext = model };
        try
        {
            popup.Show();
            model.SetPreviewSeeking(false);
            var preview = popup.FindControl<VideoFramePreview>("Preview")!;
            preview.SetPaintedMask(1, 1, [255]);
            Assert.True(model.HasPaintedMask);
            var reload = fixture.Select(path);
            var nextFrame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
            await nextFrame.SucceedAsync().ConfigureAwait(true);
            await reload.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.False(model.HasPaintedMask);
            Assert.Null(preview.GetPaintedMask());
        }
        finally { popup.Close(); }
    }

    [AvaloniaFact]
    public async Task PreviewMaskIsPassedToMaskedExportInsteadOfRectangleExport()
    {
        (string Input, string Output, int Width, int Height, byte[] Pixels)? exported = null;
        var fixture = new Fixture(maskedDelogo: (input, output, width, height, pixels, _, _) =>
        {
            exported = (input, output, width, height, pixels.ToArray());
            return Task.FromResult(true);
        });
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var path = fixture.PathFor("mask-export.mp4");
        await fixture.LoadPreviewAsync(path).ConfigureAwait(true);
        var model = fixture.Child;
        var popup = new DelogoPreviewWindow { DataContext = model };
        try
        {
            popup.Show();
            model.SetPreviewSeeking(false);
            var preview = popup.FindControl<VideoFramePreview>("Preview")!;
            preview.SetPaintedMask(1, 1, [255]);
            Assert.True(model.HasPaintedMask);
        }
        finally { popup.Close(); }
        model.SetPreviewSeeking(false);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.NotNull(exported);
        Assert.Equal(path, exported.Value.Input);
        Assert.Equal(1, exported.Value.Width);
        Assert.Equal(1, exported.Value.Height);
        Assert.Equal(new byte[] { 255 }, exported.Value.Pixels);
        Assert.Equal(0, fixture.Runner.DelogoCount);
    }

    [AvaloniaFact]
    public async Task BusyMaskPreviewBlocksExportAndDiscardsResultsAfterMaskClears()
    {
        var after = new TaskCompletionSource<MemoryStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture(maskedFrame: (_, _, _, _, _, _) => after.Task);
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("preview-busy.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        Assert.True(model.SetPaintedMask(1, 1, [255]));
        var pending = model.CreateMaskedPreviewAsync(CancellationToken.None);
        Assert.True(model.IsMaskPreviewBusy);
        Assert.False(model.CanStartDelogo);
        Assert.False(model.CanPreviewPaintedMask);
        var original = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await original.SucceedAsync().ConfigureAwait(true);
        model.ClearPaintedMask();
        var repaired = new PreviewStream();
        await using var repairedLease = repaired.ConfigureAwait(true);
        after.SetResult(repaired);
        Assert.Null(await pending.ConfigureAwait(true));
        Assert.False(model.IsMaskPreviewBusy);
        Assert.True(original.Stream!.IsDisposed);
        Assert.True(repaired.IsDisposed);
        Assert.False(model.HasPaintedMask);
    }

    private static void AssertDisposed(Bitmap bitmap) =>
        Assert.Throws<ObjectDisposedException>(() => _ = bitmap.PixelSize);

    private static async Task DrainAsync() =>
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("downkyi-delogo-preview-");
        private readonly List<Task> _commands = [];

        public Fixture(
            Func<string, byte[], int, int, int, int, TimeSpan, Action<int>?, CancellationToken, Task<WatermarkTrack>>? track = null,
            Func<string, string, WatermarkTrack, Action<string>?, CancellationToken, Task<bool>>? trackedDelogo = null,
            Func<string, string, int, int, byte[], Action<string>?, CancellationToken, Task<bool>>? maskedDelogo = null,
            Func<string, TimeSpan, int, int, byte[], CancellationToken, Task<MemoryStream>>? maskedFrame = null)
        {
            DesktopTestResources.EnsureProductThemeResources();
            DesktopInteractionContext? interactions = null;
            Navigation = new AvaloniaNavigationService(route => route switch
            {
                AppRoute.Toolbox => new ToolboxViewModel(interactions!),
                AppRoute.Delogo => new DelogoViewModel(interactions!, Picker, Runner.ExtractFrameAsync,
                    Runner.DelogoAsync, NullLogger<DelogoViewModel>.Instance, track, trackedDelogo, maskedDelogo, maskedFrame)
                { AutoTrackMoving = false },
                _ => new ViewModelBase(interactions!)
            }, action => action());
            interactions = new DesktopInteractionContext(new Notifications(), Navigation, new UnusedDialogs());
        }

        public ControlledPicker Picker { get; } = new();
        public ControlledMedia Runner { get; } = new();
        public AvaloniaNavigationService Navigation { get; }
        public ToolboxViewModel Parent => (ToolboxViewModel)Navigation.GetActiveView(AppNavigationRegion.Main)!;
        public DelogoViewModel Child => (DelogoViewModel)Navigation.GetActiveView(AppNavigationRegion.Toolbox)!;
        public string PathFor(string name) => Path.Combine(_directory.FullName, name);

        public async Task EnterDelogoAsync()
        {
            Navigation.Navigate(new AppNavigationRequest(AppRoute.Toolbox));
            await DrainAsync().ConfigureAwait(true);
            OpenDelogo();
        }

        public void OpenDelogo() => Parent.LeftTabHeadersCommand.Execute(Parent.TabHeaders.Single(tab => tab.Id == 1));

        public Task Select(string? path)
        {
            Picker.Responses.Enqueue(_ => Task.FromResult(path));
            return StartSelect();
        }

        public Task StartSelect() => Execute(Child.SelectVideoCommand);
        public Task StartDelogo() => Execute(Child.DelogoCommand);
        public Task StartTracking() => Execute(Child.TrackWatermarkCommand);
        public Task StartTrackingFromPreview(Button button) =>
            Execute(Child.TrackWatermarkCommand, () => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));

        public async Task<Bitmap> LoadPreviewAsync(string path)
        {
            var completion = Select(path);
            var frame = await Runner.NextFrameAsync().ConfigureAwait(true);
            Assert.Equal(path, frame.Input);
            Assert.Equal(TimeSpan.Zero, frame.Timestamp);
            await frame.SucceedAsync().ConfigureAwait(true);
            await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(path, Child.VideoPath);
            Assert.True(frame.Stream!.IsDisposed);
            Assert.Equal(new PixelSize(1, 1), Assert.IsType<Bitmap>(Child.Source).PixelSize);
            return Assert.IsType<Bitmap>(Child.Source);
        }

        public async Task SeekPreviewAsync(TimeSpan position)
        {
            var completion = Child.SeekPreviewAsync(position);
            var frame = await Runner.NextFrameAsync().ConfigureAwait(true);
            Assert.Equal(position, frame.Timestamp);
            await frame.SucceedAsync().ConfigureAwait(true);
            Assert.Equal(position, await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        }

        private Task Execute(DownKyiAsyncDelegateCommand command, Action? invoke = null)
        {
            Assert.True(command.CanExecute(null));
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = false;
            EventHandler? handler = null;
            handler = (_, _) =>
            {
                if (!started) { started = true; return; }
                command.CanExecuteChanged -= handler;
                completion.TrySetResult();
            };
            command.CanExecuteChanged += handler;
            if (invoke == null) command.Execute(null);
            else invoke();
            _commands.Add(completion.Task);
            return completion.Task;
        }

        public async ValueTask DisposeAsync()
        {
            Navigation.Dispose();
            Picker.CancelPending();
            Runner.FailPending();
            await Task.WhenAll(_commands).WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.All(Runner.Calls.Where(call => call.Stream != null), call => Assert.True(call.Stream!.IsDisposed));
            _directory.Delete(recursive: true);
        }
    }

    private sealed class ControlledMedia
    {
        private readonly Channel<FrameCall> _frames = Channel.CreateUnbounded<FrameCall>();
        private readonly Channel<DelogoCall> _delogo = Channel.CreateUnbounded<DelogoCall>();
        private readonly ConcurrentQueue<FrameCall> _calls = [];
        private readonly ConcurrentQueue<DelogoCall> _delogoCalls = [];
        private volatile bool _closing;
        public FrameCall[] Calls => _calls.ToArray();
        public int DelogoCount => _delogoCalls.Count;

        public Task<MemoryStream> ExtractFrameAsync(string input, TimeSpan timestamp, CancellationToken token)
        {
            var call = new FrameCall(input, timestamp, token);
            _calls.Enqueue(call);
            Assert.True(_frames.Writer.TryWrite(call));
            if (_closing) call.Fail();
            return call.Response.Task;
        }

        public Task<bool> DelogoAsync(string input, string output, int x, int y, int width, int height,
            Action<string>? append, CancellationToken token)
        {
            var call = new DelogoCall(input, output, new Rect(x, y, width, height), append, token);
            _delogoCalls.Enqueue(call);
            Assert.True(_delogo.Writer.TryWrite(call));
            if (_closing) call.Response.TrySetResult(false);
            return call.Response.Task;
        }

        public async Task<FrameCall> NextFrameAsync() =>
            await _frames.Reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        public async Task<DelogoCall> NextDelogoAsync() =>
            await _delogo.Reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        public void FailPending()
        {
            _closing = true;
            foreach (var call in Calls) call.Fail();
            foreach (var call in _delogoCalls) call.Response.TrySetResult(false);
        }
    }

    private sealed record FrameCall(string Input, TimeSpan Timestamp, CancellationToken Token)
    {
        public TaskCompletionSource<MemoryStream> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PreviewStream? Stream { get; private set; }
        public void Fail() => Response.TrySetException(new InvalidOperationException("fixture"));
        public Task SucceedAsync()
        {
            Stream = new PreviewStream();
            Response.SetResult(Stream);
            return Task.CompletedTask;
        }
    }

    private sealed class PreviewStream() : MemoryStream(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jCeoAAAAASUVORK5CYII="))
    {
        public bool IsDisposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed record DelogoCall(string Input, string Output, Rect Area, Action<string>? Append, CancellationToken Token)
    {
        public TaskCompletionSource<bool> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SucceedAsync()
        {
            Response.SetResult(true);
            return Task.CompletedTask;
        }
    }

    private sealed class ControlledPicker : IFilePickerService
    {
        private readonly List<TaskCompletionSource<string?>> _pending = [];
        public Queue<Func<CancellationToken, Task<string?>>> Responses { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public TaskCompletionSource<string?> Defer()
        {
            var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Add(response);
            Responses.Enqueue(_ => response.Task);
            return response;
        }

        public void CancelPending()
        {
            foreach (var response in _pending) response.TrySetCanceled();
        }

        public Task<string?> SelectVideoAsync(CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            return Responses.Dequeue()(cancellationToken);
        }

        public Task<string?> SelectFolderAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> SelectVideosAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Notifications : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised { add { } remove { } }
        public void Show(string message) { }
    }

    private sealed class UnusedDialogs : IAppDialogService
    {
        public Task<AppDialogResult> ShowAsync(AppDialogRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
