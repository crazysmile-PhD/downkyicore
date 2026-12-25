using DownKyi.Application.Media;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegCommitBoundaryTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcatCanceledBeforeCommitPreservesInputAndDestination(bool existingOutput)
    {
        var input = CreateInput("segment.mp4");
        var output = Path.Combine(_directory, "output.mp4");
        var token = TestContext.Current.CancellationToken;
        if (existingOutput)
        {
            await File.WriteAllTextAsync(output, "previous", token).ConfigureAwait(true);
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, new CancelBeforeSuccessRunner(cancellation));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ConcatDurlVideosAsync(
            _settings.Current.Video with { FfmpegHardwareAcceleration = FfmpegHardwareAcceleration.Disabled },
            [new FfmpegConcatSegment(1, input)], output, overwriteDestination: existingOutput,
            cancellationToken: cancellation.Token)).ConfigureAwait(true);

        Assert.True(File.Exists(input));
        Assert.Equal(existingOutput, File.Exists(output));
        if (existingOutput)
        {
            Assert.Equal("previous", await File.ReadAllTextAsync(output, token).ConfigureAwait(true));
        }

        Assert.Empty(Directory.GetFiles(_directory, "*.partial.mp4"));
        Assert.Empty(Directory.GetFiles(_directory, ".downkyi-concat-*.txt"));
    }

    [Fact]
    public async Task PreCanceledRunDoesNotAttemptToLaunchTheProcess()
    {
        var command = new FfmpegCommand(Path.Combine(_directory, "absent-ffmpeg"), [], "probe");
        var canceled = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FfmpegProcessRunner().RunAsync(command, TimeSpan.FromSeconds(5), canceled)).ConfigureAwait(true);
        Assert.Equal(canceled, error.CancellationToken);
    }

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"downkyi-ffmpeg-commit-{Guid.NewGuid():N}");
    private readonly SettingsStore _settings;

    public FfmpegCommitBoundaryTests()
    {
        Directory.CreateDirectory(_directory);
        _settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
    }

    [Fact]
    public async Task DashMergePreservesInputsUntilPipelineCompletionCommits()
    {
        var audio = CreateInput("audio.m4s");
        var video = CreateInput("video.m4s");
        var output = Path.Combine(_directory, "output.mp4");
        var processor = new FfmpegProcessor(
            _settings,
            NullLoggerFactory.Instance,
            new SuccessfulOutputRunner());

        var result = await processor.MergeMediaAsync(
            audio,
            video,
            output,
            overwriteDestination: false,
            cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(result.Succeeded);
        Assert.True(File.Exists(output));
        Assert.True(File.Exists(audio));
        Assert.True(File.Exists(video));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongDestinationNamesFitForBothMergeAndConcat(bool concat)
    {
        var input = CreateInput("input.mp4");
        var output = Path.Combine(_directory, new string('x', 240) + ".mp4");
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, new SuccessfulOutputRunner());
        var token = TestContext.Current.CancellationToken;

        var result = concat
            ? await processor.ConcatDurlVideosAsync(
                _settings.Current.Video with { FfmpegHardwareAcceleration = FfmpegHardwareAcceleration.Disabled },
                [new FfmpegConcatSegment(1, input)], output, overwriteDestination: false, cancellationToken: token)
                .ConfigureAwait(true)
            : await processor.MergeMediaAsync(null, input, output, overwriteDestination: false, cancellationToken: token)
                .ConfigureAwait(true);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.True(File.Exists(output));
        Assert.Empty(Directory.GetFiles(_directory, "*.partial.mp4"));
    }

    [Fact]
    public async Task DelogoDoesNotReplaceAnExistingDestination()
    {
        var input = CreateInput("input.mp4");
        var output = Path.Combine(_directory, "output.mp4");
        await File.WriteAllTextAsync(output, "existing", TestContext.Current.CancellationToken).ConfigureAwait(true);
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, new SuccessfulOutputRunner());
        var messages = new List<string>();

        var succeeded = await processor.DelogoAsync(input, output, 1, 1, 10, 10,
            action: messages.Add,
            cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(succeeded);
        Assert.Equal("existing", await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Empty(Directory.GetFiles(_directory, "*.partial.mp4"));
        Assert.Contains(messages, message => message.Contains("could not be saved", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancelBeforeOutputCommitDiscardsALateSuccessfulResult()
    {
        var input = CreateInput("input.mp4");
        var output = Path.Combine(_directory, "output.mp4");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, new CancelBeforeSuccessRunner(cancellation));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.DelogoAsync(
            input, output, 1, 1, 10, 10, cancellationToken: cancellation.Token)).ConfigureAwait(true);

        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(_directory, "*.partial.mp4"));
        Assert.True(File.Exists(input));
    }

    [Fact]
    public async Task CancelInCompletionCallbackDoesNotCommitOutput()
    {
        var input = CreateInput("input.mp4");
        var output = Path.Combine(_directory, "output.mp4");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, new SuccessfulOutputRunner());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.DelogoAsync(
            input, output, 1, 1, 10, 10, action: _ => cancellation.Cancel(),
            cancellationToken: cancellation.Token)).ConfigureAwait(true);

        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(_directory, "*.partial.mp4"));
        Assert.True(File.Exists(input));
    }

    public void Dispose()
    {
        _settings.Dispose();
        Directory.Delete(_directory, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string CreateInput(string name)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    private sealed class SuccessfulOutputRunner : IFfmpegProcessRunner
    {
        public async Task<FfmpegProcessResult> RunAsync(
            FfmpegCommand command,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            await File.WriteAllBytesAsync(
                command.Arguments[^1],
                [1, 2, 3],
                cancellationToken).ConfigureAwait(false);
            return new FfmpegProcessResult(
                Succeeded: true,
                ExitCode: 0,
                StandardOutput: string.Empty,
                StandardError: string.Empty,
                TimedOut: false);
        }
    }

    private sealed class CancelBeforeSuccessRunner(CancellationTokenSource cancellation) : IFfmpegProcessRunner
    {
        public async Task<FfmpegProcessResult> RunAsync(
            FfmpegCommand command, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            await File.WriteAllBytesAsync(command.Arguments[^1], [1, 2, 3], cancellationToken).ConfigureAwait(false);
            await cancellation.CancelAsync().ConfigureAwait(false);
            return new FfmpegProcessResult(true, 0, string.Empty, string.Empty, false);
        }
    }
}
