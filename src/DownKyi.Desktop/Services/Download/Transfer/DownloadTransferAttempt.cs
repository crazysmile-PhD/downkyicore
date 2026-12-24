using System;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Domain.Downloads;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadTransferAttempt
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly DownloadTransferWatchdog _policy;
    private readonly Func<bool> _isLimited;
    private readonly ILogger _logger;
    private bool _revoked;
    private int _networkReaders;
    private long _networkBytes;
    private DownloadProgress? _progress;

    public DownloadTransferAttempt(
        TimeProvider clock,
        DownloadTransferWatchdog policy,
        Func<bool> isLimited,
        ILogger logger)
    {
        _clock = clock;
        _policy = policy;
        _isLimited = isLimited;
        _logger = logger;
    }

    public async Task<DownloadTransferResult> RunAsync(
        ITransferBackend backend,
        DownloadTransferRequest request,
        CancellationToken cancellationToken)
    {
        if (request.PauseSignal is { IsCompleted: true })
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DownloadTransferResult.Paused();
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var leasedRequest = request with
        {
            CancellationToken = lifetime.Token,
            PublishProgress = progress =>
            {
                lock (_gate)
                {
                    if (_revoked || lifetime.IsCancellationRequested)
                    {
                        return;
                    }

                    _progress = progress;
                    request.PublishProgress(progress);
                }
            },
            PersistProgressAsync = static (_, _) => Task.CompletedTask,
            NetworkReadStateChanged = waiting =>
            {
                lock (_gate)
                {
                    if (!_revoked)
                    {
                        _networkReaders += waiting ? 1 : -1;
                    }
                }
            },
            NetworkBytesReceived = count =>
            {
                lock (_gate)
                {
                    if (!_revoked && !lifetime.IsCancellationRequested)
                    {
                        _networkBytes += count;
                    }
                }
            }
        };
        Task<DownloadTransferResult>? worker = null;
        var observed = false;
        var persistProgress = false;
        try
        {
            DownloadTransferResult? interrupted;
            try
            {
                worker = backend.TransferAsync(leasedRequest);
                interrupted = await MonitorAsync(worker, request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _revoked = true;
                }

                await lifetime.CancelAsync().ConfigureAwait(false);
            }
            DownloadTransferResult? result = null;
            try
            {
                result = await worker.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested &&
                (interrupted != null || cancellationToken.IsCancellationRequested))
            {
                _logger.LogDebugMessage("Transfer attempt revocation acknowledged by worker.");
            }
            finally
            {
                observed = true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (request.IsPauseRequested())
            {
                return DownloadTransferResult.Paused();
            }

            request.EnsureActive();
            persistProgress = true;

            return interrupted ?? result ?? throw new InvalidOperationException(
                "The transfer attempt returned no result.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && request.IsPauseRequested())
        {
            return DownloadTransferResult.Paused();
        }
        finally
        {
            if (worker != null && !observed)
            {
                await DrainAsync(worker, lifetime.Token).ConfigureAwait(false);
            }

            if (_progress != null && !cancellationToken.IsCancellationRequested &&
                (persistProgress || request.IsPauseRequested()))
            {
                await request.PersistProgressAsync(_progress, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task DrainAsync(Task worker, CancellationToken revoked)
    {
        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (revoked.IsCancellationRequested)
        {
            _logger.LogDebugMessage("Transfer attempt drained after its owner exited.");
        }
    }

    private async Task<DownloadTransferResult?> MonitorAsync(
        Task worker, DownloadTransferRequest request, CancellationToken cancellationToken)
    {
        if (worker.IsCompleted) return null;

        var started = _clock.GetTimestamp();
        var windowStarted = started;
        var windowBytes = 0L;
        var slowWindows = 0;
        using var timer = new PeriodicTimer(_policy.PollInterval, _clock);
        while (!worker.IsCompleted)
        {
            var tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
            var completed = request.PauseSignal is { } pause
                ? await Task.WhenAny(worker, pause, tick).ConfigureAwait(false)
                : await Task.WhenAny(worker, tick).ConfigureAwait(false);
            if (completed != tick) break;

            cancellationToken.ThrowIfCancellationRequested();
            if (request.IsPauseRequested())
            {
                return DownloadTransferResult.Paused();
            }

            request.EnsureActive();
            var now = _clock.GetTimestamp();
            lock (_gate)
            {
                var elapsed = _clock.GetElapsedTime(windowStarted, now);
                if (_clock.GetElapsedTime(started, now) < _policy.StartupGrace || elapsed < _policy.Window)
                {
                    continue;
                }

                var rate = Math.Max(0, _networkBytes - windowBytes) / elapsed.TotalSeconds;
                slowWindows = _networkReaders > 0 && !_isLimited() && rate < _policy.MinimumBytesPerSecond
                    ? slowWindows + 1 : 0;
                windowBytes = _networkBytes;
                windowStarted = now;
                if (slowWindows >= _policy.SlowWindows)
                {
                    return DownloadTransferResult.Failed(
                        DownloadTransferFailureKind.SlowSource, "download.transfer.slow-source");
                }
            }
        }

        return request.PauseSignal is { IsCompleted: true } ? DownloadTransferResult.Paused() : null;
    }
}

internal sealed record DownloadTransferWatchdog(
    TimeSpan PollInterval,
    TimeSpan StartupGrace,
    TimeSpan Window,
    long MinimumBytesPerSecond,
    int SlowWindows)
{
    public static DownloadTransferWatchdog Default { get; } = new(
        TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(10), 16 * 1024, 2);
}
