using System.Collections.Concurrent;
using System.Threading.Channels;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegPreviewCancellationTests
{
    [Fact]
    public async Task PreCanceledRequestCannotTakeAnAvailableSlot()
    {
        var gate = new AsyncConcurrencyGate(() => 1);
        var token = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.EnterAsync(token).AsTask())
            .ConfigureAwait(true);
        Assert.Equal(token, error.CancellationToken);
        using var next = await gate.EnterAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
    }

    [Fact]
    public async Task ANewSlotGoesToTheFirstUncanceledWaiter()
    {
        var token = TestContext.Current.CancellationToken;
        var limit = 1;
        var gate = new AsyncConcurrencyGate(() => limit);
        using var first = await gate.EnterAsync(token).ConfigureAwait(true);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var canceled = gate.EnterAsync(cancellation.Token).AsTask();
        var older = gate.EnterAsync(token).AsTask();
        await cancellation.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled).ConfigureAwait(true);
        Assert.False(older.IsCompleted);

        limit = 2;
        var newcomer = gate.EnterAsync(token).AsTask();

        Assert.True(older.IsCompletedSuccessfully);
        Assert.False(newcomer.IsCompleted);
        using var previous = await older.ConfigureAwait(true);
        first.Dispose();
        using var last = await newcomer.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(true);
    }

    [Fact]
    public async Task CancelingAFrameReleasesItsSlotWithoutCancelingRunningDelogoOrQueuedExtraction()
    {
        var directory = Directory.CreateTempSubdirectory("downkyi-frame-cancellation-");
        try
        {
            using var settings = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            settings.Update(current => current with
            {
                Video = current.Video with { FfmpegMaxParallelJobs = 2 }
            });
            var runner = new ControlledRunner();
            var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance, runner);
            using var previewCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var input = Path.Combine(directory.FullName, "input.mp4");
            var output = Path.Combine(directory.FullName, "delogo.mp4");
            var audioOutput = Path.Combine(directory.FullName, "audio.m4a");
            var preview = processor.ExtractVideoFrameAsync(input, TimeSpan.FromSeconds(1), previewCancellation.Token);
            var frame = await runner.NextAsync("extract-frame").ConfigureAwait(true);
            var delogo = processor.DelogoAsync(input, output, 13, 17, 91, 75, cancellationToken: TestContext.Current.CancellationToken);
            var delogoCall = await runner.NextAsync("delogo").ConfigureAwait(true);
            var audio = processor.ExtractAudioAsync(input, audioOutput, cancellationToken: TestContext.Current.CancellationToken);
            try
            {
                Assert.False(audio.IsCompleted);
                Assert.DoesNotContain(runner.Calls, call => call.Command.Operation == "extract-audio");
                await previewCancellation.CancelAsync().ConfigureAwait(true);
                Assert.True(frame.Token.IsCancellationRequested);
                Assert.False(delogoCall.Token.IsCancellationRequested);
                await frame.SucceedAsync().ConfigureAwait(true);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    using var stream = await preview.ConfigureAwait(true);
                }).ConfigureAwait(true);
                Assert.False(File.Exists(frame.Output));

                var audioCall = await runner.NextAsync("extract-audio").ConfigureAwait(true);
                Assert.False(audioCall.Token.IsCancellationRequested);
                Assert.False(delogo.IsCompleted);
                Assert.Contains("delogo=x=13:y=17:w=91:h=75:show=0", delogoCall.Command.Arguments);
                await delogoCall.SucceedAsync().ConfigureAwait(true);
                await audioCall.SucceedAsync().ConfigureAwait(true);
                Assert.True(await delogo.ConfigureAwait(true));
                Assert.True(await audio.ConfigureAwait(true));
                Assert.True(File.Exists(output));
                Assert.True(File.Exists(audioOutput));
            }
            finally
            {
                runner.FailPending();
                try
                {
                    using var stream = await preview.ConfigureAwait(true);
                }
                catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or IOException)
                {
                }

                await Task.WhenAll(delogo, audio).ConfigureAwait(true);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class ControlledRunner : IFfmpegProcessRunner
    {
        private readonly Channel<Call> _pending = Channel.CreateUnbounded<Call>();
        private readonly ConcurrentQueue<Call> _calls = [];
        private volatile bool _closing;
        public Call[] Calls => _calls.ToArray();

        public Task<FfmpegProcessResult> RunAsync(FfmpegCommand command, TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            var call = new Call(command, cancellationToken);
            _calls.Enqueue(call);
            Assert.True(_pending.Writer.TryWrite(call));
            if (_closing) call.Fail();
            return call.Response.Task;
        }

        public async Task<Call> NextAsync(string operation)
        {
            var call = await _pending.Reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(operation, call.Command.Operation);
            return call;
        }

        public void FailPending()
        {
            _closing = true;
            foreach (var call in Calls) call.Fail();
        }
    }

    private sealed record Call(FfmpegCommand Command, CancellationToken Token)
    {
        public TaskCompletionSource<FfmpegProcessResult> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Output => Command.Arguments[^1];
        public void Fail() => Response.TrySetResult(new FfmpegProcessResult(false, 1, string.Empty, "fixture", false));

        public async Task SucceedAsync()
        {
            await File.WriteAllBytesAsync(Output, new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken).ConfigureAwait(true);
            Response.SetResult(new FfmpegProcessResult(true, 0, string.Empty, string.Empty, false));
        }
    }
}

