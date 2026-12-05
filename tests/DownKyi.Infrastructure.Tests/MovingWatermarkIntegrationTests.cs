using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace DownKyi.Infrastructure.Tests;

public sealed class MovingWatermarkIntegrationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"downkyi-tracking-{Guid.NewGuid():N}");

    [Fact]
    public async Task ResumeAnalyzesOnlyTheUnresolvedSuffixAndPreservesEarlierPositions()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "resume-suffix.mp4");
        CreateVideo(video, frameCount: 100);
        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 20));
        using var initialImage = new Mat();
        Assert.True(capture.Read(initialImage));
        Assert.True(Cv2.ImEncode(".png", initialImage, out var initialPng));
        var initialPosition = Position(20);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, initialPng, initialPosition.X, initialPosition.Y,
            94, 32, TimeSpan.FromSeconds(1), cancellationToken: token).ConfigureAwait(true);
        var partial = track.MarkAllUncertainFrom(TimeSpan.FromSeconds(4));
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 80));
        using var resumedImage = new Mat();
        Assert.True(capture.Read(resumedImage));
        Assert.True(Cv2.ImEncode(".png", resumedImage, out var resumedPng));
        var selectedPosition = Position(80);
        var maximumProgress = 0;
        var resumed = await FfmpegProcessor.ResumeWatermarkAsync(video, resumedPng, selectedPosition.X, selectedPosition.Y,
            94, 32, TimeSpan.FromSeconds(4), partial, false, count => maximumProgress = Math.Max(maximumProgress, count), token).ConfigureAwait(true);
        var repaired = partial.ResumeWith(resumed, TimeSpan.FromSeconds(4), false);
        Assert.Equal(track.FrameAt(TimeSpan.FromSeconds(1)), repaired.FrameAt(TimeSpan.FromSeconds(1)));
        Assert.Equal(selectedPosition, repaired.FrameAtOrAfter(TimeSpan.FromSeconds(4)).Position);
        Assert.InRange(maximumProgress, 1, 21);
    }

    [Theory]
    [InlineData("offset")]
    [InlineData("audio-first")]
    [InlineData("vfr")]
    public async Task ResumeUsesTheSameTimelineAsInitialTracking(string scenario)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "resume-source.mp4");
        var video = Path.Combine(_directory, $"resume-{scenario}.mp4");
        CreateVideo(source, frameCount: 100);
        var runner = new FfmpegProcessRunner();
        FfmpegCommand command;
        if (scenario == "audio-first")
        {
            var audio = Path.Combine(_directory, "resume-audio.wav");
            CreateAudio(audio);
            command = new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-v", "error", "-itsoffset", "5", "-i", source, "-i", audio,
                 "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", "aac", video], "resume-audio");
        }
        else if (scenario == "offset")
            command = new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-v", "error", "-itsoffset", "5", "-i", source, "-map", "0:v:0", "-c", "copy", "-copyts", video], "resume-offset");
        else
            command = new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
                ["-v", "error", "-i", source, "-vf", "setpts='PTS+gte(N,30)*0.2/TB'", "-fps_mode", "passthrough", video], "resume-vfr");
        var conversion = await runner.RunAsync(command, TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
        Assert.True(conversion.Succeeded, conversion.StandardError);

        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 20));
        using var initialImage = new Mat();
        Assert.True(capture.Read(initialImage));
        Assert.True(Cv2.ImEncode(".png", initialImage, out var initialPng));
        var initialPosition = Position(20);
        var firstTime = TimeSpan.FromSeconds(scenario == "audio-first" ? 6 : 1);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, initialPng, initialPosition.X, initialPosition.Y,
            94, 32, firstTime, cancellationToken: token).ConfigureAwait(true);
        var resumeTime = TimeSpan.FromSeconds(scenario == "audio-first" ? 9 : scenario == "vfr" ? 4.2 : 4);
        var partial = track.MarkAllUncertainFrom(resumeTime);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 80));
        using var resumedImage = new Mat();
        Assert.True(capture.Read(resumedImage));
        Assert.True(Cv2.ImEncode(".png", resumedImage, out var resumedPng));
        var selectedPosition = Position(80);
        var maximumProgress = 0;
        var resumed = await FfmpegProcessor.ResumeWatermarkAsync(video, resumedPng, selectedPosition.X, selectedPosition.Y,
            94, 32, resumeTime, partial, false, count => maximumProgress = Math.Max(maximumProgress, count), token).ConfigureAwait(true);
        var repaired = partial.ResumeWith(resumed, resumeTime, false);
        Assert.Equal(track.FrameAt(firstTime), repaired.FrameAt(firstTime));
        Assert.Equal(selectedPosition, repaired.FrameAtOrAfter(resumeTime).Position);
        Assert.InRange(maximumProgress, 1, 21);
    }

    [Fact]
    public async Task ResumeRejectsAReplacementVideoAtTheSamePath()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "replace-source.mp4");
        CreateVideo(video, frameCount: 60);
        using var capture = new VideoCapture(video);
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var anchor = Position(0);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, png, anchor.X, anchor.Y, 94, 32,
            TimeSpan.Zero, cancellationToken: token).ConfigureAwait(true);
        var partial = track.MarkAllUncertainFrom(TimeSpan.FromSeconds(1));
        capture.Release();
        File.SetLastWriteTimeUtc(video, File.GetLastWriteTimeUtc(video).AddSeconds(5));
        await Assert.ThrowsAsync<WatermarkTrackingException>(() => FfmpegProcessor.ResumeWatermarkAsync(
            video, png, anchor.X, anchor.Y, 94, 32, TimeSpan.FromSeconds(1), partial, false, null, token)).ConfigureAwait(true);
    }

    [Fact]
    public async Task TrackingUsesTheVideoPresentationTimelineWhenAudioStartsEarlier()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var videoOnly = Path.Combine(_directory, "delayed-video-source.mp4");
        var audio = Path.Combine(_directory, "early-audio.wav");
        var input = Path.Combine(_directory, "delayed-video.mp4");
        CreateVideo(videoOnly);
        CreateAudio(audio);
        var runner = new FfmpegProcessRunner();
        var mux = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-itsoffset", "5", "-i", videoOnly, "-i", audio,
             "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", "aac", input], "fixture"),
            TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
        Assert.True(mux.Succeeded, mux.StandardError);
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        var anchorTime = TimeSpan.FromSeconds(5.4);
        using var preview = await processor.ExtractVideoFrameAsync(input, anchorTime, token).ConfigureAwait(true);
        var anchor = Position(8);

        var track = await FfmpegProcessor.TrackWatermarkAsync(input, preview.ToArray(), anchor.X, anchor.Y,
            94, 32, anchorTime, cancellationToken: token).ConfigureAwait(true);

        Assert.Equal(anchor, track.FrameAtOrAfter(anchorTime).Position);
        var later = track.FrameAtOrAfter(TimeSpan.FromSeconds(6)).Position;
        Assert.InRange(later.X, Position(20).X - 6, Position(20).X + 6);
        Assert.InRange(later.Y, Position(20).Y - 6, Position(20).Y + 6);
        var beforeVideo = track.FrameAtOrAfter(TimeSpan.FromSeconds(0.9)).Position;
        Assert.InRange(beforeVideo.X, Position(0).X - 6, Position(0).X + 6);
        Assert.InRange(beforeVideo.Y, Position(0).Y - 6, Position(0).Y + 6);
    }

    [Fact]
    public async Task TracksATransparentWatermarkAcrossAChangeFromTexturedToClearBackground()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        await RequireFfmpegAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "changing-background.mp4");
        CreateTransparentVideo(video);
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        using var preview = await processor.ExtractVideoFrameAsync(video, TimeSpan.FromSeconds(0.5),
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        var anchor = TransparentPosition(6);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, preview.ToArray(), anchor.X, anchor.Y, 300, 60,
            TimeSpan.FromSeconds(0.5), cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(144, track.FrameCount);
        foreach (var frame in new[] { 0, 6, 24, 48, 72, 120, 143 })
        {
            var expected = TransparentPosition(frame);
            var actual = track.At(TimeSpan.FromSeconds((frame + 0.01) / 12));
            Assert.InRange(actual.X, expected.X - 4, expected.X + 4);
            Assert.InRange(actual.Y, expected.Y - 4, expected.Y + 4);
        }
    }

    [Fact]
    public async Task MarksAnUnresolvedHighResolutionIntervalWhenTheWatermarkDisappears()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        await RequireFfmpegAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "disappearing-watermark.mp4");
        CreateTransparentVideo(video, missingFrom: 48);
        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 6));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var anchor = TransparentPosition(6);
        var track = await FfmpegProcessor.TrackWatermarkAsync(
            video, png, anchor.X, anchor.Y, 300, 60, TimeSpan.FromSeconds(0.5),
            cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(track.IsComplete);
        Assert.Equal(WatermarkFrameState.Uncertain, track.FrameAt(TimeSpan.FromSeconds(10)).State);
        Assert.Equal(WatermarkFrameState.Tracked, track.FrameAt(TimeSpan.FromSeconds(0.5)).State);
        Assert.Throws<InvalidOperationException>(() => track.ToFilter());
    }

    [Fact]
    public async Task AShortDisappearanceOfAClearWatermarkRequiresReview()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "short-gap.mp4");
        CreateVideo(video, missingFrom: 40, missingThrough: 49, frameCount: 80);
        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 6));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var anchor = Position(6);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, png, anchor.X, anchor.Y, 94, 32,
            TimeSpan.FromSeconds(0.3), cancellationToken: token).ConfigureAwait(true);

        Assert.False(track.IsComplete);
        Assert.Equal(WatermarkFrameState.Tracked, track.FrameAt(TimeSpan.FromSeconds(1.8)).State);
        Assert.InRange(track.FirstIssueTime!.Value.TotalSeconds, 1.95, 2.1);
        Assert.Equal(WatermarkFrameState.Uncertain, track.FrameAt(TimeSpan.FromSeconds(2.2)).State);
    }

    [Fact]
    public async Task ADisappearingWatermarkOverPersistentTextRequiresReview()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "persistent-text-gap.mp4");
        CreatePersistentTextGapVideo(video);
        using var capture = new VideoCapture(video);
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, png, 70, 60, 150, 38, TimeSpan.Zero,
            cancellationToken: token).ConfigureAwait(true);

        Assert.False(track.IsComplete);
        Assert.InRange(track.FirstIssueTime!.Value.TotalSeconds, 3.95, 4.1);
        Assert.Equal(WatermarkFrameState.Tracked, track.FrameAt(TimeSpan.FromSeconds(3.8)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, track.FrameAt(TimeSpan.FromSeconds(4.2)).State);
    }

    [Fact]
    public async Task FastHighResolutionMovementIsTrackedAtEveryFrame()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "fast-small.mp4");
        var video = Path.Combine(_directory, "fast-large.mp4");
        CreateVideo(source);
        var runner = new FfmpegProcessRunner();
        var scaled = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-i", source, "-vf", "scale=1280:720:flags=neighbor", video], "fixture"),
            TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
        Assert.True(scaled.Succeeded, scaled.StandardError);
        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 31));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var anchor = Position(31);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, png, (anchor.X * 4) + 1, (anchor.Y * 4) + 1, 376, 128,
            TimeSpan.FromSeconds(1.525), cancellationToken: token).ConfigureAwait(true);

        Assert.Equal(60, track.FrameCount);
        Assert.Equal(new WatermarkPosition((anchor.X * 4) + 1, (anchor.Y * 4) + 1),
            track.FrameAtOrAfter(TimeSpan.FromSeconds(1.525)).Position);
        for (var frame = 0; frame < 60; frame++)
        {
            var expected = Position(frame);
            var actual = track.At(TimeSpan.FromSeconds((frame + 0.01) / 20));
            Assert.InRange(actual.X, (expected.X * 4) - 6, (expected.X * 4) + 6);
            Assert.InRange(actual.Y, (expected.Y * 4) - 6, (expected.Y * 4) + 6);
        }
    }

    [Fact]
    public async Task HighResolutionTrackingPreservesTheExactSelectionOnTheAnchoredFrame()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "anchor-small.mp4");
        var video = Path.Combine(_directory, "anchor-large.mp4");
        CreateVideo(source);
        var runner = new FfmpegProcessRunner();
        var scaled = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-i", source, "-vf", "scale=1280:720:flags=neighbor", video], "fixture"),
            TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
        Assert.True(scaled.Succeeded, scaled.StandardError);
        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 31));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var position = Position(31);
        var selection = new WatermarkPosition((position.X * 4) + 2, (position.Y * 4) + 2);
        var comparison = new WatermarkPosition((position.X * 4) + 1, (position.Y * 4) + 3);
        var time = TimeSpan.FromSeconds(1.525);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, png, selection.X, selection.Y, 376, 128, time,
            cancellationToken: token).ConfigureAwait(true);
        var sameScaledBox = await FfmpegProcessor.TrackWatermarkAsync(video, png, comparison.X, comparison.Y, 376, 128, time,
            cancellationToken: token).ConfigureAwait(true);

        var anchored = track.FrameAtOrAfter(time);
        Assert.Equal(new WatermarkFrame(selection, 376, 128, WatermarkFrameState.Tracked), anchored);
        Assert.Equal(new WatermarkFrame(comparison, 376, 128, WatermarkFrameState.Tracked), sameScaledBox.FrameAtOrAfter(time));
        for (var frame = 0; frame < track.FrameCount; frame++)
        {
            if (frame == 31) continue;
            var frameTime = TimeSpan.FromSeconds((frame + 0.01) / 20);
            Assert.Equal(sameScaledBox.FrameAt(frameTime), track.FrameAt(frameTime));
        }
    }

    [Fact]
    public async Task TracksFramesOnBothSidesOfSelectionAndRemovesThemWhileKeepingAudio()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        var runner = new FfmpegProcessRunner();
        var version = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg, ["-version"], "probe"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        if (!version.Succeeded) Assert.Skip("FFmpeg is required for the moving watermark integration test.");
        Directory.CreateDirectory(_directory);
        var videoOnly = Path.Combine(_directory, "silent.mp4");
        var video = Path.Combine(_directory, "input.mp4");
        var audio = Path.Combine(_directory, "tone.wav");
        var output = Path.Combine(_directory, "output.mp4");
        CreateVideo(videoOnly);
        CreateAudio(audio);
        var mux = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-i", videoOnly, "-i", audio, "-c:v", "copy", "-c:a", "aac", "-shortest", video], "fixture"),
            TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
        Assert.True(mux.Succeeded, mux.StandardError);

        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 30));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var anchor = Position(30);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, png, anchor.X, anchor.Y, 94, 32,
            TimeSpan.FromSeconds(1.5), cancellationToken: token).ConfigureAwait(true);
        Assert.Equal(60, track.FrameCount);
        foreach (var frame in new[] { 0, 10, 30, 45, 59 })
        {
            var expected = Position(frame);
            var actual = track.At(TimeSpan.FromSeconds((frame + 0.01) / 20));
            Assert.InRange(actual.X, expected.X - 2, expected.X + 2);
            Assert.InRange(actual.Y, expected.Y - 2, expected.Y + 2);
        }

        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        Assert.True(await processor.DelogoTrackedAsync(video, output, track, cancellationToken: token).ConfigureAwait(true));
        var probe = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffprobe,
            ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=codec_name", "-of", "csv=p=0", output], "audio"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        Assert.True(probe.Succeeded, probe.StandardError);
        Assert.Contains("aac", probe.StandardOutput, StringComparison.Ordinal);
        var inputAudio = await AudioHashAsync(runner, video, token).ConfigureAwait(true);
        var outputAudio = await AudioHashAsync(runner, output, token).ConfigureAwait(true);
        Assert.Equal(inputAudio, outputAudio);

        using var rendered = new VideoCapture(output);
        foreach (var frame in new[] { 0, 30, 59 })
        {
            capture.Set(VideoCaptureProperties.PosFrames, frame);
            rendered.Set(VideoCaptureProperties.PosFrames, frame);
            using var before = new Mat();
            using var after = new Mat();
            Assert.True(capture.Read(before));
            Assert.True(rendered.Read(after));
            var p = Position(frame);
            using var beforeRegion = new Mat(before, new Rect(p.X + 5, p.Y + 6, 80, 22));
            using var afterRegion = new Mat(after, new Rect(p.X + 5, p.Y + 6, 80, 22));
            Assert.True(Cv2.Mean(beforeRegion).Val0 > Cv2.Mean(afterRegion).Val0 + 8);
        }
    }

    [Fact]
    public async Task RefusesToTrackAnEmptySelection()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        using var blank = new Mat(100, 160, MatType.CV_8UC3, Scalar.All(80));
        Assert.True(Cv2.ImEncode(".png", blank, out var png));
        await Assert.ThrowsAsync<WatermarkTrackingException>(() => FfmpegProcessor.TrackWatermarkAsync(
            "not-used.mp4", png, 10, 10, 50, 30, TimeSpan.Zero,
            cancellationToken: TestContext.Current.CancellationToken)).ConfigureAwait(true);
    }

    [Fact]
    public async Task ReportsAnUnavailableSourceAsATrackingFailure()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        using var frame = new Mat(100, 160, MatType.CV_8UC3, Scalar.All(80));
        Assert.True(Cv2.ImEncode(".png", frame, out var png));
        var exception = await Assert.ThrowsAsync<WatermarkTrackingException>(() => FfmpegProcessor.TrackWatermarkAsync(
            Path.Combine(_directory, "missing.mp4"), png, 10, 10, 50, 30, TimeSpan.Zero,
            cancellationToken: TestContext.Current.CancellationToken)).ConfigureAwait(true);
        Assert.IsAssignableFrom<IOException>(exception.InnerException);
    }

    [Fact]
    public async Task PreservesTheTrackedSectionWhenTheWatermarkCannotBeLocated()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        var runner = new FfmpegProcessRunner();
        var version = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg, ["-version"], "probe"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        if (!version.Succeeded) Assert.Skip("FFmpeg is required for the moving watermark integration test.");
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "missing.mp4");
        CreateVideo(video, missingFrom: 20, missingThrough: 139, frameCount: 160);
        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 150));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var anchor = Position(150);
        var track = await FfmpegProcessor.TrackWatermarkAsync(
            video, png, anchor.X, anchor.Y, 94, 32, TimeSpan.FromSeconds(7.5),
            cancellationToken: token).ConfigureAwait(true);
        Assert.False(track.IsComplete);
        Assert.True(track.FirstIssueIsBeforeTrack);
        Assert.InRange(track.FirstIssueTime!.Value.TotalSeconds, 1, 7);
        Assert.Equal(WatermarkFrameState.Uncertain, track.FrameAt(TimeSpan.FromSeconds(3)).State);
        Assert.Equal(WatermarkFrameState.Tracked, track.FrameAt(TimeSpan.FromSeconds(7.5)).State);
    }

    [Fact]
    public async Task BrieflyObscuredWatermarkCanResumeItsTrajectory()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        var runner = new FfmpegProcessRunner();
        var version = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg, ["-version"], "probe"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        if (!version.Succeeded) Assert.Skip("FFmpeg is required for the moving watermark integration test.");
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "brief-gap.mp4");
        CreateVideo(video, missingFrom: 20, missingThrough: 20);
        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 30));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var anchor = Position(30);
        var track = await FfmpegProcessor.TrackWatermarkAsync(video, png, anchor.X, anchor.Y, 94, 32,
            TimeSpan.FromSeconds(1.5), cancellationToken: token).ConfigureAwait(true);
        var expected = Position(20);
        var estimated = track.At(TimeSpan.FromSeconds(1.001));
        Assert.InRange(estimated.X, expected.X - 4, expected.X + 4);
        Assert.InRange(estimated.Y, expected.Y - 4, expected.Y + 4);
    }

    [Fact]
    public async Task MarkedAbsentFramesAreNotRepairedDuringExport()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "absent-gap.mp4");
        var output = Path.Combine(_directory, "absent-gap-output.mp4");
        CreateVideo(video, missingFrom: 20, missingThrough: 39, markMissing: true);
        var frames = Enumerable.Range(0, 60).Select(i => new WatermarkFrame(Position(i), i >= 40 ? 88 : 94, i >= 40 ? 30 : 32,
            i is >= 20 and <= 39 ? WatermarkFrameState.Absent : WatermarkFrameState.Tracked)).ToArray();
        var times = Enumerable.Range(0, 60).Select(i => i / 20.0).ToArray();
        var track = new WatermarkTrack(frames, times).WithSourceIdentity(WatermarkSourceIdentity.Read(video));
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        Assert.True(await processor.DelogoTrackedAsync(video, output, track, cancellationToken: token).ConfigureAwait(true));

        using var original = new VideoCapture(video);
        using var rendered = new VideoCapture(output);
        foreach (var frame in new[] { 10, 25, 45 })
        {
            original.Set(VideoCaptureProperties.PosFrames, frame);
            rendered.Set(VideoCaptureProperties.PosFrames, frame);
            using var before = new Mat();
            using var after = new Mat();
            Assert.True(original.Read(before));
            Assert.True(rendered.Read(after));
            var p = Position(frame);
            using var beforeRegion = new Mat(before, new Rect(p.X + 5, p.Y + 6, 80, 22));
            using var afterRegion = new Mat(after, new Rect(p.X + 5, p.Y + 6, 80, 22));
            var difference = Cv2.Mean(beforeRegion).Val0 - Cv2.Mean(afterRegion).Val0;
            if (frame == 25) Assert.InRange(Math.Abs(difference), 0, 4);
            else Assert.True(difference > 8);
        }
    }

    [Fact]
    public async Task VariableFrameTimestampsStayAlignedWithTheTrackedPositions()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        var runner = new FfmpegProcessRunner();
        var version = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg, ["-version"], "probe"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        if (!version.Succeeded) Assert.Skip("FFmpeg is required for the moving watermark integration test.");
        Directory.CreateDirectory(_directory);
        var original = Path.Combine(_directory, "original.mp4");
        var variable = Path.Combine(_directory, "variable.mp4");
        var output = Path.Combine(_directory, "variable-output.mp4");
        CreateVideo(original);
        var conversion = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-i", original, "-vf", "setpts='PTS+gte(N,30)*0.2/TB'", "-fps_mode", "passthrough", variable], "vfr"),
            TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
        Assert.True(conversion.Succeeded, conversion.StandardError);
        using var capture = new VideoCapture(variable);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 30));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        var anchor = Position(30);
        var track = await FfmpegProcessor.TrackWatermarkAsync(variable, png, anchor.X, anchor.Y, 94, 32,
            TimeSpan.FromSeconds(1.7), cancellationToken: token).ConfigureAwait(true);
        Assert.Equal(Position(29), track.At(TimeSpan.FromSeconds(1.69)));
        Assert.Equal(Position(30), track.At(TimeSpan.FromSeconds(1.71)));
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        Assert.True(await processor.DelogoTrackedAsync(variable, output, track, cancellationToken: token).ConfigureAwait(true));
        var before = await FrameTimesAsync(runner, variable, token).ConfigureAwait(true);
        var after = await FrameTimesAsync(runner, output, token).ConfigureAwait(true);
        Assert.Equal(60, before.Length);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task AbsentIntervalsRemainAlignedAcrossVariableFrameTimestamps()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        await RequireFfmpegAsync(token).ConfigureAwait(true);
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "variable-gap-source.mp4");
        var video = Path.Combine(_directory, "variable-gap.mp4");
        var output = Path.Combine(_directory, "variable-gap-output.mp4");
        CreateVideo(source, missingFrom: 20, missingThrough: 39, markMissing: true);
        var runner = new FfmpegProcessRunner();
        var conversion = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-i", source, "-vf", "setpts='PTS+gte(N,30)*0.2/TB'", "-fps_mode", "passthrough", video], "vfr"),
            TimeSpan.FromMinutes(1), token).ConfigureAwait(true);
        Assert.True(conversion.Succeeded, conversion.StandardError);
        var times = (await FrameTimesAsync(runner, video, token).ConfigureAwait(true))
            .Select(value => double.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var frames = Enumerable.Range(0, 60).Select(i => new WatermarkFrame(Position(i), 94, 32,
            i is >= 20 and <= 39 ? WatermarkFrameState.Absent : WatermarkFrameState.Tracked)).ToArray();
        var track = new WatermarkTrack(frames, times).WithSourceIdentity(WatermarkSourceIdentity.Read(video));
        using var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance);
        Assert.True(await processor.DelogoTrackedAsync(video, output, track, cancellationToken: token).ConfigureAwait(true));
        Assert.Equal(await FrameTimesAsync(runner, video, token).ConfigureAwait(true),
            await FrameTimesAsync(runner, output, token).ConfigureAwait(true));

        using var original = new VideoCapture(video);
        using var rendered = new VideoCapture(output);
        for (var frame = 0; frame <= 40; frame++)
        {
            using var before = new Mat();
            using var after = new Mat();
            Assert.True(original.Read(before));
            Assert.True(rendered.Read(after));
            if (frame is not (19 or 20 or 29 or 30 or 39 or 40)) continue;
            var p = Position(frame);
            using var beforeRegion = new Mat(before, new Rect(p.X + 5, p.Y + 6, 80, 22));
            using var afterRegion = new Mat(after, new Rect(p.X + 5, p.Y + 6, 80, 22));
            var difference = Cv2.Mean(beforeRegion).Val0 - Cv2.Mean(afterRegion).Val0;
            if (frame is >= 20 and <= 39)
                Assert.True(Math.Abs(difference) <= 4, $"Frame {frame} changed by {difference:F2} in an absent interval.");
            else Assert.True(difference > 8, $"Frame {frame} was not repaired beside the absent interval.");
        }
    }

    [Fact]
    public async Task TrackingCanBeCanceledWhileFramesAreBeingAnalyzed()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows OpenCV runtime is required for this integration test.");
        var token = TestContext.Current.CancellationToken;
        var runner = new FfmpegProcessRunner();
        var version = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg, ["-version"], "probe"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        if (!version.Succeeded) Assert.Skip("FFmpeg is required for the moving watermark integration test.");
        Directory.CreateDirectory(_directory);
        var video = Path.Combine(_directory, "cancel.mp4");
        CreateVideo(video);
        using var capture = new VideoCapture(video);
        Assert.True(capture.Set(VideoCaptureProperties.PosFrames, 30));
        using var selected = new Mat();
        Assert.True(capture.Read(selected));
        Assert.True(Cv2.ImEncode(".png", selected, out var png));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var anchor = Position(30);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FfmpegProcessor.TrackWatermarkAsync(
            video, png, anchor.X, anchor.Y, 94, 32, TimeSpan.FromSeconds(1.5),
            _ => cancellation.Cancel(), cancellation.Token)).ConfigureAwait(true);
    }

    private static WatermarkPosition Position(int frame) => new((frame * 3) % 210, (frame * 2) % 110);

    private static async Task RequireFfmpegAsync(CancellationToken token)
    {
        var runner = new FfmpegProcessRunner();
        var version = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg, ["-version"], "probe"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        if (!version.Succeeded) Assert.Skip("FFmpeg is required for the moving watermark integration test.");
    }

    private static WatermarkPosition TransparentPosition(int frame) =>
        new((int)Math.Round(30 + (6.0 * frame / 12)), (int)Math.Round(648 - (8.0 * frame / 12)));

    private static void CreateTransparentVideo(string path, int? missingFrom = null)
    {
        using var writer = new VideoWriter(path, VideoWriter.FourCC('m', 'p', '4', 'v'), 12, new Size(1280, 720));
        Assert.True(writer.IsOpened());
        using var noise = new Mat(120, 360, MatType.CV_8UC3);
        var noiseBytes = new byte[120 * 360 * 3];
        uint seed = 7456;
        for (var i = 0; i < noiseBytes.Length; i += 3)
        {
            seed = unchecked((seed * 1664525) + 1013904223);
            var value = (byte)(30 + ((seed >> 24) % 170));
            noiseBytes[i] = noiseBytes[i + 1] = noiseBytes[i + 2] = value;
        }
        Marshal.Copy(noiseBytes, 0, noise.Data, noiseBytes.Length);
        for (var frame = 0; frame < 144; frame++)
        {
            using var image = new Mat(720, 1280, MatType.CV_8UC3, Scalar.All(70 + ((frame / 24) % 3 * 20)));
            if (frame < 48)
            {
                using var background = new Mat(image, new Rect(0, 600, 360, 120));
                noise.CopyTo(background);
            }
            else
            {
                var left = 400 + ((frame * 7) % 400);
                Cv2.Rectangle(image, new Rect(left, 300, 300, 300), new Scalar(85, 110, 130), -1);
            }
            if (missingFrom == null || frame < missingFrom)
            {
                var position = TransparentPosition(frame);
                using var region = new Mat(image, new Rect(position.X, position.Y, 300, 60));
                using var overlay = region.Clone();
                Cv2.PutText(overlay, "MARK 123", new Point(8, 45), HersheyFonts.HersheySimplex,
                    1.3, Scalar.All(0), 6, LineTypes.AntiAlias);
                Cv2.PutText(overlay, "MARK 123", new Point(8, 45), HersheyFonts.HersheySimplex,
                    1.3, Scalar.All(255), 2, LineTypes.AntiAlias);
                Cv2.AddWeighted(overlay, 0.45, region, 0.55, 0, region);
            }
            writer.Write(image);
        }
    }

    private static async Task<string> AudioHashAsync(FfmpegProcessRunner runner, string video, CancellationToken token)
    {
        var result = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffmpeg,
            ["-v", "error", "-i", video, "-map", "0:a:0", "-c", "copy", "-f", "hash", "-hash", "sha256", "-"], "audio-hash"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private static async Task<string[]> FrameTimesAsync(FfmpegProcessRunner runner, string video, CancellationToken token)
    {
        var result = await runner.RunAsync(new FfmpegCommand(FfmpegExecutableLocator.Ffprobe,
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "frame=best_effort_timestamp_time", "-of", "json", video], "frame-times"),
            TimeSpan.FromSeconds(10), token).ConfigureAwait(true);
        Assert.True(result.Succeeded, result.StandardError);
        using var document = JsonDocument.Parse(result.StandardOutput);
        return document.RootElement.GetProperty("frames").EnumerateArray()
            .Select(frame => frame.GetProperty("best_effort_timestamp_time").GetString()!).ToArray();
    }

    private static void CreatePersistentTextGapVideo(string path)
    {
        using var writer = new VideoWriter(path, VideoWriter.FourCC('m', 'p', '4', 'v'), 15, new Size(320, 180));
        Assert.True(writer.IsOpened());
        for (var i = 0; i < 120; i++)
        {
            using var image = new Mat(180, 320, MatType.CV_8UC3, Scalar.All(50));
            Cv2.PutText(image, "FAVELA", new Point(73, 86), HersheyFonts.HersheySimplex,
                0.65, Scalar.All(220), 2, LineTypes.AntiAlias);
            if (i is < 60 or >= 90)
            {
                using var overlay = image.Clone();
                Cv2.PutText(overlay, "TEST-42", new Point(74, 85), HersheyFonts.HersheySimplex,
                    0.7, Scalar.All(0), 4, LineTypes.AntiAlias);
                Cv2.PutText(overlay, "TEST-42", new Point(74, 85), HersheyFonts.HersheySimplex,
                    0.7, Scalar.All(255), 2, LineTypes.AntiAlias);
                Cv2.AddWeighted(overlay, 0.7, image, 0.3, 0, image);
            }
            writer.Write(image);
        }
    }

    private static void CreateVideo(string path, int? missingFrom = null, int? missingThrough = null,
        int frameCount = 60, bool markMissing = false)
    {
        using var writer = new VideoWriter(path, VideoWriter.FourCC('m', 'p', '4', 'v'), 20, new Size(320, 180));
        Assert.True(writer.IsOpened());
        for (var i = 0; i < frameCount; i++)
        {
            using var image = new Mat(180, 320, MatType.CV_8UC3, new Scalar(40, 60, 80));
            Cv2.Rectangle(image, new Rect((i * 7) % 260, 40, 35, 100), new Scalar(70, 100, 125), -1);
            var position = Position(i);
            if (missingFrom == null || i < missingFrom || i > missingThrough)
                Cv2.PutText(image, "WATER", new Point(position.X + 4, position.Y + 25), HersheyFonts.HersheySimplex,
                    0.7, Scalar.All(240), 2, LineTypes.AntiAlias);
            else if (markMissing)
                Cv2.PutText(image, "KEEP", new Point(position.X + 4, position.Y + 25), HersheyFonts.HersheySimplex,
                    0.7, Scalar.All(240), 2, LineTypes.AntiAlias);
            writer.Write(image);
        }
    }

    private static void CreateAudio(string path)
    {
        const int rate = 16000;
        const int samples = rate * 3;
        using var writer = new BinaryWriter(File.Create(path), Encoding.UTF8);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + (samples * 2));
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(samples * 2);
        for (var i = 0; i < samples; i++) writer.Write((short)(4000 * Math.Sin(2 * Math.PI * 440 * i / rate)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
