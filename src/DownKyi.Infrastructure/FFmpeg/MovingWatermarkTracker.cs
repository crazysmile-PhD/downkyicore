using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using OpenCvSharp;

namespace DownKyi.Infrastructure.FFmpeg;

internal static class MovingWatermarkTracker
{
    public static async Task<WatermarkTrack> TrackAsync(
        string video, byte[] previewPng, int x, int y, int width, int height, TimeSpan previewTime,
        Action<int>? progress, CancellationToken cancellationToken)
    {
        try
        {
            var identity = ReadSourceIdentity(video);
            var track = await Task.Run(() => TrackCoreAsync(video, previewPng, x, y, width, height, previewTime, progress, false, null, null, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (ReadSourceIdentity(video) != identity)
                throw new WatermarkTrackingException("The video changed during tracking. Select it again.");
            return track.WithSourceIdentity(identity);
        }
        catch (OpenCVException e)
        {
            throw new WatermarkTrackingException("The video frame could not be analyzed.", e);
        }
    }

    public static async Task<WatermarkTrack> ResumeAsync(
        string video, byte[] previewPng, int x, int y, int width, int height, TimeSpan previewTime,
        WatermarkTrack prior, bool absentUntilSelection, Action<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prior);
        var window = prior.ResumeWindow(previewTime, absentUntilSelection);
        try
        {
            var identity = ReadSourceIdentity(video);
            if (!prior.MatchesSource(identity))
                throw new WatermarkTrackingException("The video changed since the previous tracking. Select it again.");
            var track = await Task.Run(() => TrackCoreAsync(video, previewPng, x, y, width, height, previewTime, progress,
                false, null, (prior, window.Start, window.End), cancellationToken), cancellationToken).ConfigureAwait(false);
            if (ReadSourceIdentity(video) != identity)
                throw new WatermarkTrackingException("The video changed during tracking. Select it again.");
            return track.WithSourceIdentity(identity);
        }
        catch (OpenCVException e)
        {
            throw new WatermarkTrackingException("The video frame could not be analyzed.", e);
        }
    }

    private static WatermarkSourceIdentity ReadSourceIdentity(string video)
    {
        try { return WatermarkSourceIdentity.Read(video); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new WatermarkTrackingException("The selected video is unavailable.", e);
        }
    }

    private static async Task<WatermarkTrack> TrackCoreAsync(
        string video, byte[] previewPng, int x, int y, int width, int height, TimeSpan previewTime,
        Action<int>? progress, bool precise, WatermarkTemplateRecovery? existingRecovery,
        (WatermarkTrack Prior, int Start, int End)? resume, CancellationToken cancellationToken)
    {
        using var preview = Cv2.ImDecode(previewPng, ImreadModes.Grayscale);
        ValidateSelection(preview, x, y, width, height);

        var scale = Math.Min(1, Math.Max(960.0 / Math.Max(preview.Width, preview.Height),
            24.0 / Math.Min(width, height)));
        var frameWidth = Math.Max(1, (int)Math.Round(preview.Width * scale));
        var frameHeight = Math.Max(1, (int)Math.Round(preview.Height * scale));
        var scaleX = (double)frameWidth / preview.Width;
        var scaleY = (double)frameHeight / preview.Height;
        var selection = new Rect(
            (int)Math.Round(x * scaleX), (int)Math.Round(y * scaleY),
            Math.Max(1, (int)Math.Round(width * scaleX)), Math.Max(1, (int)Math.Round(height * scaleY)));
        if (selection.Width < 8 || selection.Height < 8 ||
            selection.Right > frameWidth || selection.Bottom > frameHeight)
            throw new WatermarkTrackingException("The selected watermark is too small to track.");

        using var scaledPreview = new Mat();
        Cv2.Resize(preview, scaledPreview, new Size(frameWidth, frameHeight), interpolation: InterpolationFlags.Linear);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(11, 11));
        using var previewLight = new Mat();
        using var previewDark = new Mat();
        Cv2.MorphologyEx(scaledPreview, previewLight, MorphTypes.TopHat, kernel);
        Cv2.MorphologyEx(scaledPreview, previewDark, MorphTypes.BlackHat, kernel);
        using var lightTemplate = new Mat(previewLight, selection);
        using var darkTemplate = new Mat(previewDark, selection);
        Cv2.MeanStdDev(lightTemplate, out _, out var lightDeviation);
        Cv2.MeanStdDev(darkTemplate, out _, out var darkDeviation);
        if (lightDeviation.Val0 < 2 && darkDeviation.Val0 < 2)
            throw new WatermarkTrackingException("The selected watermark does not have enough visible detail to track.");

        var recovery = existingRecovery ?? await WatermarkTemplateRecovery.TryCreateAsync(video, previewTime, frameWidth, frameHeight,
            selection, lightTemplate, darkTemplate, kernel, cancellationToken).ConfigureAwait(false);
        using var ownedRecovery = existingRecovery == null ? recovery : null;
        var trackingLight = recovery?.Light ?? lightTemplate;
        var trackingDark = recovery?.Dark ?? darkTemplate;

        using var process = new Process { StartInfo = CreateAnalysisStartInfo(video, frameWidth, frameHeight, resume) };
        try
        {
            if (!process.Start()) throw new WatermarkTrackingException("Could not start video analysis.");
        }
        catch (Win32Exception)
        {
            throw new WatermarkTrackingException("Could not start video analysis.");
        }

        var timestamps = Channel.CreateUnbounded<double>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var timesTask = ReadFrameTimesAsync(process.StandardError, timestamps.Writer);
        try
        {
            var stride = !precise && frameWidth >= 700 ? 3 : 1;
            var analyzed = await AnalyzeFramesAsync(process.StandardOutput.BaseStream, timestamps.Reader, frameWidth,
                frameHeight, previewTime, stride, kernel, trackingLight, trackingDark,
                lightDeviation.Val0 >= 2, darkDeviation.Val0 >= 2, progress, cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var timestampCount = await timesTask.ConfigureAwait(false);
            if (process.ExitCode != 0 || analyzed.Times.Count == 0 || timestampCount != analyzed.Times.Count)
                throw new WatermarkTrackingException("Video analysis could not read every frame and timestamp.");

            WatermarkFrame[] frames;
            try
            {
                frames = FollowSampledTrajectory(analyzed, selection, frameWidth, frameHeight, width, height,
                    scaleX, scaleY, preview.Width - width, preview.Height - height, previewTime, recovery, cancellationToken);
            }
            catch (WatermarkTrackingException) when (stride > 1)
            {
                return await TrackCoreAsync(video, previewPng, x, y, width, height, previewTime, progress, true,
                    recovery, resume, cancellationToken).ConfigureAwait(false);
            }
            if (stride > 1 && (frames.Any(frame => frame.State == WatermarkFrameState.Uncertain) ||
                               HasRapidMovement(frames, analyzed.Candidates)))
                return await TrackCoreAsync(video, previewPng, x, y, width, height, previewTime, progress, true,
                    recovery, resume, cancellationToken).ConfigureAwait(false);
            var anchorIndex = WatermarkTrajectory.FindAnchor(analyzed.Times, previewTime.TotalSeconds);
            frames[anchorIndex] = frames[anchorIndex] with { Position = new WatermarkPosition(x, y) };
            if (resume is not { } selectedWindow) return new WatermarkTrack(frames, analyzed.Times);
            if (frames.Length != selectedWindow.End - selectedWindow.Start + 1)
                throw new WatermarkTrackingException("The resumed frame range does not match the video timestamps.");
            try { return selectedWindow.Prior.WithResumeWindow(selectedWindow.Start, frames, analyzed.Times); }
            catch (InvalidOperationException e) { throw new WatermarkTrackingException("The resumed frame timestamps do not match the video.", e); }
        }
        finally
        {
            StopProcess(process);
            await timesTask.ConfigureAwait(false);
        }
    }

    private static ProcessStartInfo CreateAnalysisStartInfo(string video, int frameWidth, int frameHeight,
        (WatermarkTrack Prior, int Start, int End)? resume)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegExecutableLocator.Ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-hide_banner", "-nostdin", "-loglevel", "info" }) startInfo.ArgumentList.Add(argument);
        if (resume is { } section)
        {
            var seek = Math.Max(0, section.Prior.FrameTime(section.Start) - 1);
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(seek.ToString("R", CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("-to");
            startInfo.ArgumentList.Add((section.Prior.FrameTime(section.End) + 2).ToString("R", CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("-copyts");
            startInfo.ArgumentList.Add("-start_at_zero");
        }
        foreach (var argument in new[] { "-i", video, "-map", "0:v:0" }) startInfo.ArgumentList.Add(argument);
        var filter = $"scale={frameWidth}:{frameHeight}:flags=bilinear,format=gray";
        if (resume is { } selected)
        {
            var from = Math.Max(0, selected.Prior.FrameTime(selected.Start) - 0.0000005).ToString("R", CultureInfo.InvariantCulture);
            var to = (selected.Prior.FrameTime(selected.End) + 0.0000005).ToString("R", CultureInfo.InvariantCulture);
            filter += $",select='between(t,{from},{to})'";
        }
        foreach (var argument in new[]
        {
            "-vf", filter + ",showinfo", "-fps_mode", "passthrough", "-an", "-sn", "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1"
        }) startInfo.ArgumentList.Add(argument);

        return startInfo;
    }

    private static async Task<FrameAnalysis> AnalyzeFramesAsync(Stream stream, ChannelReader<double> timestamps,
        int width, int height, TimeSpan previewTime, int stride, Mat kernel, Mat lightTemplate, Mat darkTemplate,
        bool useLight, bool useDark, Action<int>? progress, CancellationToken token)
    {
        var result = new FrameAnalysis();
        var buffer = new byte[checked(width * height)];
        var previousBuffer = new byte[buffer.Length];
        using var pixels = Mat.FromPixelData(height, width, MatType.CV_8UC1, buffer);
        using var previousPixels = Mat.FromPixelData(height, width, MatType.CV_8UC1, previousBuffer);
        using var features = new Mat();
        using var matches = new Mat();
        var anchorIncluded = false;
        while (await ReadFrameAsync(stream, buffer, token).ConfigureAwait(false))
        {
            var time = await ReadTimestampAsync(timestamps, token).ConfigureAwait(false);
            time = Math.Max(0, time);
            if (!double.IsFinite(time) || (result.Times.Count > 0 && time < result.Times[^1]))
                throw new WatermarkTrackingException("The video frame timestamps could not be aligned.");
            var index = result.Times.Count;
            result.Times.Add(time);
            var isAnchor = !anchorIncluded && time >= previewTime.TotalSeconds;
            if (index % stride == 0 || isAnchor)
                result.Candidates.Add(FindCandidates(pixels, features, matches, kernel, lightTemplate, darkTemplate, useLight, useDark));
            else
            {
                result.Candidates.Add(null);
                Buffer.BlockCopy(buffer, 0, previousBuffer, 0, buffer.Length);
            }
            if (isAnchor) anchorIncluded = true;
            if (result.Times.Count % 25 == 0) progress?.Invoke(result.Times.Count);
        }
        if (result.Candidates.Count > 0 && result.Candidates[^1] == null)
            result.Candidates[^1] = FindCandidates(previousPixels, features, matches, kernel, lightTemplate, darkTemplate, useLight, useDark);
        if (result.Times.Count % 25 != 0) progress?.Invoke(result.Times.Count);
        return result;
    }

    private static WatermarkCandidate[] FindCandidates(Mat pixels, Mat features, Mat matches, Mat kernel,
        Mat lightTemplate, Mat darkTemplate, bool useLight, bool useDark)
    {
        var candidates = new List<WatermarkCandidate>(8);
        if (useLight) AddCandidates(pixels, features, matches, kernel, lightTemplate, MorphTypes.TopHat, candidates);
        if (useDark) AddCandidates(pixels, features, matches, kernel, darkTemplate, MorphTypes.BlackHat, candidates);
        return candidates.ToArray();
    }

    private static WatermarkFrame[] FollowSampledTrajectory(FrameAnalysis analyzed, Rect selection,
        int frameWidth, int frameHeight, int width, int height, double scaleX, double scaleY, int maxX, int maxY,
        TimeSpan previewTime, WatermarkTemplateRecovery? recovery, CancellationToken token)
    {
        var indices = Enumerable.Range(0, analyzed.Times.Count).Where(i => analyzed.Candidates[i] != null).ToArray();
        var candidates = indices.Select(i => analyzed.Candidates[i]!).ToList();
        var times = indices.Select(i => analyzed.Times[i]).ToList();
        WatermarkPosition?[] sampled;
        try
        {
            sampled = FollowTrajectory(candidates, times, selection, frameWidth, frameHeight, scaleX, scaleY,
                maxX, maxY, previewTime, recovery, token);
        }
        catch (WatermarkTrackingException e) when (e.FrameNumber is int frame && frame > 0 && frame <= indices.Length)
        {
            throw new WatermarkTrackingException(e.Message, indices[e.FrameNumber!.Value - 1] + 1);
        }
        var positions = new WatermarkPosition?[analyzed.Times.Count];
        for (var sample = 0; sample < indices.Length - 1; sample++)
        {
            var start = indices[sample];
            var end = indices[sample + 1];
            var duration = analyzed.Times[end] - analyzed.Times[start];
            positions[start] = sampled[sample];
            for (var i = start + 1; i < end; i++)
            {
                if (sampled[sample] is not { } previous || sampled[sample + 1] is not { } next) continue;
                var fraction = duration > 0 ? (analyzed.Times[i] - analyzed.Times[start]) / duration : 0;
                positions[i] = new WatermarkPosition(
                    (int)Math.Round(previous.X + ((next.X - previous.X) * fraction)),
                    (int)Math.Round(previous.Y + ((next.Y - previous.Y) * fraction)));
            }
        }
        positions[^1] = sampled[^1];
        var frames = new WatermarkFrame[positions.Length];
        var fallback = new WatermarkPosition((int)Math.Round(selection.X / scaleX), (int)Math.Round(selection.Y / scaleY));
        for (var i = 0; i < positions.Length; i++)
        {
            if (positions[i] is { } position) fallback = position;
            frames[i] = new WatermarkFrame(fallback, width, height,
                positions[i].HasValue ? WatermarkFrameState.Tracked : WatermarkFrameState.Uncertain);
        }
        return frames;
    }

    private static bool HasRapidMovement(WatermarkFrame[] frames, List<WatermarkCandidate[]?> candidates)
    {
        var previous = frames[0].Position;
        for (var i = 1; i < frames.Length; i++)
        {
            if (candidates[i] == null) continue;
            if (Math.Abs(frames[i].Position.X - previous.X) > 8 || Math.Abs(frames[i].Position.Y - previous.Y) > 8) return true;
            previous = frames[i].Position;
        }
        return false;
    }

    private sealed class FrameAnalysis
    {
        public List<double> Times { get; } = [];
        public List<WatermarkCandidate[]?> Candidates { get; } = [];
    }

    private static WatermarkPosition?[] FollowTrajectory(List<WatermarkCandidate[]> candidates, List<double> times,
        Rect selection, int frameWidth, int frameHeight, double scaleX, double scaleY, int maxX, int maxY,
        TimeSpan previewTime, WatermarkTemplateRecovery? recovery, CancellationToken cancellationToken) =>
        WatermarkTrajectory.Follow(candidates, times, selection.X, selection.Y,
            frameWidth - selection.Width, frameHeight - selection.Height, scaleX, scaleY, maxX, maxY, previewTime,
            recovery?.VelocityX ?? 0, recovery?.VelocityY ?? 0, recovery == null ? 0.35 : 0.15,
            recovery == null, cancellationToken);

    private static void AddCandidates(Mat pixels, Mat features, Mat matches, Mat kernel, Mat template,
        MorphTypes mode, List<WatermarkCandidate> candidates)
    {
        Cv2.MorphologyEx(pixels, features, mode, kernel);
        Cv2.MatchTemplate(features, template, matches, TemplateMatchModes.CCoeffNormed);
        var radiusX = Math.Max(2, template.Width * 7 / 100);
        var radiusY = Math.Max(2, template.Height * 18 / 100);
        for (var i = 0; i < 4; i++)
        {
            Cv2.MinMaxLoc(matches, out _, out var score, out _, out var location);
            candidates.Add(new WatermarkCandidate(location.X, location.Y, score, mode == MorphTypes.BlackHat));
            var left = Math.Max(0, location.X - radiusX);
            var top = Math.Max(0, location.Y - radiusY);
            var right = Math.Min(matches.Width, location.X + radiusX + 1);
            var bottom = Math.Min(matches.Height, location.Y + radiusY + 1);
            using var suppressed = new Mat(matches, new Rect(left, top, right - left, bottom - top));
            suppressed.SetTo(Scalar.All(-1));
        }
    }

    private static void ValidateSelection(Mat preview, int x, int y, int width, int height)
    {
        if (preview.Empty() || x < 0 || y < 0 || width < 8 || height < 8 ||
            width > preview.Width || height > preview.Height || x > preview.Width - width || y > preview.Height - height)
            throw new WatermarkTrackingException("Select a complete watermark inside the video frame.");
    }

    internal static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException e) { Trace.TraceWarning("Could not stop video analysis: {0}", e.GetType().Name); }
        catch (Win32Exception e) { Trace.TraceWarning("Could not stop video analysis: {0}", e.GetType().Name); }
    }

    private static async Task<bool> ReadFrameAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (count != 0) throw new WatermarkTrackingException("Video analysis returned an incomplete frame.");
                return false;
            }
            count += read;
        }
        return true;
    }

    private static async Task<double> ReadTimestampAsync(ChannelReader<double> timestamps, CancellationToken token)
    {
        try
        {
            return await timestamps.ReadAsync(token).ConfigureAwait(false);
        }
        catch (ChannelClosedException e)
        {
            throw new WatermarkTrackingException("Video analysis could not read every frame and timestamp.", e);
        }
    }

    internal static async Task<int> ReadFrameTimesAsync(StreamReader reader, ChannelWriter<double> timestamps)
    {
        var count = 0;
        long timeBaseNumerator = 0;
        long timeBaseDenominator = 0;
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (!line.Contains("Parsed_showinfo", StringComparison.Ordinal)) continue;
                const string timeBaseMarker = "config in time_base:";
                var config = line.IndexOf(timeBaseMarker, StringComparison.Ordinal);
                if (config >= 0)
                {
                    timeBaseNumerator = timeBaseDenominator = 0;
                    var timeBase = line.AsSpan(config + timeBaseMarker.Length).TrimStart();
                    var comma = timeBase.IndexOf(',');
                    if (comma >= 0) timeBase = timeBase[..comma];
                    var slash = timeBase.IndexOf('/');
                    if (slash > 0 &&
                        long.TryParse(timeBase[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out var numerator) &&
                        long.TryParse(timeBase[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var denominator) &&
                        numerator > 0 && denominator > 0)
                    {
                        timeBaseNumerator = numerator;
                        timeBaseDenominator = denominator;
                    }
                    continue;
                }
                var start = line.IndexOf(" pts:", StringComparison.Ordinal);
                if (start < 0 || timeBaseDenominator == 0) continue;
                var value = line.AsSpan(start + " pts:".Length).TrimStart();
                var end = value.IndexOf(' ');
                if (long.TryParse(end < 0 ? value : value[..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pts))
                {
                    var time = ((double)pts * timeBaseNumerator) / timeBaseDenominator;
                    timestamps.TryWrite(time);
                    count++;
                }
            }
            return count;
        }
        finally
        {
            timestamps.TryComplete();
        }
    }
}
