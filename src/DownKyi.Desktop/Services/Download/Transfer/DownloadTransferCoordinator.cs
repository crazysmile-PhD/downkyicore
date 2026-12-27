using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadTransferCoordinator
{
    private readonly ITransferBackend _backend;
    private readonly DownloadRetryPolicy _retryPolicy;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DownloadTransferCoordinator> _logger;
    private readonly DownloadTransferWatchdog _watchdog;
    private readonly Func<bool> _isBandwidthLimited;

    public DownloadTransferCoordinator(
        ITransferBackend backend,
        DownloadRetryPolicy retryPolicy,
        TimeProvider timeProvider,
        ILogger<DownloadTransferCoordinator> logger,
        Func<bool>? isBandwidthLimited = null,
        DownloadTransferWatchdog? watchdog = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _retryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _isBandwidthLimited = isBandwidthLimited ?? (static () => false);
        _watchdog = watchdog ?? DownloadTransferWatchdog.Default;
    }

    public async Task<DownloadTransferResult> TransferAsync(
        DownloadTransferRequest request,
        CancellationToken cancellationToken,
        bool canRefreshPlayback = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pause = request.PauseSignal;
        if (pause is { IsCompleted: true })
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DownloadTransferResult.Paused();
        }

        var addresses = NormalizeAddresses(request.Urls);
        if (addresses.Length == 0)
        {
            return DownloadTransferResult.Failed(
                DownloadTransferFailureKind.Permanent,
                "download.transfer.no-address");
        }

        var target = Path.Combine(request.Directory, request.FileName);
        DownloadSourceSample[] samples = [];
        if (_backend is IDownloadSourceProbe probe && CanSurvey(addresses.Length, target))
        {
            var survey = await RankSourcesAsync(probe, request, addresses, cancellationToken).ConfigureAwait(true);
            if (survey.Paused)
            {
                return DownloadTransferResult.Paused();
            }
            samples = survey.Samples;
        }

        var addressIndex = 0;
        var rangeSchedulingPolicy = new BuiltinRangeSchedulingPolicy(_timeProvider);
        var attemptsForAddress = 0;
        var resumeCleanupRetryGrantedForAddress = false;
        _logger.LogInformationMessage(
            $"event=download.transfer.started; {request.DiagnosticContext(addresses[0])}; expectedBytes={request.ExpectedBytes}");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attemptsForAddress++;
            var currentAddress = addresses[addressIndex];
            var attemptRequest = request with
            {
                Urls = [currentAddress],
                SourceSamples = samples,
                CancellationToken = cancellationToken,
                RangeSchedulingPolicy = rangeSchedulingPolicy
            };
            samples = [];
            var lease = new DownloadTransferAttempt(_timeProvider, _watchdog, _isBandwidthLimited, _logger);
            var lastResult = await lease.RunAsync(_backend, attemptRequest, cancellationToken)
                .ConfigureAwait(true);
            if (lastResult.Outcome != DownloadTransferOutcome.Failed)
            {
                return lastResult;
            }

            var invalidLocalFile = lastResult.FailureKind is DownloadTransferFailureKind.InvalidMedia or DownloadTransferFailureKind.ResumeRejected;
            if (invalidLocalFile)
            {
                var cleanup = DownloadTransferFileCleanup.DeleteInvalidArtifacts(
                    Path.Combine(request.Directory, request.FileName),
                    request.StagingDirectory,
                    _logger);
                if (!cleanup.Succeeded)
                {
                    return DownloadTransferResult.Failed(
                        DownloadTransferFailureKind.Disk,
                        "download.transfer.cleanup-failed");
                }
            }

            var decision = _retryPolicy.Decide(lastResult, attemptsForAddress, addressIndex + 1 < addresses.Length,
                canRefreshPlayback, resumeCleanupRetryGrantedForAddress);
            if (lastResult.FailureKind == DownloadTransferFailureKind.ResumeRejected)
                resumeCleanupRetryGrantedForAddress = true;
            _logger.LogWarningMessage(FormatFailureDiagnostic(
                _backend.Name,
                attemptsForAddress,
                _retryPolicy.MaximumAttempts,
                lastResult.FailureKind,
                lastResult.ErrorCode,
                decision.Action,
                decision.Delay) +
                $"; {request.DiagnosticContext(currentAddress)}; reason={lastResult.Detail ?? lastResult.ErrorCode}");
            if (decision.Delay > TimeSpan.Zero)
            {
                using var delayLifetime = pause == null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay = Task.Delay(decision.Delay, _timeProvider, delayLifetime?.Token ?? cancellationToken);
                if (delayLifetime != null &&
                    await StopOnPauseAsync(delay, pause!, delayLifetime, cancellationToken).ConfigureAwait(true))
                {
                    return DownloadTransferResult.Paused();
                }
                await delay.ConfigureAwait(true);
            }

            switch (decision.Action)
            {
                case DownloadRetryAction.RetrySameAddress:
                    break;
                case DownloadRetryAction.TryNextAddress:
                    var nextAddressIndex = addressIndex + 1;
                    var sourceChangeFailure = await ClearArtifactsForSourceChangeAsync(
                        request,
                        deleteArtifacts: !invalidLocalFile,
                        cancellationToken: cancellationToken).ConfigureAwait(true);
                    if (sourceChangeFailure != null)
                    {
                        return sourceChangeFailure;
                    }

                    addressIndex = nextAddressIndex;
                    attemptsForAddress = 0;
                    resumeCleanupRetryGrantedForAddress = false;
                    break;
                default:
                    return lastResult with { RefreshPlayback = decision.Action == DownloadRetryAction.RefreshPlayback };
            }
        }
    }

    private bool CanSurvey(int addressCount, string target) =>
        addressCount > 1 && !_isBandwidthLimited() && !File.Exists(target) && !File.Exists($"{target}.download");

    private async Task<(bool Paused, DownloadSourceSample[] Samples)> RankSourcesAsync(
        IDownloadSourceProbe probe,
        DownloadTransferRequest request,
        string[] addresses,
        CancellationToken cancellationToken)
    {
        var pause = request.PauseSignal;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var available = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(string Address, DownloadSourceObservation Observation)> MeasureAsync(string address)
        {
            try
            {
                var result = await probe.ProbeAsync(request, address, lifetime.Token).ConfigureAwait(false);
                if (result is DownloadSourceReady { Bytes: > 0 } ready)
                    available.TrySetResult(ready.Sample != null);
                return (address, result);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return (address, new DownloadSourceUnavailable());
            }
        }

        var survey = Task.WhenAll(addresses.Take(3)
            .TakeWhile(_ => pause is not { IsCompleted: true }).Select(MeasureAsync));
        if (!survey.IsCompleted)
        {
            var first = await Task.WhenAny(survey, available.Task, pause ?? survey).ConfigureAwait(false);
            if (first == available.Task && !survey.IsCompleted && await available.Task.ConfigureAwait(false))
            {
                var grace = Task.Delay(TimeSpan.FromMilliseconds(200), _timeProvider, lifetime.Token);
                await Task.WhenAny(survey, grace, pause ?? survey).ConfigureAwait(false);
            }
            if (!survey.IsCompleted) await lifetime.CancelAsync().ConfigureAwait(false);
        }

        var surveyed = await survey.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (pause is { IsCompleted: true }) return (true, []);

        var ranked = surveyed
            .OrderByDescending(static source => source.Observation is DownloadSourceReady ready
                ? ready.Bytes / Math.Max(ready.Elapsed.TotalSeconds, 0.001) : 0)
            .ToArray();
        ranked.Select(static source => source.Address).ToArray().CopyTo(addresses, 0);
        _logger.LogInformationMessage($"Download source survey completed; candidates={surveyed.Length}; " +
            $"ready={surveyed.Count(static source => source.Observation is DownloadSourceReady)}.");
        if (ranked[0].Observation is not DownloadSourceReady { Sample: { } primary })
            return (false, []);

        var samples = ranked.Select(static candidate => (candidate.Observation as DownloadSourceReady)?.Sample)
            .OfType<DownloadSourceSample>()
            .Where(primary.Matches)
            .DistinctBy(static sample => sample.Source.Address.Authority, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (false, samples.Length > 1 ? samples : []);
    }

    private static async Task<bool> StopOnPauseAsync(
        Task operation, Task pause, CancellationTokenSource lifetime, CancellationToken cancellationToken)
    {
        if (await Task.WhenAny(operation, pause).ConfigureAwait(false) != pause) return false;

        // A canceled probe can still be disposing its response stream.
        try
        {
            await Task.WhenAll(lifetime.CancelAsync(), operation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    internal static string FormatFailureDiagnostic(
        string backend,
        int attempt,
        int maximumAttempts,
        DownloadTransferFailureKind failureKind,
        string errorCode,
        DownloadRetryAction nextAction,
        TimeSpan delay)
    {
        var delayMilliseconds = delay.Ticks / TimeSpan.TicksPerMillisecond;
        return FormattableString.Invariant(
            $"Download transfer attempt failed; backend={backend}; attempt={attempt}/{maximumAttempts}; failure={failureKind}; error={errorCode}; next={nextAction}; delayMilliseconds={delayMilliseconds}");
    }

    private async Task<DownloadTransferResult?> ClearArtifactsForSourceChangeAsync(
        DownloadTransferRequest request,
        bool deleteArtifacts,
        CancellationToken cancellationToken)
    {
        if (deleteArtifacts)
        {
            var cleanup = await DownloadTransferFileCleanup.DeleteInvalidArtifactsAsync(
                    Path.Combine(request.Directory, request.FileName),
                    request.StagingDirectory,
                    _logger,
                    _timeProvider,
                    cancellationToken).ConfigureAwait(true);
            if (!cleanup.Succeeded)
            {
                return DownloadTransferResult.Failed(
                    DownloadTransferFailureKind.Disk,
                    "download.transfer.source-change-cleanup");
            }
        }

        _logger.LogInformationMessage(
            $"Download transfer source changed; backend={_backend.Name}; partialState=cleared.");
        return null;
    }

    private static string[] NormalizeAddresses(IEnumerable<string> addresses)
    {
        return addresses
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }
}
