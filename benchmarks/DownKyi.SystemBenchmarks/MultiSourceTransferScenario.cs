using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Services.Download;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.SystemBenchmarks;

internal static class MultiSourceTransferScenario
{
    private const int Split = 16;
    private const int CdnMbps = 120;
    private const long MiB = 1024 * 1024;
    private static readonly (int Mbps, int SizeMiB)[] Profiles =
        [(10, 5), (100, 50), (1000, 120), (10000, 120)];

    public static async Task<IReadOnlyList<SystemBenchmarkResult>> RunAsync(
        string dataRoot, int repetitions, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(dataRoot);
        var path = Path.Combine(dataRoot, "video.bin");
        var results = new List<SystemBenchmarkResult>();
        await MeasureAsync(path, 1000, 5 * MiB, 0, false, false, cancellationToken).ConfigureAwait(false);
        await MeasureAsync(path, 1000, 5 * MiB, 0, false, true, cancellationToken).ConfigureAwait(false);
        foreach (var (mbps, size) in Profiles)
        {
            foreach (var shared in new[] { false, true })
            {
                for (var run = 1; run <= repetitions; run++)
                {
                    var multiFirst = run % 2 == 0;
                    results.Add(await MeasureAsync(path, mbps, size * MiB, run, shared, multiFirst, cancellationToken)
                        .ConfigureAwait(false));
                    results.Add(await MeasureAsync(path, mbps, size * MiB, run, shared, !multiFirst, cancellationToken)
                        .ConfigureAwait(false));
                }
            }
        }

        return results;
    }

    private static async Task<SystemBenchmarkResult> MeasureAsync(
        string path, int mbps, long total, int run, bool shared, bool multi, CancellationToken cancellationToken)
    {
        var clientLink = new SimulatedLink(mbps);
        var cdn = new SimulatedLink(CdnMbps, clientLink);
        var primary = new LoopbackRangeServer(total, cdn);
        await using var primaryScope = primary.ConfigureAwait(false);
        var second = new LoopbackRangeServer(total, shared ? cdn : new SimulatedLink(CdnMbps, clientLink));
        await using var secondScope = second.ConfigureAwait(false);
        var third = new LoopbackRangeServer(total, shared ? cdn : new SimulatedLink(CdnMbps, clientLink));
        await using var thirdScope = third.ConfigureAwait(false);
        LoopbackRangeServer[] servers = [primary, second, third];
        foreach (var server in servers) server.Start();

        var gate = new Lock();
        var readers = 0;
        var peak = 0;
        void ReadChanged(bool waiting)
        {
            lock (gate)
            {
                readers += waiting ? 1 : -1;
                peak = Math.Max(peak, readers);
            }
        }

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = Split + 1,
            UseCookies = false,
            UseProxy = false
        };
        var headers = new DownloadRequestHeaders([], "DownKyi-SystemBenchmark", CarriesCredentials: false);
        var session = new AdaptiveDownloadSession(Split, TimeProvider.System);
        var timer = Stopwatch.StartNew();
        using var downloader = new BuiltinRangeDownloader(
            handler, primary.Address, headers, Split, static (_, _) => { }, NullLogger.Instance,
            disposeHandler: false, networkReadStateChanged: ReadChanged, adaptiveSession: session,
            mirrorProbe: multi ? new DownloadRangeProbe(total, EntityTagHeaderValue.Parse(primary.StrongETag), null, null) : null,
            mirrors: multi ? [new BuiltinRangeSource(second.Address, headers), new BuiltinRangeSource(third.Address, headers)] : null);
        await downloader.DownloadAsync(path, total, cancellationToken).ConfigureAwait(false);
        timer.Stop();

        await primary.VerifyRangesAsync(path, cancellationToken, second, third).ConfigureAwait(false);
        File.Delete(path);
        var mode = multi ? "multi" : "single";
        var topology = shared ? "shared" : "independent";
        var name = $"{topology}_{mode}_{mbps}mbps_run_{run}";
        var cap = Math.Min(mbps, CdnMbps * (multi && !shared ? servers.Length : 1));
        var rate = total / 1_000_000d / timer.Elapsed.TotalSeconds;
        var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
        var units = new Dictionary<string, string>(StringComparer.Ordinal);
        void Record(string metric, double value, string unit)
        {
            metrics.Add(metric, value);
            units.Add(metric, unit);
        }

        Record("elapsed_milliseconds", timer.Elapsed.TotalMilliseconds, "ms");
        Record("megabytes_per_second", rate, "MB/s");
        Record("megabits_per_second", rate * 8, "Mbps");
        Record("nominal_cap_mbps", cap, "Mbps");
        Record("peak_readers", peak, "readers");
        Record("multi_source_active_at_end", downloader.MultiSourceActive ? 1 : 0, "boolean");
        Record("measured_primary_bytes_per_second", downloader.PrimaryBytesPerSecond, "B/s");
        Record("measured_trial_bytes_per_second", downloader.TrialBytesPerSecond, "B/s");
        Record("worker_target_changes", session.WorkerChanges, "count");
        Record("segment_target_changes", session.SegmentChanges, "count");
        Record("final_worker_target", session.TargetWorkers, "workers");
        Record("final_segment_target_bytes", session.SegmentBytes, "bytes");
        var events = new List<(long Time, int Source, int Delta)>();
        for (var i = 0; i < servers.Length; i++)
        {
            var ranges = servers[i].SnapshotRanges();
            Record($"cdn_{i + 1}_bytes", ranges.Sum(static range => range.Length), "bytes");
            Record($"cdn_{i + 1}_ranges", ranges.Length, "count");
            foreach (var range in ranges)
            {
                events.Add((range.First, i, 1));
                events.Add((range.Last, i, -1));
            }
        }

        var (peakSources, overlap) = MeasureOverlap(events, servers.Length);
        Record("peak_sources", peakSources, "sources");
        Record("three_source_overlap_milliseconds", overlap.TotalMilliseconds, "ms");
        if (peak is < 2 or > Split || rate * 8 > cap * 1.01 ||
            (!multi && peakSources != 1) ||
            (run > 0 && multi && !shared && cap == CdnMbps * servers.Length && overlap == TimeSpan.Zero))
        {
            throw new InvalidOperationException(
                $"Invalid {name} measurement: {peak} readers, {peakSources} active sources, {rate * 8} Mbps.");
        }

        return new SystemBenchmarkResult(
            name,
            $"video_bytes={total}; split={Split}; client_mbps={mbps}; {topology}_cdn_cap_mbps={CdnMbps}; header_delay_ms={SimulatedLink.HeaderLatency.TotalMilliseconds}",
            "built-in-loopback-range-http", Available: true, metrics, units,
            "Same adaptive downloader and file, with one or three available endpoints. Decimal MB/s. " +
            "Includes the primary Range probe and file finalization. Pre-resolved URLs, no discovery or mux. " +
            "Data range counts exclude probes. Overlap sums time with active ranges at all three servers, " +
            "from first through last body block per range. Exact coverage and content checked after timing.");
    }

    private static (int Peak, TimeSpan Overlap) MeasureOverlap(
        List<(long Time, int Source, int Delta)> events, int sourceCount)
    {
        var active = new int[sourceCount];
        var peak = 0;
        var overlap = 0L;
        var previous = 0L;
        foreach (var item in events.OrderBy(static item => item.Time))
        {
            if (item.Time > previous)
            {
                var count = active.Count(static ranges => ranges > 0);
                peak = Math.Max(peak, count);
                if (count == sourceCount) overlap += item.Time - previous;
            }

            active[item.Source] += item.Delta;
            previous = item.Time;
        }

        return (peak, Stopwatch.GetElapsedTime(0, overlap));
    }
}
