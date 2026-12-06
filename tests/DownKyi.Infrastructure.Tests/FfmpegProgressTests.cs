using DownKyi.Infrastructure.FFmpeg;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegProgressTests
{
    [Fact]
    public async Task ProgressArrivesBeforeTheProcessFinishesAndCancellationStopsIt()
    {
        FfmpegTestTools.RequireProjectTools();
        var directory = Directory.CreateTempSubdirectory("downkyi-progress-");
        try
        {
            var rgb = await FfmpegRawFixtures.VideoAsync(directory.FullName, "pattern", 40,
                TestContext.Current.CancellationToken, 32, 32).ConfigureAwait(true);
            var runner = new FfmpegProcessRunner();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var firstProgress = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = runner.RunWithProgressAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-hide_banner", "-nostdin", "-stats", "-stats_period", "0.1", "-re", "-f", "rawvideo",
                    "-pixel_format", "rgb24", "-video_size", "32x32", "-framerate", "5", "-i", rgb, "-f", "null", "-"], "test-progress"),
                TimeSpan.FromSeconds(15), line => firstProgress.TrySetResult(line), cancellation.Token);

            var progress = await firstProgress.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.StartsWith("frame=", progress, StringComparison.Ordinal);
            Assert.False(running.IsCompleted);
            await cancellation.CancelAsync().ConfigureAwait(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running).ConfigureAwait(true);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
