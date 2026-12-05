using DownKyi.Infrastructure.FFmpeg;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegProgressTests
{
    [Fact]
    public async Task ProgressArrivesBeforeTheProcessFinishesAndCancellationStopsIt()
    {
        var runner = new FfmpegProcessRunner();
        var probe = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-hide_banner", "-f", "lavfi", "-i", "testsrc=size=32x32:rate=1:duration=1", "-f", "null", "-"],
            "test-progress-probe"), TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken).ConfigureAwait(true);
        if (!probe.Succeeded) Assert.Skip("FFmpeg with lavfi support is required for the progress test.");

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var firstProgress = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = runner.RunWithProgressAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-hide_banner", "-nostdin", "-stats", "-stats_period", "0.1", "-re", "-f", "lavfi",
                "-i", "testsrc=size=32x32:rate=5:duration=8", "-f", "null", "-"], "test-progress"),
            TimeSpan.FromSeconds(15), line => firstProgress.TrySetResult(line), cancellation.Token);

        var progress = await firstProgress.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.StartsWith("frame=", progress, StringComparison.Ordinal);
        Assert.False(running.IsCompleted);
        await cancellation.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running).ConfigureAwait(true);
    }
}
