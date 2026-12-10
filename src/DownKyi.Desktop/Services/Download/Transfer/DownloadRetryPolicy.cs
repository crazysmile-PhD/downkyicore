using System;

namespace DownKyi.Services.Download;

internal enum DownloadRetryAction
{
    Stop,
    RetrySameAddress,
    TryNextAddress,
    RefreshPlayback
}

internal sealed record DownloadRetryDecision(
    DownloadRetryAction Action,
    TimeSpan Delay);

internal sealed class DownloadRetryPolicy
{
    public const int DefaultMaximumAttempts = 5;
    private static readonly TimeSpan MaximumServerDelay = TimeSpan.FromSeconds(30);
    private readonly TimeSpan _baseDelay;

    public DownloadRetryPolicy(
        int maximumAttempts = DefaultMaximumAttempts,
        TimeSpan? baseDelay = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumAttempts, 1);
        MaximumAttempts = maximumAttempts;
        _baseDelay = baseDelay ?? TimeSpan.FromMilliseconds(500);
    }

    public int MaximumAttempts { get; }

    public DownloadRetryDecision Decide(
        DownloadTransferResult result,
        int attemptsForAddress,
        bool hasNextAddress,
        bool canRefreshPlayback,
        bool resumeCleanupRetryGranted = false)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptsForAddress, 1);
        if (result.Outcome != DownloadTransferOutcome.Failed)
        {
            return Stop();
        }

        if (attemptsForAddress >= MaximumAttempts
            && (result.FailureKind is DownloadTransferFailureKind.TransientNetwork
                or DownloadTransferFailureKind.RateLimited
                or DownloadTransferFailureKind.ResumeRejected))
        {
            return hasNextAddress
                ? new DownloadRetryDecision(DownloadRetryAction.TryNextAddress, TimeSpan.Zero)
                : Stop();
        }

        return result.FailureKind switch
        {
            DownloadTransferFailureKind.TransientNetwork =>
                DecideTransient(attemptsForAddress, hasNextAddress),
            DownloadTransferFailureKind.RateLimited => new DownloadRetryDecision(
                DownloadRetryAction.RetrySameAddress,
                ClampServerDelay(result.RetryAfter ?? GetBackoff(attemptsForAddress))),
            DownloadTransferFailureKind.SourceMismatch when canRefreshPlayback =>
                new DownloadRetryDecision(DownloadRetryAction.RefreshPlayback, TimeSpan.Zero),
            DownloadTransferFailureKind.ExpiredAddress or DownloadTransferFailureKind.SlowSource or DownloadTransferFailureKind.SourceMismatch =>
                MoveOrRefresh(hasNextAddress, canRefreshPlayback),
            DownloadTransferFailureKind.ResumeRejected when !resumeCleanupRetryGranted =>
                new DownloadRetryDecision(DownloadRetryAction.RetrySameAddress, TimeSpan.Zero),
            DownloadTransferFailureKind.ResumeRejected or DownloadTransferFailureKind.InvalidMedia or DownloadTransferFailureKind.CandidateRejected => hasNextAddress
                ? new DownloadRetryDecision(DownloadRetryAction.TryNextAddress, TimeSpan.Zero)
                : Stop(),
            DownloadTransferFailureKind.None or
                DownloadTransferFailureKind.Disk or
                DownloadTransferFailureKind.Tls or
                DownloadTransferFailureKind.Permanent => Stop(),
            _ => Stop()
        };
    }

    internal TimeSpan GetBackoff(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var multiplier = Math.Pow(2, Math.Min(attempt - 1, 6));
        return TimeSpan.FromMilliseconds(_baseDelay.TotalMilliseconds * multiplier);
    }

    private DownloadRetryDecision DecideTransient(
        int attemptsForAddress,
        bool hasNextAddress)
    {
        if (attemptsForAddress < 2)
        {
            return new DownloadRetryDecision(
                DownloadRetryAction.RetrySameAddress,
                GetBackoff(attemptsForAddress));
        }

        return hasNextAddress
            ? new DownloadRetryDecision(DownloadRetryAction.TryNextAddress, TimeSpan.Zero)
            : Stop();
    }

    private static DownloadRetryDecision MoveOrRefresh(
        bool hasNextAddress,
        bool canRefreshPlayback)
    {
        if (hasNextAddress)
        {
            return new DownloadRetryDecision(
                DownloadRetryAction.TryNextAddress,
                TimeSpan.Zero);
        }

        return canRefreshPlayback
            ? new DownloadRetryDecision(
                DownloadRetryAction.RefreshPlayback,
                TimeSpan.Zero)
            : Stop();
    }

    private static DownloadRetryDecision Stop() =>
        new(DownloadRetryAction.Stop, TimeSpan.Zero);

    private static TimeSpan ClampServerDelay(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return delay > MaximumServerDelay ? MaximumServerDelay : delay;
    }
}
