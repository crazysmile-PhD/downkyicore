using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace DownKyi.Infrastructure.FFmpeg;

internal sealed class WatermarkTemplateRecovery(Mat light, Mat dark, double velocityX, double velocityY) : IDisposable
{
    public Mat Light { get; } = light;
    public Mat Dark { get; } = dark;
    public double VelocityX { get; } = velocityX;
    public double VelocityY { get; } = velocityY;

    public static async Task<WatermarkTemplateRecovery?> TryCreateAsync(
        string video, TimeSpan anchorTime, int width, int height, Rect selection,
        Mat anchorLight, Mat anchorDark, Mat kernel, CancellationToken token)
    {
        if (width < 700 || selection.Width < 64 || selection.Height < 16) return null;

        var offsets = new[] { 4.0, 6.0, 8.0, 10.0 };
        var frames = await ReadSamplesAsync(video, anchorTime.TotalSeconds, offsets, width, height, token).ConfigureAwait(false);
        if (frames == null && anchorTime.TotalSeconds >= 10)
        {
            offsets = [-4, -6, -8, -10];
            frames = await ReadSamplesAsync(video, anchorTime.TotalSeconds, offsets, width, height, token).ConfigureAwait(false);
        }
        if (frames == null) return null;

        var samples = new FeatureSample[frames.Length];
        var coarse = new FeatureSample[frames.Length];
        var coarseWidth = width / 2;
        var coarseHeight = height / 2;
        for (var i = 0; i < frames.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            using var pixels = Mat.FromPixelData(height, width, MatType.CV_8UC1, frames[i]);
            using var light = new Mat();
            using var dark = new Mat();
            using var smallLight = new Mat();
            using var smallDark = new Mat();
            Cv2.MorphologyEx(pixels, light, MorphTypes.TopHat, kernel);
            Cv2.MorphologyEx(pixels, dark, MorphTypes.BlackHat, kernel);
            Cv2.Resize(light, smallLight, new Size(coarseWidth, coarseHeight), interpolation: InterpolationFlags.Area);
            Cv2.Resize(dark, smallDark, new Size(coarseWidth, coarseHeight), interpolation: InterpolationFlags.Area);
            samples[i] = new FeatureSample(CopyPixels(light), CopyPixels(dark));
            coarse[i] = new FeatureSample(CopyPixels(smallLight), CopyPixels(smallDark));
        }

        var coarseSelection = new Rect(selection.X / 2, selection.Y / 2,
            Math.Max(1, selection.Width / 2), Math.Max(1, selection.Height / 2));
        var candidates = new List<Velocity>();
        for (var x = -16; x <= 16; x++)
        {
            token.ThrowIfCancellationRequested();
            for (var y = -16; y <= 16; y++)
            {
                var vx = x / 2.0;
                var vy = y / 2.0;
                var score = Score(coarse, offsets, coarseWidth, coarseHeight, coarseSelection, vx, vy);
                if (score >= 0) candidates.Add(new Velocity(vx, vy, score));
            }
        }
        if (candidates.Count == 0) return null;
        var best = candidates.MaxBy(candidate => candidate.Score);
        var competitor = candidates.Where(candidate =>
                Math.Abs(candidate.X - best.X) > 1.5 || Math.Abs(candidate.Y - best.Y) > 1.5)
            .Select(candidate => candidate.Score).DefaultIfEmpty(-1).Max();
        if (best.Score < 0.40 || best.Score - competitor < 0.08) return null;

        var refined = new Velocity(best.X * 2, best.Y * 2, -1);
        for (var x = -10; x <= 10; x++)
        {
            token.ThrowIfCancellationRequested();
            for (var y = -10; y <= 10; y++)
            {
                var vx = best.X * 2 + (x / 5.0);
                var vy = best.Y * 2 + (y / 5.0);
                var score = Score(samples, offsets, width, height, selection, vx, vy);
                if (score > refined.Score) refined = new Velocity(vx, vy, score);
            }
        }
        if (refined.Score < 0.40) return null;

        var lightPixels = Median(samples, offsets, width, selection, refined.X, refined.Y, dark: false);
        var darkPixels = Median(samples, offsets, width, selection, refined.X, refined.Y, dark: true);
        using var lightView = Mat.FromPixelData(selection.Height, selection.Width, MatType.CV_8UC1, lightPixels);
        using var darkView = Mat.FromPixelData(selection.Height, selection.Width, MatType.CV_8UC1, darkPixels);
        using var correlation = new Mat();
        Cv2.MatchTemplate(anchorLight, lightView, correlation, TemplateMatchModes.CCoeffNormed);
        var lightScore = correlation.At<float>(0, 0);
        Cv2.MatchTemplate(anchorDark, darkView, correlation, TemplateMatchModes.CCoeffNormed);
        var darkScore = correlation.At<float>(0, 0);
        var anchorScore = (lightScore + darkScore) / 2;
        if (!float.IsFinite(lightScore) || !float.IsFinite(darkScore) ||
            lightScore < 0.12 || darkScore < 0.12 || anchorScore < 0.17 || anchorScore >= 0.55) return null;

        return new WatermarkTemplateRecovery(lightView.Clone(), darkView.Clone(), refined.X, refined.Y);
    }

    private static async Task<byte[][]?> ReadSamplesAsync(string video, double anchor, double[] offsets,
        int width, int height, CancellationToken token)
    {
        if (offsets.Any(offset => anchor + offset < 0)) return null;
        var tasks = offsets.Select(offset => ReadSampleAsync(video, anchor + offset, width, height, token));
        var frames = await Task.WhenAll(tasks).ConfigureAwait(false);
        return frames.Any(frame => frame == null) ? null : frames.Select(frame => frame!).ToArray();
    }

    private static async Task<byte[]?> ReadSampleAsync(string video, double time, int width, int height, CancellationToken token)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegExecutableLocator.Ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-ss", time.ToString("0.######", CultureInfo.InvariantCulture),
            "-i", video, "-map", "0:v:0", "-frames:v", "1", "-vf", $"scale={width}:{height}:flags=bilinear,format=gray",
            "-an", "-sn", "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1"
        }) info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) return null;
        }
        catch (Win32Exception e)
        {
            Trace.TraceWarning("Could not start watermark sample analysis: {0}", e.GetType().Name);
            return null;
        }
        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            var buffer = new byte[checked(width * height)];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await process.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            return process.ExitCode == 0 && count == buffer.Length ? buffer : null;
        }
        finally
        {
            MovingWatermarkTracker.StopProcess(process);
            await errorTask.ConfigureAwait(false);
        }
    }

    private static double Score(FeatureSample[] samples, double[] offsets, int width, int height, Rect area, double vx, double vy)
    {
        Span<int> xs = stackalloc int[4];
        Span<int> ys = stackalloc int[4];
        for (var i = 0; i < 4; i++)
        {
            xs[i] = (int)Math.Round(area.X + (vx * offsets[i]));
            ys[i] = (int)Math.Round(area.Y + (vy * offsets[i]));
            if (xs[i] < 0 || ys[i] < 0 || xs[i] + area.Width > width || ys[i] + area.Height > height) return -1;
        }
        var score = 0.0;
        Span<double> sum = stackalloc double[4];
        Span<double> square = stackalloc double[4];
        Span<double> cross = stackalloc double[6];
        for (var channel = 0; channel < 2; channel++)
        {
            sum.Clear();
            square.Clear();
            cross.Clear();
            for (var row = 0; row < area.Height; row++)
            {
                var p0 = (ys[0] + row) * width + xs[0];
                var p1 = (ys[1] + row) * width + xs[1];
                var p2 = (ys[2] + row) * width + xs[2];
                var p3 = (ys[3] + row) * width + xs[3];
                var a = channel == 0 ? samples[0].Light : samples[0].Dark;
                var b = channel == 0 ? samples[1].Light : samples[1].Dark;
                var c = channel == 0 ? samples[2].Light : samples[2].Dark;
                var d = channel == 0 ? samples[3].Light : samples[3].Dark;
                for (var column = 0; column < area.Width; column++)
                {
                    var v0 = (double)a[p0 + column]; var v1 = (double)b[p1 + column];
                    var v2 = (double)c[p2 + column]; var v3 = (double)d[p3 + column];
                    sum[0] += v0; sum[1] += v1; sum[2] += v2; sum[3] += v3;
                    square[0] += v0 * v0; square[1] += v1 * v1; square[2] += v2 * v2; square[3] += v3 * v3;
                    cross[0] += v0 * v1; cross[1] += v0 * v2; cross[2] += v0 * v3;
                    cross[3] += v1 * v2; cross[4] += v1 * v3; cross[5] += v2 * v3;
                }
            }
            var count = (double)area.Width * area.Height;
            var pair = 0;
            for (var i = 0; i < 4; i++)
                for (var j = i + 1; j < 4; j++)
                {
                    var varianceI = Math.Max(0, square[i] - ((sum[i] * sum[i]) / count));
                    var varianceJ = Math.Max(0, square[j] - ((sum[j] * sum[j]) / count));
                    var denominator = Math.Sqrt(varianceI * varianceJ);
                    score += denominator > 1 ? (cross[pair] - ((sum[i] * sum[j]) / count)) / denominator : 0;
                    pair++;
                }
        }
        return score / 12;
    }

    private static byte[] Median(FeatureSample[] samples, double[] offsets, int width, Rect area,
        double vx, double vy, bool dark)
    {
        var pixels = new byte[area.Width * area.Height];
        Span<int> xs = stackalloc int[4];
        Span<int> ys = stackalloc int[4];
        for (var i = 0; i < 4; i++)
        {
            xs[i] = (int)Math.Round(area.X + (vx * offsets[i]));
            ys[i] = (int)Math.Round(area.Y + (vy * offsets[i]));
        }
        Span<byte> values = stackalloc byte[4];
        for (var row = 0; row < area.Height; row++)
            for (var column = 0; column < area.Width; column++)
            {
                for (var i = 0; i < 4; i++)
                {
                    var source = dark ? samples[i].Dark : samples[i].Light;
                    values[i] = source[((ys[i] + row) * width) + xs[i] + column];
                }
                values.Sort();
                pixels[(row * area.Width) + column] = (byte)((values[1] + values[2]) / 2);
            }
        return pixels;
    }

    private static byte[] CopyPixels(Mat mat)
    {
        var result = new byte[checked(mat.Width * mat.Height)];
        Marshal.Copy(mat.Data, result, 0, result.Length);
        return result;
    }

    public void Dispose()
    {
        Light.Dispose();
        Dark.Dispose();
    }

    private sealed record FeatureSample(byte[] Light, byte[] Dark);
    private readonly record struct Velocity(double X, double Y, double Score);
}
