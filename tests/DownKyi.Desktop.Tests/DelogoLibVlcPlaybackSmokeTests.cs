using System.Diagnostics;
using Avalonia.Headless;
using DownKyi.Views.Toolbox;

namespace DownKyi.Desktop.Tests;

public sealed class DelogoLibVlcPlaybackSmokeTests
{
    [AvaloniaFact]
    public async Task DecodesFrameThroughProductionPlaybackSession()
    {
        if (Environment.GetEnvironmentVariable("DOWNKYI_REQUIRE_LIBVLC_SMOKE") != "1")
            Assert.Skip("Set DOWNKYI_REQUIRE_LIBVLC_SMOKE=1 to run the native playback smoke test.");
        Assert.True(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(),
            "The native playback smoke test requires a supported desktop platform.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("downkyi-vlc-smoke-");
        try
        {
            const int width = 128;
            const int height = 72;
            const int frameCount = 75;
            var rgb = new byte[width * height * 3 * frameCount];
            for (var index = 0; index < rgb.Length; index += 3)
            {
                rgb[index] = 220;
                rgb[index + 1] = 30;
                rgb[index + 2] = 30;
            }

            var raw = Path.Combine(directory.FullName, "input.rgb");
            var video = Path.Combine(directory.FullName, "input.mp4");
            await File.WriteAllBytesAsync(raw, rgb, token).ConfigureAwait(true);
            await EncodeVideoAsync(raw, video, token).ConfigureAwait(true);

            var published = new TaskCompletionSource<(int Width, int Height, int Stride, bool HasColor)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frameCountPublished = 0;
            var waitingForResume = false;
            var session = await DelogoPlaybackSession.CreateAsync(video, width, height,
                (pixels, frameWidth, frameHeight, stride) =>
                {
                    frameCountPublished++;
                    if (waitingForResume) resumed.TrySetResult();
                    var hasColor = false;
                    for (var y = 0; y < frameHeight && !hasColor; y += 8)
                    {
                        for (var x = 0; x < frameWidth; x += 8)
                        {
                            var offset = (y * stride) + (x * 4);
                            if (pixels[offset] > 80 || pixels[offset + 1] > 80 || pixels[offset + 2] > 80)
                            {
                                hasColor = true;
                                break;
                            }
                        }
                    }
                    if (hasColor) published.TrySetResult((frameWidth, frameHeight, stride, true));
                }, token).ConfigureAwait(true);
            await using var lease = session.ConfigureAwait(true);
            Assert.True(session.Duration > 0);
            Assert.True(session.Play());
            await Task.Delay(250, token).ConfigureAwait(true);
            Assert.Equal(0, frameCountPublished);
            session.SetRendering(true);

            var frame = await published.Task.WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(true);
            Assert.Equal(width, frame.Width);
            Assert.Equal(height, frame.Height);
            Assert.True(frame.Stride >= width * 4);
            Assert.True(frame.HasColor, "The published frame did not contain the encoded color.");
            session.SetRendering(false);
            var beforePause = frameCountPublished;
            await Task.Delay(250, token).ConfigureAwait(true);
            Assert.Equal(beforePause, frameCountPublished);
            waitingForResume = true;
            session.SetRendering(true);
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(true);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static async Task EncodeVideoAsync(string raw, string video, CancellationToken token)
    {
        var configuredExecutable = Environment.GetEnvironmentVariable("DOWNKYI_FFMPEG_SMOKE_PATH");
        var executable = string.IsNullOrWhiteSpace(configuredExecutable) ? "ffmpeg" : configuredExecutable;
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
                 {
                     "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pixel_format", "rgb24",
                     "-video_size", "128x72", "-framerate", "15", "-i", raw, "-frames:v", "75",
                     "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", video
                 })
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        Assert.True(process.Start());
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                Trace.WriteLine("FFmpeg exited while cancellation was stopping it.");
            }
            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(true);
            await errors.ConfigureAwait(true);
            throw;
        }
        var errorOutput = await errors.ConfigureAwait(true);
        Assert.True(process.ExitCode == 0, errorOutput);
    }
}
