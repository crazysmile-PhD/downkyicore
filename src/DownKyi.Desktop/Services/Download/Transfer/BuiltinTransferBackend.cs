using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Settings;
using DownKyi.Core.Utils;
using DownKyi.Domain.Downloads;
using DownKyi.Infrastructure.Bilibili;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;
using static DownKyi.Services.Download.DownloadDiagnosticLogger;

namespace DownKyi.Services.Download;

internal sealed partial class BuiltinTransferBackend : ITransferBackend, IDownloadSourceProbe
{
    private readonly IBilibiliCookieProvider _cookieProvider;
    private readonly ISettingsStore _settingsStore;
    private readonly DownloadDiagnosticLogger _diagnosticLogger;
    private readonly ILogger<BuiltinTransferBackend> _logger;
    private readonly DownloadBandwidthLimiter _bandwidthLimiter;
    private readonly Func<Uri?, IDownloadAddressResolver> _addressResolverFactory;
    private readonly TimeProvider _clock;

    public BuiltinTransferBackend(
        IBilibiliCookieProvider cookieProvider,
        ISettingsStore settingsStore,
        DownloadDiagnosticLogger diagnosticLogger,
        ILogger<BuiltinTransferBackend> logger,
        TimeProvider? clock = null)
        : this(
            cookieProvider,
            settingsStore,
            diagnosticLogger,
            logger,
            static proxyAddress => DownloadAddressResolver.Create(proxyAddress), clock)
    {
    }

    internal BuiltinTransferBackend(
        IBilibiliCookieProvider cookieProvider,
        ISettingsStore settingsStore,
        DownloadDiagnosticLogger diagnosticLogger,
        ILogger<BuiltinTransferBackend> logger,
        Func<Uri?, IDownloadAddressResolver> addressResolverFactory,
        TimeProvider? clock = null)
    {
        _cookieProvider = cookieProvider ?? throw new ArgumentNullException(nameof(cookieProvider));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _diagnosticLogger = diagnosticLogger ?? throw new ArgumentNullException(nameof(diagnosticLogger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _addressResolverFactory = addressResolverFactory
            ?? throw new ArgumentNullException(nameof(addressResolverFactory));
        _clock = clock ?? TimeProvider.System;
        _bandwidthLimiter = new DownloadBandwidthLimiter(
            () =>
            {
                var network = _settingsStore.Current.Network;
                return DownloadBandwidthLimits.FromKilobytesPerSecond(
                    network.MaxOverallDownloadLimit,
                    network.MaxDownloadLimit);
            },
            _clock);
    }

    public string Name => "built-in";

    public async Task<DownloadTransferResult> TransferAsync(DownloadTransferRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Urls.Count != 1)
        {
            return DownloadTransferResult.Failed(
                DownloadTransferFailureKind.Permanent,
                "download.transfer.single-address-required");
        }

        var network = _settingsStore.Current.Network;
        var adaptive = request.AdaptiveSession;
        if (adaptive != null) network = network with { Split = adaptive.MaximumWorkers };
        var targetFile = Path.Combine(request.Directory, request.FileName);
        var diagnosticContext = request.DiagnosticContext(request.Urls[0]);
        var progressUpdater = new DownloadProgressUiUpdater(
            _clock,
            DownloadProgressUiUpdater.DefaultMinimumInterval);
        var speedSampler = new BuiltinDownloadSpeedSampler(_clock);
        var progressSync = new Lock();
        long? lastSpeedLogTimestamp = null;

        void ReportProgress(long received, long total)
        {
            lock (progressSync)
            {
                var percentage = total <= 0 ? 0 : (double)received / total * 100;
                var speed = speedSampler.Sample(received);
                if (!progressUpdater.TryCreate(
                        percentage,
                        received,
                        total,
                        speed,
                        out var progress))
                {
                    return;
                }

                request.PublishProgress(progress);
                var now = _clock.GetTimestamp();
                if (lastSpeedLogTimestamp is not { } last ||
                    _clock.GetElapsedTime(last, now) >= DownloadDiagnosticLogger.SpeedLogInterval)
                {
                    lastSpeedLogTimestamp = now;
                    _diagnosticLogger.LogSpeed(Name, request.TaskId.Value, received, total, speed);
                }
            }
        }

        try
        {
            if (BuiltinRangeDownloader.TryGetCompletedTarget(
                    targetFile,
                    request.ExpectedBytes,
                    out var completedTarget))
            {
                ReportProgress(completedTarget.ReceivedBytes, completedTarget.TotalBytes);
                return DownloadTransferResult.Succeeded();
            }

            var proxyAddress = ResolveProxyAddress(network);
            using var resolver = _addressResolverFactory(proxyAddress)
                ?? throw new InvalidOperationException(
                    "The download address resolver factory returned no resolver.");
            var opening = await BuiltinRangeOpening.PrepareAsync(
                targetFile, request.Urls[0], request.ExpectedBytes, network.Split, request.CancellationToken,
                request.ResumeLengthHint, adaptive?.SegmentBytes)
                .ConfigureAwait(false);
            await using var openingLifetime = opening.ConfigureAwait(false);
            var resolution = await ResolveAddressAsync(
                resolver,
                request.Urls[0],
                network.UserAgent,
                "transfer",
                diagnosticContext,
                request.CancellationToken,
                opening.Range).ConfigureAwait(false);
            if (resolution is DownloadAddressFailure failure)
            {
                return DownloadTransferResult.Failed(
                    failure is DownloadAddressCandidateRejected ? DownloadTransferFailureKind.CandidateRejected : DownloadTransferFailureKind.TransientNetwork,
                    failure.ErrorCode) with
                {
                    Detail = failure is DownloadAddressTimedOut ? DictionaryResource.GetString("DownloadAddressTimeout",
                        "The source did not respond while resolving the download address.") : DescribeFailure(failure.Cause)
                };
            }

            var accepted = (DownloadAddressAccepted)resolution;
            var resolvedAddress = accepted.Address;
            var headers = accepted.Headers;
            using var handler = CreateHttpHandler(network, proxyAddress);
            var bandwidthLease = adaptive?.GetLease(_bandwidthLimiter) ?? _bandwidthLimiter.CreateTransferLease();
            var (mirrors, mirrorProbe) = ConfirmSources(request, resolvedAddress, bandwidthLease, opening);
            using var downloader = new BuiltinRangeDownloader(
                handler,
                resolvedAddress,
                headers,
                network.Split,
                ReportProgress,
                _logger,
                networkReadStateChanged: request.NetworkReadStateChanged,
                networkBytesReceived: request.NetworkBytesReceived,
                schedulingPolicy: request.RangeSchedulingPolicy ?? new BuiltinRangeSchedulingPolicy(_clock),
                disposeHandler: false,
                bandwidthLimiter: bandwidthLease,
                opening: opening,
                adaptiveSession: adaptive,
                mirrors: mirrors,
                mirrorProbe: mirrorProbe,
                planCreated: chunkCount => _diagnosticLogger.LogBuiltInTaskStart(
                    Name,
                    request.TaskId.Value,
                    request.Urls.Count,
                    chunkCount,
                    network.Split,
                    network));
            var result = await downloader.DownloadAsync(
                targetFile,
                request.ExpectedBytes,
                request.CancellationToken, diagnosticContext, accepted.RangeProbe).ConfigureAwait(false);
            var integrity = DownloadFileIntegrity.Check(targetFile, request.ExpectedBytes, result.ReceivedBytes, result.TotalBytes);
            return integrity.IsUsable ? DownloadTransferResult.Succeeded() :
                DownloadTransferResult.Failed(DownloadTransferFailureKind.InvalidMedia, "download.transfer.invalid-media") with { Detail = integrity.Reason };
        }
        catch (OperationCanceledException) when (!request.CancellationToken.IsCancellationRequested && request.IsPauseRequested())
        {
            return DownloadTransferResult.Paused();
        }
        catch (Exception exception) when (exception is IOException
            or HttpRequestException
            or InvalidOperationException
            or TimeoutException
            or UnauthorizedAccessException
            or AggregateException)
        {
            var rejection = FindException<BuiltinResumeRejectedException>(exception);
            var failure = ClassifyFailure(exception, reportedCanceled: false);
            if (failure.FailureKind is DownloadTransferFailureKind.TransientNetwork or DownloadTransferFailureKind.RateLimited)
                adaptive?.BackOff();
            _logger.LogWarningMessage(
                $"Built-in transfer failed; type={exception.GetType().Name}; {diagnosticContext}; reason={failure.Detail ?? failure.ErrorCode}" +
                (rejection == null ? "." : $"; {rejection.FormatDiagnostic()}"),
                rejection == null ? exception : null);
            return failure;
        }
    }

    private static (BuiltinRangeSource[]? Mirrors, DownloadRangeProbe? Probe) ConfirmSources(
        DownloadTransferRequest request, Uri resolved, DownloadBandwidthLimiter.TransferLease lease,
        BuiltinRangeOpening opening)
    {
        var samples = request.SourceSamples;
        if (samples.Count < 2 || samples[0].Source.Address != resolved ||
            request.AdaptiveSession is not { MaximumWorkers: > 1 } || lease.IsLimited || opening.Storage != null)
            return (null, null);
        return (samples.Skip(1).Select(static sample => sample.Source).ToArray(), samples[0].Probe);
    }

    private async Task<DownloadAddressResolution> ResolveAddressAsync(
        IDownloadAddressResolver resolver, string address, string userAgent, string phase, string diagnosticContext,
        CancellationToken cancellationToken, DownloadOpeningRange? opening = null)
    {
        var resolution = await resolver.ResolveAsync(address, userAgent, _cookieProvider.GetCookieHeader(),
            opening, cancellationToken).ConfigureAwait(false);
        if (resolution is DownloadAddressFailure failure)
        {
            _logger.LogWarningMessage(
                $"Download address resolution failed; phase={phase}; {diagnosticContext}; error={failure.ErrorCode}",
                failure.Cause);
        }

        return resolution;
    }

    internal static DownloadTransferResult ClassifyFailure(
        Exception? exception,
        bool reportedCanceled)
    {
        if (TlsFailureClassifier.TryClassify(exception, out var tlsErrorCode))
        {
            return DownloadTransferResult.Failed(
                DownloadTransferFailureKind.Tls,
                tlsErrorCode);
        }

        if (TlsFailureClassifier.IsSecureConnectionFailure(exception))
        {
            return DownloadTransferResult.Failed(
                DownloadTransferFailureKind.TransientNetwork,
                "download.transfer.network");
        }

        if (FindException<BuiltinResumeRejectedException>(exception) is { } rejection)
        {
            return DownloadTransferResult.Failed(
                rejection.Diagnostic.RequiresPlaybackRefresh ? DownloadTransferFailureKind.SourceMismatch : DownloadTransferFailureKind.ResumeRejected,
                "download.transfer.resume-rejected") with
            { Detail = rejection.Diagnostic.Describe(rejection.Message) };
        }

        if (FindException<BuiltinHttpStatusException>(exception) is { } statusException)
        {
            return ClassifyHttpStatus(statusException.StatusCode, statusException.RetryAfter) with { Detail = DescribeFailure(statusException) };
        }

        if (FindException<HttpRequestException>(exception) is { } httpException)
        {
            return ClassifyHttpStatus(httpException.StatusCode, retryAfter: null) with { Detail = DescribeFailure(httpException) };
        }

        if (FindException<TimeoutException>(exception) != null
            || FindException<OperationCanceledException>(exception) != null
            || reportedCanceled)
        {
            return DownloadTransferResult.Failed(
                DownloadTransferFailureKind.TransientNetwork,
                "download.transfer.timeout") with
            { Detail = DictionaryResource.GetString("DownloadTransferTimeout", "Timed out waiting for data from the source.") };
        }

        if (FindException<SocketException>(exception) != null || FindException<HttpIOException>(exception) != null)
        {
            return DownloadTransferResult.Failed(DownloadTransferFailureKind.TransientNetwork, "download.transfer.network")
                with
            { Detail = DescribeFailure(exception) };
        }

        if (FindException<UnauthorizedAccessException>(exception) != null
            || FindException<DirectoryNotFoundException>(exception) != null
            || FindException<DriveNotFoundException>(exception) != null
            || FindException<PathTooLongException>(exception) != null
            || FindException<IOException>(exception) != null)
        {
            return DownloadTransferResult.Failed(
                DownloadTransferFailureKind.Disk,
                "download.transfer.disk") with
            { Detail = DescribeFailure(exception) };
        }

        return DownloadTransferResult.Failed(
            exception == null
                ? DownloadTransferFailureKind.InvalidMedia
                : DownloadTransferFailureKind.Permanent,
            exception == null
                ? "download.transfer.invalid-media"
                : "download.transfer.permanent");
    }

    private static DownloadTransferResult ClassifyHttpStatus(
        HttpStatusCode? statusCode,
        TimeSpan? retryAfter)
    {
        return statusCode switch
        {
            HttpStatusCode.TooManyRequests => DownloadTransferResult.Failed(
                DownloadTransferFailureKind.RateLimited,
                "download.transfer.http-429",
                retryAfter),
            HttpStatusCode.Unauthorized => DownloadTransferResult.Failed(
                DownloadTransferFailureKind.Permanent,
                "download.transfer.http-401"),
            HttpStatusCode.Forbidden => DownloadTransferResult.Failed(
                DownloadTransferFailureKind.ExpiredAddress,
                "download.transfer.http-403"),
            HttpStatusCode.NotFound => DownloadTransferResult.Failed(
                DownloadTransferFailureKind.ExpiredAddress,
                "download.transfer.http-404"),
            HttpStatusCode.RequestTimeout => DownloadTransferResult.Failed(
                DownloadTransferFailureKind.TransientNetwork,
                "download.transfer.http-408"),
            >= HttpStatusCode.InternalServerError => DownloadTransferResult.Failed(
                DownloadTransferFailureKind.TransientNetwork,
                "download.transfer.http-server-error"),
            null => DownloadTransferResult.Failed(
                DownloadTransferFailureKind.TransientNetwork,
                "download.transfer.network"),
            _ => DownloadTransferResult.Failed(
                DownloadTransferFailureKind.Permanent,
                "download.transfer.http-client-error")
        };
    }

    private static SocketsHttpHandler CreateHttpHandler(
        NetworkApplicationSettings network,
        Uri? proxyAddress)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxConnectionsPerServer = checked(network.Split + 1),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseCookies = false,
            UseProxy = proxyAddress != null
        };
        if (proxyAddress != null)
        {
            handler.Proxy = new WebProxy(proxyAddress)
            {
                BypassProxyOnLocal = false
            };
        }

        return handler;
    }

    private static Uri? ResolveProxyAddress(NetworkApplicationSettings network)
    {
        if (network.IsHttpProxy != AllowStatus.Yes)
        {
            return null;
        }

        try
        {
            return new UriBuilder(
                Uri.UriSchemeHttp,
                network.HttpProxy,
                network.HttpProxyListenPort).Uri;
        }
        catch (UriFormatException exception)
        {
            throw new InvalidOperationException(
                "The built-in download proxy address is invalid.",
                exception);
        }
    }

    private sealed class BuiltinDownloadSpeedSampler(TimeProvider timeProvider)
    {
        private readonly TimeProvider _timeProvider = timeProvider;
        private readonly Lock _sync = new();
        private long _lastBytes;
        private DateTimeOffset? _lastSampleAt;
        private long _speed;

        public long Sample(long receivedBytes)
        {
            var now = _timeProvider.GetUtcNow();
            lock (_sync)
            {
                if (_lastSampleAt is not { } lastSampleAt)
                {
                    _lastSampleAt = now;
                    _lastBytes = receivedBytes;
                    return 0;
                }

                var elapsed = now - lastSampleAt;
                if (elapsed < TimeSpan.FromMilliseconds(100))
                {
                    return _speed;
                }

                var bytes = Math.Max(0, receivedBytes - _lastBytes);
                _speed = elapsed.TotalSeconds <= 0
                    ? 0
                    : checked((long)Math.Min(bytes / elapsed.TotalSeconds, long.MaxValue));
                _lastSampleAt = now;
                _lastBytes = receivedBytes;
                return _speed;
            }
        }
    }
}
