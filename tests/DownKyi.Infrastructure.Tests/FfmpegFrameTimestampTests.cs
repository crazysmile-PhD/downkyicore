using System.Text;
using System.Threading.Channels;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegFrameTimestampTests
{
    [Fact]
    public async Task PreviewUsesTheSameFirstVideoStreamAsTrackedOutput()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("downkyi-frame-stream-");
        try
        {
            var runner = new FfmpegProcessRunner();
            var encoders = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-hide_banner", "-encoders"], "encoders"), TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
            if (!encoders.Succeeded || !encoders.StandardOutput.Contains("libx264rgb", StringComparison.Ordinal))
                Assert.Skip("FFmpeg with libx264rgb is required for the multi-stream fixture.");
            var input = Path.Combine(directory.FullName, "two-streams.mp4");
            var output = Path.Combine(directory.FullName, "result.mp4");
            var generated = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-v", "error", "-f", "lavfi", "-i", "color=red:size=64x48:rate=10:duration=0.4",
                 "-f", "lavfi", "-i", "color=blue:size=96x64:rate=10:duration=0.4", "-map", "0:v:0", "-map", "1:v:0",
                 "-c:v", "libx264rgb", "-crf", "0", "-preset", "ultrafast", "-disposition:v:0", "0", "-disposition:v:1", "default", input],
                "fixture"), TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
            Assert.True(generated.Succeeded, generated.StandardError);
            using var settings = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
            using var preview = await processor.ExtractVideoFrameAsync(input, TimeSpan.FromMilliseconds(100), token).ConfigureAwait(true);
            using var image = Cv2.ImDecode(preview.ToArray(), ImreadModes.Color);

            Assert.Equal(64, image.Width);
            Assert.Equal(48, image.Height);
            var color = Cv2.Mean(image);
            Assert.True(color.Val2 > 180 && color.Val0 < 70);

            var positions = Enumerable.Repeat(new WatermarkPosition(10, 10), 4).ToArray();
            var times = Enumerable.Range(0, 4).Select(i => i / 10.0).ToArray();
            var track = new WatermarkTrack(positions, times, 16, 12)
                .WithSourceIdentity(WatermarkSourceIdentity.Read(input));
            Assert.True(await processor.DelogoTrackedAsync(input, output, track, cancellationToken: token).ConfigureAwait(true));
            using var processed = await processor.ExtractVideoFrameAsync(output, TimeSpan.Zero, token).ConfigureAwait(true);
            using var outputFrame = Cv2.ImDecode(processed.ToArray(), ImreadModes.Color);
            Assert.Equal(image.Width, outputFrame.Width);
            Assert.Equal(image.Height, outputFrame.Height);
            var outputColor = Cv2.Mean(outputFrame);
            Assert.True(outputColor.Val2 > 180 && outputColor.Val0 < 70);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RealPreviewAndTrackedTimestampsSelectTheSameFrameAtThePrecisionBoundary()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("downkyi-frame-precision-");
        try
        {
            var runner = new FfmpegProcessRunner();
            var encoders = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-hide_banner", "-encoders"], "encoders"), TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
            if (!encoders.Succeeded || !encoders.StandardOutput.Contains("libx264rgb", StringComparison.Ordinal))
                Assert.Skip("FFmpeg with libx264rgb is required for the precision fixture.");
            var raw = Path.Combine(directory.FullName, "frames.rgb");
            var video = Path.Combine(directory.FullName, "precision.mp4");
            var bytes = new byte[64 * 48 * 3 * 3];
            for (var frame = 0; frame < 3; frame++)
                for (var pixel = 0; pixel < 64 * 48; pixel++)
                    bytes[((frame * 64 * 48 + pixel) * 3) + frame] = 255;
            await File.WriteAllBytesAsync(raw, bytes, token).ConfigureAwait(true);
            var generated = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-v", "error", "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "64x48", "-framerate", "10", "-i", raw,
                 "-vf", "settb=1/100000000,setpts=PTS-4*eq(N\\,1)", "-c:v", "libx264rgb", "-crf", "0", "-preset", "ultrafast",
                 "-bf", "0", "-video_track_timescale", "100000000", "-fps_mode", "passthrough", "-enc_time_base:v", "filter", video], "fixture"),
                TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
            Assert.True(generated.Succeeded, generated.StandardError);

            var tracked = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-hide_banner", "-loglevel", "info", "-i", video, "-map", "0:v:0", "-vf", "scale=64:48:flags=bilinear,format=gray,showinfo",
                 "-fps_mode", "passthrough", "-f", "null", "-"], "timestamps"), TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
            Assert.True(tracked.Succeeded, tracked.StandardError);
            var times = await ParseAsync(tracked.StandardError).ConfigureAwait(true);
            Assert.Equal(3, times.Length);
            Assert.Equal(0.09999996, times[1], 12);
            var frames = Enumerable.Range(0, 3).Select(i =>
                new WatermarkFrame(new WatermarkPosition(i, 0), 8, 8, WatermarkFrameState.Tracked)).ToArray();
            var track = new WatermarkTrack(frames, times);
            using var settings = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
            using var preview = await processor.ExtractVideoFrameAsync(video, TimeSpan.FromMilliseconds(100), token).ConfigureAwait(true);
            using var image = Cv2.ImDecode(preview.ToArray(), ImreadModes.Color);
            var color = Cv2.Mean(image);

            Assert.True(color.Val0 > 180 && color.Val1 < 70 && color.Val2 < 70);
            Assert.Equal(2, track.FrameAtOrAfter(TimeSpan.FromMilliseconds(100)).Position.X);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ShowInfoIntegerPtsKeepsTheFrameBeforeAMillisecondBoundaryDistinct()
    {
        const string log = """
            [Parsed_showinfo_0 @ 123] config in time_base: 1/100000000, frame_rate: 10/1
            [Parsed_showinfo_0 @ 123] n: 0 pts: 0 pts_time:0
            [Parsed_showinfo_0 @ 123] n: 1 pts: 9999996 pts_time:0.1
            [Parsed_showinfo_0 @ 123] n: 2 pts: 20000000 pts_time:0.2
            """;
        var times = await ParseAsync(log).ConfigureAwait(true);

        Assert.Equal(3, times.Length);
        Assert.Equal(0.09999996, times[1], 12);
        var frames = new[]
        {
            new WatermarkFrame(new WatermarkPosition(0, 0), 8, 8, WatermarkFrameState.Tracked),
            new WatermarkFrame(new WatermarkPosition(1, 0), 8, 8, WatermarkFrameState.Uncertain),
            new WatermarkFrame(new WatermarkPosition(2, 0), 8, 8, WatermarkFrameState.Absent)
        };
        var track = new WatermarkTrack(frames, times);
        Assert.Equal(frames[2], track.FrameAtOrAfter(TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task ShowInfoRequiresAValidTimeBaseAndUsesTheLatestConfiguration()
    {
        const string log = """
            [Parsed_showinfo_0 @ 123] n: 0 pts: 1 pts_time:1
            [Parsed_showinfo_0 @ 123] config in time_base: 1/10, frame_rate: 10/1
            [Parsed_showinfo_0 @ 123] n: 1 pts: -2 pts_time:-0.2
            [Parsed_showinfo_0 @ 123] config in time_base: 1/0, frame_rate: 10/1
            [Parsed_showinfo_0 @ 123] n: 2 pts: 2 pts_time:0.2
            [Parsed_showinfo_0 @ 123] config in time_base: 1/1000, frame_rate: 10/1
            [Parsed_showinfo_0 @ 123] n: 3 pts: 125 pts_time:0.125
            [Parsed_showinfo_0 @ 123] n: 4 pts: NOPTS pts_time:NOPTS
            """;
        var times = await ParseAsync(log).ConfigureAwait(true);

        Assert.Equal(new[] { -0.2, 0.125 }, times);
    }

    private static async Task<double[]> ParseAsync(string log)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(log));
        using var reader = new StreamReader(stream);
        var channel = Channel.CreateUnbounded<double>();
        var count = await MovingWatermarkTracker.ReadFrameTimesAsync(reader, channel.Writer).ConfigureAwait(true);
        var result = new List<double>();
        await foreach (var time in channel.Reader.ReadAllAsync(TestContext.Current.CancellationToken).ConfigureAwait(true))
            result.Add(time);
        Assert.Equal(result.Count, count);
        return result.ToArray();
    }
}
