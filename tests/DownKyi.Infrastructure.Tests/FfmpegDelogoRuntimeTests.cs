using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegDelogoRuntimeTests : IDisposable
{
    private const int FrameWidth = 160;
    private const int FrameHeight = 96;
    private const string TestFontBase64 =
        "AAEAAAAKAIAAAwAgT1MvMkUhRDUAAAEoAAAAYGNtYXAADACUAAABkAAAADRnbHlmAtusKgAAAcwAAAAkaGVhZC/cnZ4AAACsAAAA" +
        "NmhoZWEFFgH2AAAA5AAAACRobXR4AlgAAAAAAYgAAAAGbG9jYQASAAAAAAHEAAAABm1heHAABQAIAAABCAAAACBuYW1lr6JjUAAA" +
        "AfAAAAEmcG9zdAAoAAAAAAMYAAAAJgABAAAAAQAARy6zc18PPPUAAQPoAAAAAOc4LQEAAAAA5zgtAQAyAAACJgK8AAAAAwACAAAA" +
        "AAAAAAEAAAMg/zgAAAJYAAAAZAH0AAEAAAAAAAAAAAAAAAAAAAABAAEAAAACAAYAAgAAAAAAAgAAAAAAAAAAAAAAAAAAAAAAAwJY" +
        "AZAABQAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAPz8/PwAAAEEAQQMg/zgAAAMgAMgA" +
        "AAAAAAAAAAAAAAAAAAAgAAACWAAAAAAAAAAAAAIAAAADAAAAFAADAAEAAAAUAAQAIAAAAAQABAABAAAAQf//AAAAQf///8AAAQAA" +
        "AAAAAAAAABIAAAACADIAAAImArwAAgAFAAAzExMlMycy+vr+rLRaArz9RNz6AAAAAAoAfgABAAAAAAABAAsAAAABAAAAAAACAAcA" +
        "CwABAAAAAAADABMAEgABAAAAAAAEABMAJQABAAAAAAAGABMAEgADAAEECQABABYAOAADAAEECQACAA4ATgADAAEECQADACYAXAAD" +
        "AAEECQAEACYAggADAAEECQAGACYAXERvd25LeWlUZXN0UmVndWxhckRvd25LeWlUZXN0LVJlZ3VsYXJEb3duS3lpVGVzdCBSZWd1" +
        "bGFyAEQAbwB3AG4ASwB5AGkAVABlAHMAdABSAGUAZwB1AGwAYQByAEQAbwB3AG4ASwB5AGkAVABlAHMAdAAtAFIAZQBnAHUAbABh" +
        "AHIARABvAHcAbgBLAHkAaQBUAGUAcwB0ACAAUgBlAGcAdQBsAGEAcgAAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AgAAACQAAA==";
    private static readonly string[] ExpectedLanguages = ["eng", "zho"];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"downkyi-delogo-streams-{Guid.NewGuid():N}");
    private readonly FfmpegProcessRunner _runner = new();

    public FfmpegDelogoRuntimeTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task MaskedDelogoUsesThePaintedShapeAndPreservesAudio()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = Path.Combine(_directory, "paint's,[中文]-input.mkv");
        var raw = Path.Combine(_directory, "paint.rgb");
        var frames = new byte[FrameWidth * FrameHeight * 3 * 10];
        for (var frame = 0; frame < 10; frame++)
            for (var y = 30; y < 55; y++)
                for (var x = 0; x < FrameWidth; x++)
                    if (x is >= 30 and < 42 or >= 70 and < 82)
                    {
                        var offset = (((frame * FrameHeight) + y) * FrameWidth + x) * 3;
                        frames[offset] = frames[offset + 1] = frames[offset + 2] = 255;
                    }
        await File.WriteAllBytesAsync(raw, frames, token).ConfigureAwait(true);
        var audio = await CreateWaveAsync("paint.wav", 440, 1, token).ConfigureAwait(true);
        await RunAsync(FfmpegExecutableLocator.Ffmpeg,
        [
            "-v", "error", "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "160x96", "-framerate", "10", "-i", raw,
            "-i", audio,
            "-c:v", "ffv1", "-c:a", "pcm_s16le", "-shortest", input
        ], token).ConfigureAwait(true);
        var mask = new byte[FrameWidth * FrameHeight];
        for (var y = 28; y < 57; y++)
            for (var x = 28; x < 44; x++) mask[y * FrameWidth + x] = 255;
        var output = Path.Combine(_directory, "paint's,[中文]-result.mkv");
        using var settings = new SettingsStore(Path.Combine(_directory, "paint-settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);

        using var preview = await processor.ExtractMaskedFrameAsync(input, TimeSpan.FromMilliseconds(100),
            FrameWidth, FrameHeight, mask, token).ConfigureAwait(true);
        var previewPixels = await DecodeGrayscaleAsync(preview, token).ConfigureAwait(true);
        Assert.InRange(previewPixels[(40 * FrameWidth) + 35], 0, 50);
        Assert.InRange(previewPixels[(40 * FrameWidth) + 75], 200, 255);
        Assert.True(await processor.DelogoMaskedAsync(input, output, FrameWidth, FrameHeight, mask,
            cancellationToken: token).ConfigureAwait(true));
        Assert.Equal(await StreamHashAsync(input, "a:0", token).ConfigureAwait(true),
            await StreamHashAsync(output, "a:0", token).ConfigureAwait(true));
        Assert.Equal(await FrameTimesAsync(input, token).ConfigureAwait(true),
            await FrameTimesAsync(output, token).ConfigureAwait(true));
        using var exported = await processor.ExtractVideoFrameAsync(output, TimeSpan.FromMilliseconds(100), token).ConfigureAwait(true);
        var exportedPixels = await DecodeGrayscaleAsync(exported, token).ConfigureAwait(true);
        Assert.InRange(exportedPixels[(40 * FrameWidth) + 35], 0, 50);
        Assert.InRange(exportedPixels[(40 * FrameWidth) + 75], 200, 255);
    }

    [Fact]
    public async Task MaskedDelogoRejectsWrongDimensionsAndCancellationWithoutOutput()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = await CreateInputAsync(token).ConfigureAwait(true);
        var output = Path.Combine(_directory, "wrong-size.mkv");
        using var settings = new SettingsStore(Path.Combine(_directory, "mask-settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        var mask = new byte[80 * 48];
        for (var y = 10; y < 20; y++)
            for (var x = 10; x < 20; x++) mask[y * 80 + x] = 255;

        Assert.False(await processor.DelogoMaskedAsync(input, output, 80, 48, mask,
            cancellationToken: token).ConfigureAwait(true));
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.partial.mkv"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await processor.ExtractMaskedFrameAsync(input, TimeSpan.Zero, 80, 48, mask, token).ConfigureAwait(true)).ConfigureAwait(true);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await processor.DelogoMaskedAsync(input, output, 80, 48, mask,
                cancellationToken: cancelled.Token).ConfigureAwait(true)).ConfigureAwait(true);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task MaskedDelogoPreservesVariableFrameTimesAndOptionalStreams()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = await CreateInputAsync(token).ConfigureAwait(true);
        var output = Path.Combine(_directory, "masked-vfr.mkv");
        var mask = new byte[FrameWidth * FrameHeight];
        for (var y = 20; y < 35; y++)
            for (var x = 20; x < 35; x++) mask[y * FrameWidth + x] = 255;
        using var settings = new SettingsStore(Path.Combine(_directory, "vfr-mask-settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);

        Assert.True(await processor.DelogoMaskedAsync(input, output, FrameWidth, FrameHeight, mask,
            cancellationToken: token).ConfigureAwait(true));
        var expectedTimes = await FrameTimesAsync(input, token).ConfigureAwait(true);
        var actualTimes = await FrameTimesAsync(output, token).ConfigureAwait(true);
        await AssertStreamTimingMatchesAsync(input, output, expectedTimes, actualTimes, token).ConfigureAwait(true);
        foreach (var stream in new[] { "a:0", "a:1", "s:0", "s:1" })
            Assert.Equal(await StreamHashAsync(input, stream, token).ConfigureAwait(true),
                await StreamHashAsync(output, stream, token).ConfigureAwait(true));
        Assert.Equal((await StreamsAsync(input, token).ConfigureAwait(true)).Title,
            (await StreamsAsync(output, token).ConfigureAwait(true)).Title);
    }

    [Fact]
    public async Task CancellingMaskedDelogoCleansTemporaryMaskAndDoesNotCommit()
    {
        using var settings = new SettingsStore(Path.Combine(_directory, "cancel-settings.json"));
        var runner = new BlockingMaskRunner();
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance, runner);
        var mask = new byte[FrameWidth * FrameHeight];
        mask[FrameWidth * 30 + 30] = 255;
        var output = Path.Combine(_directory, "cancelled.mkv");
        using var cancellation = new CancellationTokenSource();

        var task = processor.DelogoMaskedAsync("input.mkv", output, FrameWidth, FrameHeight, mask,
            cancellationToken: cancellation.Token);
        var maskDirectory = await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        var maskPath = Path.Combine(maskDirectory, "mask.pgm");
        Assert.True(File.Exists(maskPath));
        var actualMask = await File.ReadAllBytesAsync(maskPath, TestContext.Current.CancellationToken).ConfigureAwait(true);
        var header = Encoding.ASCII.GetBytes(FormattableString.Invariant($"P5\n{FrameWidth} {FrameHeight}\n255\n"));
        Assert.Equal(header.Concat(mask), actualMask);
        await cancellation.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task.ConfigureAwait(true)).ConfigureAwait(true);
        Assert.False(File.Exists(output));
        Assert.False(Directory.Exists(maskDirectory));
    }

    [Fact]
    public async Task StaticDelogoPreservesVariableFrameTimesAudioSubtitlesAndMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = await CreateInputAsync(token).ConfigureAwait(true);
        var output = Path.Combine(_directory, "result.mkv");
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);

        var succeeded = await processor.DelogoAsync(input, output, 10, 10, 30, 20,
            cancellationToken: token).ConfigureAwait(true);

        Assert.True(succeeded);
        Assert.True(File.Exists(output));
        var sourceTimes = await FrameTimesAsync(input, token).ConfigureAwait(true);
        var resultTimes = await FrameTimesAsync(output, token).ConfigureAwait(true);
        Assert.True(sourceTimes.Length > 10);
        Assert.True(sourceTimes.Zip(sourceTimes.Skip(1), (first, second) => second - first).Distinct().Count() > 1);
        await AssertStreamTimingMatchesAsync(input, output, sourceTimes, resultTimes, token).ConfigureAwait(true);

        var sourceStreams = await StreamsAsync(input, token).ConfigureAwait(true);
        var resultStreams = await StreamsAsync(output, token).ConfigureAwait(true);
        Assert.Equal("DownKyi timestamp test", sourceStreams.Title);
        Assert.Equal(sourceStreams.Title, resultStreams.Title);
        Assert.Equal(ExpectedLanguages, sourceStreams.AudioLanguages);
        Assert.Equal(sourceStreams.AudioLanguages, resultStreams.AudioLanguages);
        Assert.Equal(ExpectedLanguages, sourceStreams.SubtitleLanguages);
        Assert.Equal(sourceStreams.SubtitleLanguages, resultStreams.SubtitleLanguages);
        foreach (var stream in new[] { "a:0", "a:1", "s:0", "s:1" })
            Assert.Equal(await StreamHashAsync(input, stream, token).ConfigureAwait(true),
                await StreamHashAsync(output, stream, token).ConfigureAwait(true));
    }

    [Fact]
    public async Task StaticDelogoRejectsAnIncompatibleSubtitleWithoutCommittingAnOutput()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = await CreateInputAsync(token).ConfigureAwait(true);
        var output = Path.Combine(_directory, "incompatible.mp4");
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        var diagnostics = new List<string>();

        var succeeded = await processor.DelogoAsync(input, output, 10, 10, 30, 20, diagnostics.Add, token).ConfigureAwait(true);

        Assert.False(succeeded);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.partial.mp4"));
        Assert.True(File.Exists(input));
        Assert.Contains(diagnostics, message => message.Contains("subrip", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task StaticDelogoProcessesMpegTransportStreamWithoutChangingAudioOrFrameIntervals()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = await CreateTransportStreamInputAsync(token).ConfigureAwait(true);
        var output = Path.Combine(_directory, "result.ts");
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);

        Assert.True(await processor.DelogoAsync(input, output, 10, 10, 30, 20, cancellationToken: token).ConfigureAwait(true));
        var sourceTimes = await FrameTimesAsync(input, token).ConfigureAwait(true);
        var resultTimes = await FrameTimesAsync(output, token).ConfigureAwait(true);
        Assert.NotEmpty(sourceTimes);
        Assert.Equal(sourceTimes.Length, resultTimes.Length);
        foreach (var (source, result) in sourceTimes.Zip(resultTimes))
            Assert.InRange(Math.Abs((result - resultTimes[0]) - (source - sourceTimes[0])), 0, 0.0001m);
        Assert.Equal(await StreamHashAsync(input, "a:0", token).ConfigureAwait(true),
            await StreamHashAsync(output, "a:0", token).ConfigureAwait(true));
        var sourceStarts = await StartTimesAsync(input, token).ConfigureAwait(true);
        var resultStarts = await StartTimesAsync(output, token).ConfigureAwait(true);
        Assert.InRange(Math.Abs((resultStarts.Video - resultStarts.Audio) - (sourceStarts.Video - sourceStarts.Audio)), 0, 0.0001m);
    }

    [Fact]
    public async Task StaticDelogoPreservesVariableFrameTimesInWebmWithoutOptionalStreams()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var encoders = await RunAsync(FfmpegExecutableLocator.Ffmpeg, ["-hide_banner", "-encoders"], token).ConfigureAwait(true);
        if (!encoders.Contains("libvpx-vp9", StringComparison.Ordinal)) Assert.Skip("A WebM video encoder is required.");
        var raw = await CreateRawVideoAsync(30, token).ConfigureAwait(true);
        var input = Path.Combine(_directory, "input.webm");
        var output = Path.Combine(_directory, "result.webm");
        await RunAsync(FfmpegExecutableLocator.Ffmpeg,
        [
            "-v", "error", "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "160x96", "-framerate", "30", "-i", raw,
            "-vf", "settb=1/1000,setpts='N*33+if(mod(N,2),10,0)'", "-fps_mode", "passthrough",
            "-enc_time_base:v", "filter", "-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", input
        ], token).ConfigureAwait(true);
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);

        Assert.True(await processor.DelogoAsync(input, output, 10, 10, 30, 20, cancellationToken: token).ConfigureAwait(true));
        var sourceTimes = await FrameTimesAsync(input, token).ConfigureAwait(true);
        var resultTimes = await FrameTimesAsync(output, token).ConfigureAwait(true);
        Assert.True(sourceTimes.Length > 10);
        Assert.True(sourceTimes.Zip(sourceTimes.Skip(1), (first, second) => second - first).Distinct().Count() > 1);
        Assert.Equal(sourceTimes.Length, resultTimes.Length);
        foreach (var (source, result) in sourceTimes.Zip(resultTimes))
            Assert.InRange(Math.Abs(result - source), 0, 0.001m);
    }

    [Fact]
    public async Task MissingTransportStreamEncoderFailsWithoutCommittingAnOutput()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = await CreateTransportStreamInputAsync(token).ConfigureAwait(true);
        var output = Path.Combine(_directory, "missing-encoder.ts");
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance, new MissingEncoderRunner());
        var diagnostics = new List<string>();

        var succeeded = await processor.DelogoAsync(input, output, 10, 10, 30, 20, diagnostics.Add, token).ConfigureAwait(true);

        Assert.False(succeeded);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.partial.ts"));
        Assert.Contains(diagnostics, message => message.Contains("encoder", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DelogoKeepsAssSubtitlesAndTheirFontAttachment()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = await CreateAttachmentInputAsync(includeSubtitle: true, token).ConfigureAwait(true);
        var output = Path.Combine(_directory, "ass-result.mkv");
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        var succeeded = await processor.DelogoAsync(input, output, 10, 10, 30, 20,
            cancellationToken: token).ConfigureAwait(true);

        Assert.True(succeeded);
        var originalAttachment = Assert.Single(await AttachmentsAsync(input, token).ConfigureAwait(true));
        var outputAttachment = Assert.Single(await AttachmentsAsync(output, token).ConfigureAwait(true));
        Assert.Equal("DownKyiTest.ttf", originalAttachment.Filename);
        Assert.Equal("font/ttf", originalAttachment.Mimetype);
        var expectedHash = $"SHA256:{Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(TestFontBase64)))}";
        Assert.Equal(expectedHash, originalAttachment.Hash);
        Assert.Equal(originalAttachment, outputAttachment);
        Assert.Equal(await StreamHashAsync(input, "s:0", token).ConfigureAwait(true),
            await StreamHashAsync(output, "s:0", token).ConfigureAwait(true));
        var originalSubtitleHeader = await StreamExtraHashAsync(input, "s:0", token).ConfigureAwait(true);
        Assert.StartsWith("SHA256:", originalSubtitleHeader, StringComparison.Ordinal);
        Assert.Equal(originalSubtitleHeader, await StreamExtraHashAsync(output, "s:0", token).ConfigureAwait(true));
    }

    [Fact]
    public async Task AttachmentInAnIncompatibleContainerFailsWithoutCommittingAnOutput()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var input = await CreateAttachmentInputAsync(includeSubtitle: false, token).ConfigureAwait(true);
        var output = Path.Combine(_directory, "attachment.mp4");
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        var diagnostics = new List<string>();

        var succeeded = await processor.DelogoAsync(input, output, 10, 10, 30, 20, diagnostics.Add, token).ConfigureAwait(true);

        Assert.False(succeeded);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.partial.mp4"));
        Assert.Contains(diagnostics, message => message.Contains("not currently supported", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DelogoKeepsTransportStreamDataPackets()
    {
        var token = TestContext.Current.CancellationToken;
        await RequireToolsAsync(token).ConfigureAwait(true);
        var sourceVideo = await CreateTransportStreamInputAsync(token).ConfigureAwait(true);
        var dataFile = Path.Combine(_directory, "metadata.bin");
        var payload = Encoding.UTF8.GetBytes("DownKyi non-audio/video stream test");
        await File.WriteAllBytesAsync(dataFile, payload, token).ConfigureAwait(true);
        var input = Path.Combine(_directory, "data-source.ts");
        var output = Path.Combine(_directory, "data-result.ts");
        await RunAsync(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-i", sourceVideo, "-f", "data", "-i", dataFile,
                "-map", "0", "-map", "1:d:0", "-c", "copy", input], token).ConfigureAwait(true);
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);

        Assert.True(await processor.DelogoAsync(input, output, 10, 10, 30, 20, cancellationToken: token).ConfigureAwait(true));
        var sourceHash = await StreamHashAsync(input, "d:0", token).ConfigureAwait(true);
        Assert.Equal($"SHA256={Convert.ToHexStringLower(SHA256.HashData(payload))}", sourceHash);
        Assert.Equal(sourceHash, await StreamHashAsync(output, "d:0", token).ConfigureAwait(true));
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
        GC.SuppressFinalize(this);
    }

    private async Task RequireToolsAsync(CancellationToken token)
    {
        FfmpegTestTools.RequireProjectTools();
        foreach (var executable in new[] { FfmpegExecutableLocator.Ffmpeg, FfmpegExecutableLocator.Ffprobe })
        {
            var version = await _runner.RunAsync(new FfmpegCommand(executable, ["-version"], "probe"),
                TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
            if (!version.Succeeded)
            {
                if (Environment.GetEnvironmentVariable("DOWNKYI_REQUIRE_FFMPEG_TESTS") == "1")
                    Assert.Fail("FFmpeg and ffprobe are required by the cross-platform delogo CI tests.");
                Assert.Skip("FFmpeg and ffprobe are required for the delogo integration test.");
            }
        }
    }

    private async Task<byte[]> DecodeGrayscaleAsync(MemoryStream image, CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        var jpeg = Path.Combine(_directory, $"{id}.jpg");
        var raw = Path.Combine(_directory, $"{id}.gray");
        await File.WriteAllBytesAsync(jpeg, image.ToArray(), token).ConfigureAwait(true);
        await RunAsync(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-y", "-i", jpeg, "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", raw],
            token).ConfigureAwait(true);
        var pixels = await File.ReadAllBytesAsync(raw, token).ConfigureAwait(true);
        Assert.Equal(FrameWidth * FrameHeight, pixels.Length);
        return pixels;
    }

    private async Task<string> CreateInputAsync(CancellationToken token)
    {
        var raw = await CreateRawVideoAsync(60, token).ConfigureAwait(true);
        var firstAudio = await CreateWaveAsync("first.wav", 440, 2, token).ConfigureAwait(true);
        var secondAudio = await CreateWaveAsync("second.wav", 880, 2, token).ConfigureAwait(true);
        var english = Path.Combine(_directory, "english.srt");
        var chinese = Path.Combine(_directory, "chinese.srt");
        await File.WriteAllTextAsync(english, "1\n00:00:00,300 --> 00:00:01,700\nFirst subtitle\n", token).ConfigureAwait(true);
        await File.WriteAllTextAsync(chinese, "1\n00:00:00,500 --> 00:00:01,800\nSecond subtitle\n", token).ConfigureAwait(true);
        var input = Path.Combine(_directory, "input.mkv");
        await RunAsync(FfmpegExecutableLocator.Ffmpeg,
        [
            "-v", "error", "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "160x96", "-framerate", "30", "-i", raw,
            "-i", firstAudio, "-i", secondAudio,
            "-i", english, "-i", chinese,
            "-map", "0:v:0", "-map", "1:a:0", "-map", "2:a:0", "-map", "3:s:0", "-map", "4:s:0",
            "-vf", "settb=1/1000,setpts='N*33+if(mod(N,2),10,0)'", "-fps_mode", "passthrough",
            "-enc_time_base:v", "filter", "-c:v", "mpeg4", "-q:v", "3", "-c:a", "aac", "-c:s", "srt",
            "-metadata", "title=DownKyi timestamp test",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=zho",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=zho", input
        ], token).ConfigureAwait(true);
        return input;
    }

    private async Task<string> CreateTransportStreamInputAsync(CancellationToken token)
    {
        var raw = await CreateRawVideoAsync(30, token).ConfigureAwait(true);
        var audio = await CreateWaveAsync("tone.wav", 440, 1, token).ConfigureAwait(true);
        var input = Path.Combine(_directory, "input.ts");
        await RunAsync(FfmpegExecutableLocator.Ffmpeg,
        [
            "-v", "error", "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "160x96", "-framerate", "30", "-i", raw,
            "-i", audio, "-map", "0:v:0", "-map", "1:a:0",
            "-c:v", "mpeg2video", "-c:a", "mp2", input
        ], token).ConfigureAwait(true);
        return input;
    }

    private async Task<string> CreateAttachmentInputAsync(bool includeSubtitle, CancellationToken token)
    {
        var raw = await CreateRawVideoAsync(30, token).ConfigureAwait(true);
        var font = Path.Combine(_directory, "font.ttf");
        await File.WriteAllBytesAsync(font, Convert.FromBase64String(TestFontBase64), token).ConfigureAwait(true);
        var arguments = new List<string>
        {
            "-v", "error", "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "160x96", "-framerate", "30", "-i", raw
        };
        if (includeSubtitle)
        {
            var subtitle = Path.Combine(_directory, "subtitle.ass");
            await File.WriteAllTextAsync(subtitle,
                """
                [Script Info]
                ScriptType: v4.00+
                PlayResX: 160
                PlayResY: 96
                [V4+ Styles]
                Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
                Style: Default,DownKyiTest,24,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,1,0,2,10,10,10,1
                [Events]
                Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
                Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,AAA
                """, token).ConfigureAwait(true);
            arguments.AddRange(["-i", subtitle, "-map", "0:v:0", "-map", "1:s:0", "-c:s", "copy"]);
        }
        else
        {
            arguments.AddRange(["-map", "0:v:0"]);
        }
        var input = Path.Combine(_directory, "attachment.mkv");
        arguments.AddRange([
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-attach", font,
            "-metadata:s:t:0", "mimetype=font/ttf", "-metadata:s:t:0", "filename=DownKyiTest.ttf", input
        ]);
        await RunAsync(FfmpegExecutableLocator.Ffmpeg, arguments, token).ConfigureAwait(true);
        return input;
    }

    private async Task<string> CreateRawVideoAsync(int frameCount, CancellationToken token)
    {
        var data = new byte[checked(FrameWidth * FrameHeight * 3 * frameCount)];
        var offset = 0;
        for (var frame = 0; frame < frameCount; frame++)
        {
            for (var y = 0; y < FrameHeight; y++)
            {
                for (var x = 0; x < FrameWidth; x++)
                {
                    data[offset++] = (byte)((x * 3 + frame * 5) % 256);
                    data[offset++] = (byte)((y * 4 + frame * 3) % 256);
                    data[offset++] = (byte)((x + y + frame * 7) % 256);
                }
            }
        }
        var raw = Path.Combine(_directory, "input.rgb");
        await File.WriteAllBytesAsync(raw, data, token).ConfigureAwait(true);
        return raw;
    }

    private async Task<string> CreateWaveAsync(string filename, int frequency, int duration, CancellationToken token)
    {
        const int sampleRate = 48000;
        const short channels = 1;
        const short bitsPerSample = 16;
        var sampleCount = checked(sampleRate * duration);
        var byteCount = checked(sampleCount * channels * (bitsPerSample / 8));
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + byteCount);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write(channels);
            writer.Write(sampleRate);
            writer.Write(sampleRate * channels * (bitsPerSample / 8));
            writer.Write((short)(channels * (bitsPerSample / 8)));
            writer.Write(bitsPerSample);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(byteCount);
            for (var sample = 0; sample < sampleCount; sample++)
                writer.Write((short)(12000 * Math.Sin(2 * Math.PI * frequency * sample / sampleRate)));
        }
        var path = Path.Combine(_directory, filename);
        await File.WriteAllBytesAsync(path, buffer.ToArray(), token).ConfigureAwait(true);
        return path;
    }

    private async Task<decimal[]> FrameTimesAsync(string path, CancellationToken token)
    {
        var json = await RunAsync(FfmpegExecutableLocator.Ffprobe,
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "frame=best_effort_timestamp_time", "-of", "json", path], token).ConfigureAwait(true);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("frames").EnumerateArray()
            .Select(frame => decimal.Parse(frame.GetProperty("best_effort_timestamp_time").GetString()!, CultureInfo.InvariantCulture)).ToArray();
    }

    private async Task AssertStreamTimingMatchesAsync(string input, string output, decimal[] sourceFrames,
        decimal[] resultFrames, CancellationToken token)
    {
        Assert.NotEmpty(sourceFrames);
        Assert.Equal(sourceFrames.Length, resultFrames.Length);
        foreach (var (source, result) in sourceFrames.Zip(resultFrames))
            Assert.InRange(Math.Abs((result - resultFrames[0]) - (source - sourceFrames[0])), 0, 0.001m);

        foreach (var stream in new[] { "a:0", "a:1", "s:0", "s:1" })
        {
            var sourcePackets = await PacketTimesAsync(input, stream, token).ConfigureAwait(true);
            var resultPackets = await PacketTimesAsync(output, stream, token).ConfigureAwait(true);
            Assert.NotEmpty(sourcePackets);
            Assert.Equal(sourcePackets.Length, resultPackets.Length);
            foreach (var (source, result) in sourcePackets.Zip(resultPackets))
                Assert.InRange(Math.Abs((result - resultFrames[0]) - (source - sourceFrames[0])), 0, 0.001m);
        }
    }

    private async Task<decimal[]> PacketTimesAsync(string path, string stream, CancellationToken token)
    {
        var json = await RunAsync(FfmpegExecutableLocator.Ffprobe,
            ["-v", "error", "-select_streams", stream, "-show_entries", "packet=pts_time", "-of", "json", path], token).ConfigureAwait(true);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("packets").EnumerateArray()
            .Select(packet => decimal.Parse(packet.GetProperty("pts_time").GetString()!, CultureInfo.InvariantCulture)).ToArray();
    }

    private async Task<(string? Title, string?[] AudioLanguages, string?[] SubtitleLanguages)> StreamsAsync(string path, CancellationToken token)
    {
        var json = await RunAsync(FfmpegExecutableLocator.Ffprobe,
            ["-v", "error", "-show_entries", "format_tags=title:stream=codec_type:stream_tags=language", "-of", "json", path], token).ConfigureAwait(true);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var streams = root.GetProperty("streams").EnumerateArray().ToArray();
        return (FindTag(root.GetProperty("format"), "title"),
            Languages(streams, "audio"), Languages(streams, "subtitle"));
    }

    private async Task<(decimal Video, decimal Audio)> StartTimesAsync(string path, CancellationToken token)
    {
        var json = await RunAsync(FfmpegExecutableLocator.Ffprobe,
            ["-v", "error", "-show_entries", "stream=codec_type,start_time", "-of", "json", path], token).ConfigureAwait(true);
        using var document = JsonDocument.Parse(json);
        var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.Single(stream => stream.GetProperty("codec_type").GetString() == "video");
        var audio = streams.Single(stream => stream.GetProperty("codec_type").GetString() == "audio");
        return (decimal.Parse(video.GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture),
            decimal.Parse(audio.GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture));
    }

    private async Task<Attachment[]> AttachmentsAsync(string path, CancellationToken token)
    {
        var json = await RunAsync(FfmpegExecutableLocator.Ffprobe,
            ["-v", "error", "-show_entries", "stream=codec_type,extradata_hash:stream_tags=filename,mimetype",
                "-show_data_hash", "sha256", "-of", "json", path], token).ConfigureAwait(true);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("streams").EnumerateArray()
            .Where(stream => stream.GetProperty("codec_type").GetString() == "attachment")
            .Select(stream => new Attachment(FindTag(stream, "filename"), FindTag(stream, "mimetype"),
                stream.GetProperty("extradata_hash").GetString())).ToArray();
    }

    private static string?[] Languages(JsonElement[] streams, string codecType) => streams
        .Where(stream => stream.GetProperty("codec_type").GetString() == codecType)
        .Select(stream => FindTag(stream, "language")).ToArray();

    private static string? FindTag(JsonElement element, string name)
    {
        if (!element.TryGetProperty("tags", out var tags)) return null;
        foreach (var tag in tags.EnumerateObject())
            if (tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return tag.Value.GetString();
        return null;
    }

    private async Task<string> StreamHashAsync(string path, string stream, CancellationToken token) =>
        (await RunAsync(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-i", path, "-map", $"0:{stream}", "-c", "copy", "-f", "hash", "-hash", "sha256", "-"], token).ConfigureAwait(true)).Trim();

    private async Task<string> StreamExtraHashAsync(string path, string stream, CancellationToken token) =>
        (await RunAsync(FfmpegExecutableLocator.Ffprobe,
            ["-v", "error", "-select_streams", stream, "-show_entries", "stream=extradata_hash", "-show_data_hash", "sha256",
                "-of", "default=noprint_wrappers=1:nokey=1", path], token).ConfigureAwait(true)).Trim();

    private async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
    {
        var result = await _runner.RunAsync(new FfmpegCommand(executable, arguments, "test"),
            TimeSpan.FromSeconds(30), token).ConfigureAwait(true);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput;
    }

    private sealed class MissingEncoderRunner : IFfmpegProcessRunner
    {
        public Task<FfmpegProcessResult> RunAsync(FfmpegCommand command, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Assert.Contains("libx264", command.Arguments);
            var arguments = command.Arguments.Select(argument => argument == "libx264" ? "downkyi_missing_encoder" : argument);
            return new FfmpegProcessRunner().RunAsync(new FfmpegCommand(command.Executable, arguments, command.Operation), timeout, cancellationToken);
        }
    }

    private sealed class BlockingMaskRunner : IFfmpegProcessRunner
    {
        public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<FfmpegProcessResult> RunAsync(
            FfmpegCommand command, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(command.WorkingDirectory!);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("The blocking test runner should be cancelled.");
        }
    }

    private readonly record struct Attachment(string? Filename, string? Mimetype, string? Hash);
}
