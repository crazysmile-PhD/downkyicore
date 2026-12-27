using System.Diagnostics;
using System.Net;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Services.Download;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.SystemBenchmarks;

internal static class AdaptiveTransferScenario
{
    private const int Split = 16;
    private const long MiB = 1024 * 1024;
    private static readonly (int Mbps, int SizeMiB)[] Profiles =
        [(10, 5), (100, 50), (1000, 500), (10000, 1024)];

    public static async Task<IReadOnlyList<SystemBenchmarkResult>> RunAsync(
        string dataRoot, int repetitions, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(dataRoot);
        var results = new List<SystemBenchmarkResult>();
        await MeasureAsync(dataRoot, 1000, 5 * MiB, 0, false, cancellationToken).ConfigureAwait(false);
        await MeasureAsync(dataRoot, 1000, 5 * MiB, 0, true, cancellationToken).ConfigureAwait(false);
        foreach (var (mbps, size) in Profiles)
        {
            for (var run = 1; run <= repetitions; run++)
            {
                var adaptiveFirst = run % 2 == 0;
                results.Add(await MeasureAsync(dataRoot, mbps, size * MiB, run, adaptiveFirst, cancellationToken)
                    .ConfigureAwait(false));
                results.Add(await MeasureAsync(dataRoot, mbps, size * MiB, run, !adaptiveFirst, cancellationToken)
                    .ConfigureAwait(false));
            }
        }

        return results;
    }

    private static async Task<SystemBenchmarkResult> MeasureAsync(
        string dataRoot, int mbps, long total, int run, bool adaptive, CancellationToken cancellationToken)
    {
        var link = new SimulatedLink(mbps);
        var audioBytes = total / 8;
        var videoBytes = total - audioBytes;
        var audio = new LoopbackRangeServer(audioBytes, link);
        await using var audioScope = audio.ConfigureAwait(false);
        var video = new LoopbackRangeServer(videoBytes, link);
        await using var videoScope = video.ConfigureAwait(false);
        var audioPath = Path.Combine(dataRoot, "audio.bin");
        var videoPath = Path.Combine(dataRoot, "video.bin");
        audio.Start();
        video.Start();
        var observed = new ReadActivity();
        var started = Stopwatch.GetTimestamp();
        var timer = Stopwatch.StartNew();
        var session = adaptive ? new AdaptiveDownloadSession(Split, TimeProvider.System, paired: true) : null;
        var audioTransfer = DownloadAsync(audio, audioPath, audioBytes, observed.Audio, observed, session, cancellationToken);
        if (!adaptive)
        {
            await audioTransfer.ConfigureAwait(false);
        }

        var videoTransfer = DownloadAsync(video, videoPath, videoBytes, observed.Video, observed, session, cancellationToken);
        await Task.WhenAll(audioTransfer, videoTransfer).ConfigureAwait(false);
        timer.Stop();

        var audioRanges = await audio.VerifyRangesAsync(audioPath, cancellationToken).ConfigureAwait(false);
        var videoRanges = await video.VerifyRangesAsync(videoPath, cancellationToken).ConfigureAwait(false);
        File.Delete(audioPath);
        File.Delete(videoPath);
        if (observed.Peak is < 2 or > Split || audioRanges.Length == 0 || videoRanges.Length == 0)
        {
            throw new InvalidOperationException($"Unexpected parallelism in simulated transfer: {observed.Peak} peak readers.");
        }
        if (run > 0 && (observed.OverlapMilliseconds > 0) != adaptive)
        {
            throw new InvalidOperationException(
                $"Unexpected audio/video overlap for adaptive={adaptive}: {observed.OverlapMilliseconds} ms.");
        }

        return new SystemBenchmarkResult(
            $"{(adaptive ? "adaptive" : "baseline")}_{mbps}mbps_run_{run}",
            $"audio_bytes={audioBytes}; video_bytes={videoBytes}; split={Split}; shared_cap_mbps={mbps}; header_delay_ms={SimulatedLink.HeaderLatency.TotalMilliseconds}",
            "built-in-loopback-range-http",
            Available: true,
            new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["elapsed_milliseconds"] = timer.Elapsed.TotalMilliseconds,
                ["megabits_per_second"] = total * 8 / 1_000_000d / timer.Elapsed.TotalSeconds,
                ["peak_readers"] = observed.Peak,
                ["body_overlap_milliseconds"] = observed.OverlapMilliseconds,
                ["last_body_milliseconds"] = Stopwatch.GetElapsedTime(started, Math.Max(observed.Audio.Last, observed.Video.Last)).TotalMilliseconds,
                ["audio_ranges"] = audioRanges.Length,
                ["video_ranges"] = videoRanges.Length,
                ["video_first_range_bytes"] = videoRanges[0],
                ["video_min_range_bytes"] = videoRanges.Min(),
                ["video_max_range_bytes"] = videoRanges.Max(),
                ["worker_target_changes"] = session?.WorkerChanges ?? 0,
                ["final_worker_target"] = session?.TargetWorkers ?? Split,
                ["segment_target_changes"] = session?.SegmentChanges ?? 0,
                ["final_segment_target_bytes"] = session?.SegmentBytes ?? BuiltinRangeDownloader.DefaultSegmentSize
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["elapsed_milliseconds"] = "ms",
                ["megabits_per_second"] = "Mbps",
                ["peak_readers"] = "readers",
                ["body_overlap_milliseconds"] = "ms",
                ["last_body_milliseconds"] = "ms",
                ["audio_ranges"] = "count",
                ["video_ranges"] = "count",
                ["video_first_range_bytes"] = "bytes",
                ["video_min_range_bytes"] = "bytes",
                ["video_max_range_bytes"] = "bytes",
                ["worker_target_changes"] = "count",
                ["final_worker_target"] = "workers",
                ["segment_target_changes"] = "count",
                ["final_segment_target_bytes"] = "bytes"
            },
            "Sequential fixed versus concurrent adaptive transfers. Includes new connections and probes. " +
            "Data range counts exclude probes. Body overlap measures the intersection of first-to-last read intervals. " +
            "Static segment target is the ceiling before per-file sizing. Coverage and content verified outside timing. " +
            "On Windows, adaptive downloads use ordinary files and fixed downloads request sparse files. " +
            "Shared rate is a ceiling. Host CPU, timers and storage may limit throughput.");
    }

    private static async Task DownloadAsync(
        LoopbackRangeServer source, string path, long length, TrackWindow track,
        ReadActivity observed, AdaptiveDownloadSession? session, CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = Split + 1,
            UseCookies = false,
            UseProxy = false
        };
        using var downloader = new BuiltinRangeDownloader(
            handler, source.Address, new DownloadRequestHeaders([], "DownKyi-SystemBenchmark", CarriesCredentials: false),
            Split, static (_, _) => { }, NullLogger.Instance, disposeHandler: false,
            networkReadStateChanged: observed.ReadChanged,
            networkBytesReceived: track.Receive,
            adaptiveSession: session);
        await downloader.DownloadAsync(path, length, cancellationToken).ConfigureAwait(false);
    }

    private sealed class ReadActivity
    {
        private readonly Lock _gate = new();
        private int _readers;
        public int Peak { get; private set; }
        public TrackWindow Audio { get; } = new();
        public TrackWindow Video { get; } = new();
        public double OverlapMilliseconds => Math.Max(0, Stopwatch.GetElapsedTime(
            Math.Max(Audio.First, Video.First), Math.Min(Audio.Last, Video.Last)).TotalMilliseconds);

        public void ReadChanged(bool waiting)
        {
            lock (_gate)
            {
                _readers += waiting ? 1 : -1;
                Peak = Math.Max(_readers, Peak);
            }
        }
    }

    private sealed class TrackWindow
    {
        private readonly Lock _gate = new();
        public long First { get; private set; } = long.MaxValue;
        public long Last { get; private set; }

        public void Receive(int bytes)
        {
            if (bytes == 0)
            {
                return;
            }

            lock (_gate)
            {
                Last = Stopwatch.GetTimestamp();
                First = Math.Min(First, Last);
            }
        }
    }
}
