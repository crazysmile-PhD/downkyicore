using System.Diagnostics;
using System.Net;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Services.Download;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.SystemBenchmarks;

internal static class TransferThroughputScenario
{
    private static readonly int[] TaskCounts = [1, 4, 8];

    public static async Task<SystemBenchmarkResult> RunAsync(
        string dataRoot,
        long bytesPerTask,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(dataRoot);
        var server = new LoopbackRangeServer(bytesPerTask);
        server.Start();
        await using var serverScope = server.ConfigureAwait(false);
        var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
        var units = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var taskCount in TaskCounts)
        {
            var scenarioDirectory = Path.Combine(dataRoot, $"tasks-{taskCount}");
            Directory.CreateDirectory(scenarioDirectory);
            var stopwatch = Stopwatch.StartNew();
            var downloads = Enumerable.Range(0, taskCount)
                .Select(index => DownloadAsync(
                    server.Address,
                    Path.Combine(scenarioDirectory, $"payload-{index:D2}.bin"),
                    bytesPerTask,
                    cancellationToken))
                .ToArray();
            var peaks = await Task.WhenAll(downloads).ConfigureAwait(false);
            stopwatch.Stop();

            var totalBytes = checked(bytesPerTask * taskCount);
            foreach (var path in Directory.GetFiles(scenarioDirectory, "payload-*.bin"))
            {
                if (new FileInfo(path).Length != bytesPerTask)
                {
                    throw new InvalidOperationException("Loopback transfer produced an incomplete file.");
                }
            }

            var bytesPerSecond = totalBytes / stopwatch.Elapsed.TotalSeconds;
            var prefix = $"tasks_{taskCount}";
            metrics[$"{prefix}_min_peak_readers_per_task"] = peaks.Min();
            units[$"{prefix}_min_peak_readers_per_task"] = "readers";
            metrics[$"{prefix}_elapsed_milliseconds"] = stopwatch.Elapsed.TotalMilliseconds;
            metrics[$"{prefix}_megabytes_per_second"] = bytesPerSecond / 1_000_000d;
            metrics[$"{prefix}_megabits_per_second"] = bytesPerSecond * 8 / 1_000_000d;
            units[$"{prefix}_elapsed_milliseconds"] = "ms";
            units[$"{prefix}_megabytes_per_second"] = "MB/s";
            units[$"{prefix}_megabits_per_second"] = "Mbps";
        }

        return new SystemBenchmarkResult(
            "aggregate_transfer_throughput",
            $"bytes_per_task={bytesPerTask}; task_counts=1,4,8; split=8",
            "built-in-loopback-range-http",
            Available: true,
            metrics,
            units,
            "The source is an in-process loopback Range server, so this isolates the built-in downloader and local scheduler from Bilibili/CDN/network limits; results remain non-gating until runner variance is characterized.");
    }

    private static async Task<int> DownloadAsync(
        Uri source,
        string destination,
        long expectedBytes,
        CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 8,
            UseCookies = false,
            UseProxy = false
        };
        var gate = new Lock();
        var readers = 0;
        var peak = 0;
        var chunks = 0;
        using var downloader = new BuiltinRangeDownloader(
            handler,
            source,
            new DownloadRequestHeaders([], "DownKyi-SystemBenchmark", CarriesCredentials: false),
            parallelCount: 8,
            static (_, _) => { },
            NullLogger.Instance,
            disposeHandler: false,
            planCreated: count => chunks = count,
            networkReadStateChanged: waiting =>
            {
                lock (gate)
                {
                    readers += waiting ? 1 : -1;
                    peak = Math.Max(peak, readers);
                }
            });
        await downloader.DownloadAsync(destination, expectedBytes, cancellationToken)
            .ConfigureAwait(false);
        if (chunks < 2 || peak < 2 || peak > 8)
        {
            throw new InvalidOperationException($"Expected concurrent ranges, got {chunks} chunks, {peak} peak readers.");
        }

        return peak;
    }
}
