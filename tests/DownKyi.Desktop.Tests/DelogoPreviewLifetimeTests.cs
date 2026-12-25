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
using DownKyi.Application.Media;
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
    public async Task CancelingAReplacementPickerCannotLeaveTheOldPreviewPermanentlyLoading()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var model = fixture.Child;
        var original = await fixture.LoadPreviewAsync(fixture.PathFor("original.mp4")).ConfigureAwait(true);
        var previous = model.ProgressText;
        var replacement = model.LoadDroppedVideoAsync(fixture.PathFor("pending.mp4"));
        var frame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        Assert.NotEqual(previous, model.ProgressText);

        await fixture.Select(null).WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(frame.Token.IsCancellationRequested);
        await frame.SucceedAsync().ConfigureAwait(true);
        await replacement.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Same(original, model.Source);
        Assert.Equal(previous, model.ProgressText);
    }

    [AvaloniaFact]
    public async Task LateProgressFromThePrecedingExportCannotReplaceCurrentProgress()
    {
        var fixture = new Fixture();
        fixture.Runner.FrameSize = 160;
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var model = fixture.Child;
        await fixture.LoadPreviewAsync(fixture.PathFor("source.webm")).ConfigureAwait(true);
        var first = fixture.StartDelogo();
        var preceding = await fixture.Runner.NextDelogoAsync().ConfigureAwait(true);
        await preceding.SucceedAsync().ConfigureAwait(true);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        var second = fixture.StartDelogo();
        var current = await fixture.Runner.NextDelogoAsync().ConfigureAwait(true);
        current.Append!("frame= 10 time=00:00:01.00 speed=1.5x");
        await DrainAsync().ConfigureAwait(true);
        preceding.Append!("frame= 50 time=00:00:05.00 speed=1.5x");
        await DrainAsync().ConfigureAwait(true);
        var progress = model.ProgressText;
        await current.SucceedAsync().ConfigureAwait(true);
        await second.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Contains("00:00:01.00", progress, StringComparison.Ordinal);
        Assert.DoesNotContain("00:00:05.00", model.Status, StringComparison.Ordinal);
    }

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
        fixture.Runner.FrameSize = 160;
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
        fixture.Runner.FrameSize = 160;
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
    public async Task LoaderFailureWhileOpeningVideoShowsActionableMessage()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var selection = fixture.Select(fixture.PathFor("input.mp4"));
        var frame = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        frame.Response.SetException(new FfmpegRuntimeCompatibilityException(FfmpegRuntimeCompatibilityKind.Libva));
        await selection.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(DelogoViewModel.PreviewFailureMessage(new FfmpegRuntimeCompatibilityException(FfmpegRuntimeCompatibilityKind.Libva)),
            fixture.Child.ProgressText);
        Assert.Contains("libva", fixture.Child.ProgressText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fixture.PathFor("input.mp4"), fixture.Child.ProgressText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task LoaderFailureDuringExportShowsActionableMessageWithoutRawPaths()
    {
        var fixture = new Fixture();
        fixture.Runner.FrameSize = 160;
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("input.mp4")).ConfigureAwait(true);
        var export = fixture.StartDelogo();
        var call = await fixture.Runner.NextDelogoAsync().ConfigureAwait(true);
        call.Append!("ffmpeg: symbol lookup error: /private/path/libavutil.so: undefined symbol: vaMapBuffer2");
        call.Append!("FFmpeg exited with an error.");
        call.Response.SetException(new FfmpegRuntimeCompatibilityException(FfmpegRuntimeCompatibilityKind.Libva));
        await export.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        await DrainAsync().ConfigureAwait(true);
        Assert.Contains("libva", fixture.Child.ProgressText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/private/path", fixture.Child.Status, StringComparison.Ordinal);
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
    public async Task FailedSeekBlocksManualEditingUntilAFrameIsLoaded()
    {
        var fixture = new Fixture();
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("failed-seek.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var area = model.WatermarkArea;
        var seek = model.SeekPreviewAsync(TimeSpan.FromSeconds(2));
        var failed = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        failed.Fail();
        Assert.Null(await seek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.False(model.CanEditWatermark);
        Assert.False(model.SetPaintedMask(1, 1, [255]));
        model.WatermarkArea = new Rect(8, 9, 1, 1);
        model.LogoX = 7;
        Assert.Equal(area, model.WatermarkArea);
        Assert.Equal((int)area.X, model.LogoX);
        var retry = model.SeekPreviewAsync(TimeSpan.FromSeconds(2));
        var recovered = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await recovered.SucceedAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(2), await retry.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.True(model.CanEditWatermark);
        Assert.True(model.SetPaintedMask(1, 1, [255]));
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
        Assert.True(model.CanEditWatermark);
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
        Assert.False(model.CanEditWatermark);
        Assert.True(oldFrame.Stream!.IsDisposed);

        var seek = model.SeekPreviewAsync(TimeSpan.FromSeconds(3));
        var current = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        await current.SucceedAsync().ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(3), await seek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.True(model.CanEditWatermark);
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
        Assert.False(model.CanEditWatermark);
        popup.Close();

        var request = await fixture.Runner.NextFrameAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(1), request.Timestamp);
        await request.SucceedAsync().ConfigureAwait(true);
        await DrainAsync().ConfigureAwait(true);
        Assert.True(model.CanEditWatermark);
    }

    [AvaloniaFact]
    public async Task RectangleExportRejectsEdgesAndRoundedCoordinatesOutsideTheFrame()
    {
        var fixture = new Fixture();
        fixture.Runner.FrameSize = 160;
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("rectangle.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        Rect[] invalid = [new(0, 20, 30, 30), new(20, 0, 30, 30), new(130, 20, 30, 30),
            new(20, 130, 30, 30), new(0.4, 20, 30, 30), new(1.6, 20, 157.6, 30)];
        foreach (var rectangle in invalid)
        {
            model.WatermarkArea = rectangle;
            await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(0, fixture.Runner.DelogoCount);
            Assert.NotEmpty(model.ProgressText);
        }

        model.WatermarkArea = new Rect(1, 1, 158, 158);
        model.LogoX = 0;
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(0, fixture.Runner.DelogoCount);
        model.LogoX = 1;
        model.LogoWidth = 159;
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(0, fixture.Runner.DelogoCount);
        model.LogoWidth = 158;
        var export = fixture.StartDelogo();
        var call = await fixture.Runner.NextDelogoAsync().ConfigureAwait(true);
        Assert.Equal(new Rect(1, 1, 158, 158), call.Area);
        await call.SucceedAsync().ConfigureAwait(true);
        await export.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
    }

    [AvaloniaFact]
    public async Task SwitchingToATinyVideoRejectsRectangleExport()
    {
        var fixture = new Fixture();
        fixture.Runner.FrameSize = 160;
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("large.mp4")).ConfigureAwait(true);
        fixture.Runner.FrameSize = 1;
        await fixture.LoadPreviewAsync(fixture.PathFor("tiny.mp4")).ConfigureAwait(true);
        await fixture.StartDelogo().WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(0, fixture.Runner.DelogoCount);
        Assert.NotEmpty(fixture.Child.ProgressText);
    }

    [AvaloniaFact]
    public async Task FinishedExportRestoresThePausedPlaybackFrame()
    {
        var fixture = new Fixture();
        fixture.Runner.FrameSize = 160;
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        var path = fixture.PathFor("playback-export.mp4");
        await fixture.LoadPreviewAsync(path).ConfigureAwait(true);
        var model = fixture.Child;
        model.SetPreviewPosition(TimeSpan.FromSeconds(1), isPlayback: true);
        model.UpdatePlaybackFrame(path, new byte[160 * 160 * 4], 160, 160, 160 * 4);
        Assert.False(model.CanEditWatermark);

        var export = fixture.StartDelogo();
        var call = await fixture.Runner.NextDelogoAsync().ConfigureAwait(true);
        await call.SucceedAsync().ConfigureAwait(true);
        await export.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        var restored = await fixture.Runner.NextFrameAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(1), restored.Timestamp);
        await restored.SucceedAsync().ConfigureAwait(true);
        await DrainAsync().ConfigureAwait(true);
        Assert.True(model.CanEditWatermark);
    }

    [AvaloniaFact]
    public async Task CanceledExportRestoresAnInterruptedSeek()
    {
        var fixture = new Fixture();
        fixture.Runner.FrameSize = 160;
        await using var cleanup = fixture.ConfigureAwait(true);
        await fixture.EnterDelogoAsync().ConfigureAwait(true);
        await fixture.LoadPreviewAsync(fixture.PathFor("seek-export.mp4")).ConfigureAwait(true);
        var model = fixture.Child;
        var seek = model.SeekPreviewAsync(TimeSpan.FromSeconds(2));
        var interrupted = await fixture.Runner.NextFrameAsync().ConfigureAwait(true);
        var export = fixture.StartDelogo();
        var call = await fixture.Runner.NextDelogoAsync().ConfigureAwait(true);
        Assert.True(interrupted.Token.IsCancellationRequested);
        model.CancelDelogoCommand.Execute(null);
        call.Response.SetCanceled(call.Token);
        await export.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        var restored = await fixture.Runner.NextFrameAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(2), restored.Timestamp);
        await interrupted.SucceedAsync().ConfigureAwait(true);
        Assert.Null(await seek.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true));
        await restored.SucceedAsync().ConfigureAwait(true);
        await DrainAsync().ConfigureAwait(true);
        Assert.True(model.CanEditWatermark);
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
        Assert.False(model.CanEditWatermark);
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
        Assert.True(model.CanEditWatermark);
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
            Func<string, string, int, int, byte[], Action<string>?, CancellationToken, Task<bool>>? maskedDelogo = null,
            Func<string, TimeSpan, int, int, byte[], CancellationToken, Task<MemoryStream>>? maskedFrame = null)
        {
            DesktopTestResources.EnsureProductThemeResources();
            DesktopInteractionContext? interactions = null;
            Navigation = new AvaloniaNavigationService(route => route switch
            {
                AppRoute.Toolbox => new ToolboxViewModel(interactions!),
                AppRoute.Delogo => new DelogoViewModel(interactions!, Picker, Runner.ExtractFrameAsync,
                    Runner.DelogoAsync, NullLogger<DelogoViewModel>.Instance, maskedDelogo, maskedFrame),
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
            if (Runner.FrameSize > 1)
            {
                var size = Runner.FrameSize;
                Child.UpdatePlaybackFrame(path, new byte[size * size * 4], size, size, size * 4);
                typeof(DelogoViewModel).GetMethod("SetPreviewFrameCurrent",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(Child, [true]);
            }
            var source = Assert.IsAssignableFrom<Bitmap>(Child.Source);
            Assert.Equal(new PixelSize(Runner.FrameSize, Runner.FrameSize), source.PixelSize);
            return source;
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
        public int FrameSize { get; set; } = 1;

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
