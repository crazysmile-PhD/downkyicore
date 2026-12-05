using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class TrackedExportSourceSafetyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"downkyi-tracked-source-{Guid.NewGuid():N}");
    private readonly SettingsStore _settings;

    public TrackedExportSourceSafetyTests()
    {
        Directory.CreateDirectory(_directory);
        _settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
    }

    [Fact]
    public async Task UnboundTrackCannotBeExported()
    {
        var input = CreateInput();
        var output = Path.Combine(_directory, "output.mp4");
        var runner = new OutputRunner();
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, runner);
        var messages = new List<string>();

        var result = await processor.DelogoTrackedAsync(input, output, Track(), messages.Add,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result);
        Assert.Equal(0, runner.Calls);
        Assert.False(File.Exists(output));
        Assert.Contains(messages, message => message.Contains("track it again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReplacedSourceCannotBeExportedWithTheOldTrack()
    {
        var input = CreateInput();
        var track = Track().WithSourceIdentity(WatermarkSourceIdentity.Read(input));
        await File.WriteAllBytesAsync(input, [1, 2, 3, 4, 5], TestContext.Current.CancellationToken).ConfigureAwait(true);
        var output = Path.Combine(_directory, "output.mp4");
        var runner = new OutputRunner();
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, runner);
        var messages = new List<string>();

        var result = await processor.DelogoTrackedAsync(input, output, track, messages.Add,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result);
        Assert.Equal(0, runner.Calls);
        Assert.False(File.Exists(output));
        Assert.Contains(messages, message => message.Contains("changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SourceChangedDuringProcessingIsNotCommitted()
    {
        var input = CreateInput();
        var track = Track().WithSourceIdentity(WatermarkSourceIdentity.Read(input));
        var output = Path.Combine(_directory, "output.mp4");
        var runner = new OutputRunner(() => File.SetLastWriteTimeUtc(input, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, runner);
        var messages = new List<string>();

        var result = await processor.DelogoTrackedAsync(input, output, track, messages.Add,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result);
        Assert.Equal(1, runner.Calls);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(_directory, "*.partial.mp4"));
        Assert.Contains(messages, message => message.Contains("changed during", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnchangedBoundSourceCanBeExported()
    {
        var input = CreateInput();
        var track = Track().WithSourceIdentity(WatermarkSourceIdentity.Read(input));
        var output = Path.Combine(_directory, "output.mp4");
        var runner = new OutputRunner();
        var processor = new FfmpegProcessor(_settings, NullLoggerFactory.Instance, runner);

        Assert.True(await processor.DelogoTrackedAsync(input, output, track,
            cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Equal(1, runner.Calls);
        Assert.True(File.Exists(output));
        Assert.True(File.Exists(input));
    }

    private string CreateInput()
    {
        var path = Path.Combine(_directory, "input.mp4");
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    private static WatermarkTrack Track() => new([new WatermarkPosition(2, 2)], [0], 10, 10);

    public void Dispose()
    {
        _settings.Dispose();
        Directory.Delete(_directory, recursive: true);
        GC.SuppressFinalize(this);
    }

    private sealed class OutputRunner(Action? duringProcessing = null) : IFfmpegProcessRunner
    {
        public int Calls { get; private set; }

        public async Task<FfmpegProcessResult> RunAsync(FfmpegCommand command, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Calls++;
            await File.WriteAllBytesAsync(command.Arguments[^1], [1, 2, 3], cancellationToken).ConfigureAwait(false);
            duringProcessing?.Invoke();
            return new FfmpegProcessResult(true, 0, string.Empty, string.Empty, false);
        }
    }
}
