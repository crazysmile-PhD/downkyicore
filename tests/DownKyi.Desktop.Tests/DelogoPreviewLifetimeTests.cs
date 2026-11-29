using System.Collections.Concurrent;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DownKyi.Application.Desktop;
using DownKyi.Commands;
using DownKyi.Platform;
using DownKyi.ViewModels;
using DownKyi.ViewModels.Toolbox;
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

    private static void AssertDisposed(Bitmap bitmap) =>
        Assert.Throws<ObjectDisposedException>(() => _ = bitmap.PixelSize);

    private static async Task DrainAsync() =>
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("downkyi-delogo-preview-");
        private readonly List<Task> _commands = [];

        public Fixture()
        {
            DesktopTestResources.EnsureProductThemeResources();
            DesktopInteractionContext? interactions = null;
            Navigation = new AvaloniaNavigationService(route => route switch
            {
                AppRoute.Toolbox => new ToolboxViewModel(interactions!),
                AppRoute.Delogo => new DelogoViewModel(interactions!, Picker, Runner.ExtractFrameAsync,
                    Runner.DelogoAsync, NullLogger<DelogoViewModel>.Instance),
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
            Assert.Equal(TimeSpan.FromSeconds(1), frame.Timestamp);
            await frame.SucceedAsync().ConfigureAwait(true);
            await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(path, Child.VideoPath);
            Assert.True(frame.Stream!.IsDisposed);
            Assert.Equal(new PixelSize(1, 1), Assert.IsType<Bitmap>(Child.Source).PixelSize);
            return Assert.IsType<Bitmap>(Child.Source);
        }

        private Task Execute(DownKyiAsyncDelegateCommand command)
        {
            Assert.True(command.CanExecute(null));
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = false;
            EventHandler? handler = null;
            handler = (_, _) =>
            {
                // Observe both gate transitions even if disposal keeps CanExecute false.
                if (!started) { started = true; return; }
                command.CanExecuteChanged -= handler;
                completion.TrySetResult();
            };
            command.CanExecuteChanged += handler;
            command.Execute(null);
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
            var call = new DelogoCall(input, output, new Rect(x, y, width, height), token);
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

    private sealed record DelogoCall(string Input, string Output, Rect Area, CancellationToken Token)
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
