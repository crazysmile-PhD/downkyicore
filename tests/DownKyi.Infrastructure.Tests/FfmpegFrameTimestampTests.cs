using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegFrameTimestampTests
{
    [Fact]
    public async Task PreviewAndStaticOutputUseTheFirstVideoStream()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("downkyi-frame-stream-");
        try
        {
            var runner = new FfmpegProcessRunner();
            await RequireEncoderAsync(runner, token).ConfigureAwait(true);
            var redInput = Path.Combine(directory.FullName, "red.rgb");
            var blueInput = Path.Combine(directory.FullName, "blue.rgb");
            var redPixels = new byte[64 * 48 * 3 * 4];
            var bluePixels = new byte[96 * 64 * 3 * 4];
            for (var offset = 0; offset < redPixels.Length; offset += 3) redPixels[offset] = 255;
            for (var offset = 0; offset < bluePixels.Length; offset += 3) bluePixels[offset + 2] = 255;
            await File.WriteAllBytesAsync(redInput, redPixels, token).ConfigureAwait(true);
            await File.WriteAllBytesAsync(blueInput, bluePixels, token).ConfigureAwait(true);
            var input = Path.Combine(directory.FullName, "two-streams.mp4");
            var output = Path.Combine(directory.FullName, "result.mp4");
            var generated = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-v", "error", "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "64x48", "-framerate", "10", "-i", redInput,
                 "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "96x64", "-framerate", "10", "-i", blueInput,
                 "-map", "0:v:0", "-map", "1:v:0",
                 "-c:v", "libx264rgb", "-crf", "0", "-preset", "ultrafast", "-disposition:v:0", "0", "-disposition:v:1", "default", input],
                "fixture"), TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
            Assert.True(generated.Succeeded, generated.StandardError);
            using var settings = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
            using var preview = await processor.ExtractVideoFrameAsync(input, TimeSpan.FromMilliseconds(100), token).ConfigureAwait(true);
            var pixels = await DecodeRgbAsync(runner, preview, directory, token).ConfigureAwait(true);
            Assert.Equal(64 * 48 * 3, pixels.Length);
            Assert.True(MeanChannel(pixels, 0) > 180 && MeanChannel(pixels, 2) < 70);

            Assert.True(await processor.DelogoAsync(input, output, 10, 10, 16, 12, cancellationToken: token).ConfigureAwait(true));
            using var processed = await processor.ExtractVideoFrameAsync(output, TimeSpan.Zero, token).ConfigureAwait(true);
            var outputPixels = await DecodeRgbAsync(runner, processed, directory, token).ConfigureAwait(true);
            Assert.Equal(pixels.Length, outputPixels.Length);
            Assert.True(MeanChannel(outputPixels, 0) > 180 && MeanChannel(outputPixels, 2) < 70);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PreviewAtPrecisionBoundaryDoesNotSelectEarlierFrame()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("downkyi-frame-precision-");
        try
        {
            var runner = new FfmpegProcessRunner();
            await RequireEncoderAsync(runner, token).ConfigureAwait(true);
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

            using var settings = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
            using var preview = await processor.ExtractVideoFrameAsync(video, TimeSpan.FromMilliseconds(100), token).ConfigureAwait(true);
            var pixels = await DecodeRgbAsync(runner, preview, directory, token).ConfigureAwait(true);
            Assert.Equal(64 * 48 * 3, pixels.Length);
            Assert.True(MeanChannel(pixels, 2) > 180 && MeanChannel(pixels, 1) < 70 && MeanChannel(pixels, 0) < 70);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task RequireEncoderAsync(FfmpegProcessRunner runner, CancellationToken token)
    {
        FfmpegTestTools.RequireProjectTools();
        var result = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-hide_banner", "-encoders"], "encoders"), TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        if (!result.Succeeded || !result.StandardOutput.Contains("libx264rgb", StringComparison.Ordinal))
        {
            if (Environment.GetEnvironmentVariable("DOWNKYI_REQUIRE_FFMPEG_TESTS") == "1")
                Assert.Fail("FFmpeg with libx264rgb is required for the cross-platform preview CI tests.");
            Assert.Skip("FFmpeg with libx264rgb is required for the preview integration tests.");
        }
    }

    private static async Task<byte[]> DecodeRgbAsync(
        FfmpegProcessRunner runner, MemoryStream image, DirectoryInfo directory, CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        var jpeg = Path.Combine(directory.FullName, $"{id}.jpg");
        var raw = Path.Combine(directory.FullName, $"{id}.rgb");
        await File.WriteAllBytesAsync(jpeg, image.ToArray(), token).ConfigureAwait(true);
        var result = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-y", "-i", jpeg, "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", raw], "decode"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        Assert.True(result.Succeeded, result.StandardError);
        return await File.ReadAllBytesAsync(raw, token).ConfigureAwait(true);
    }

    private static double MeanChannel(byte[] pixels, int channel) =>
        Enumerable.Range(0, pixels.Length / 3).Average(index => (double)pixels[(index * 3) + channel]);
}
