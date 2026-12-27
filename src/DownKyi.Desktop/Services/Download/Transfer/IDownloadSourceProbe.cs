using System;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Infrastructure.Downloads;

namespace DownKyi.Services.Download;

internal interface IDownloadSourceProbe
{
    Task<DownloadSourceObservation> ProbeAsync(DownloadTransferRequest transfer, string address, CancellationToken cancellationToken);
}

internal abstract record DownloadSourceObservation;

internal sealed record DownloadSourceReady(
    TimeSpan Elapsed, int Bytes, bool SupportsRanges, bool HasValidator) : DownloadSourceObservation
{
    public DownloadSourceSample? Sample { get; init; }
}

internal sealed class DownloadSourceSample(BuiltinRangeSource source, DownloadRangeProbe probe, string prefixHash)
{
    public BuiltinRangeSource Source { get; } = source;
    public DownloadRangeProbe Probe { get; } = probe;
    private string PrefixHash { get; } = prefixHash;

    public bool Matches(DownloadSourceSample other) =>
        Probe.TotalBytes == other.Probe.TotalBytes &&
        Probe.ETag is { IsWeak: false, Tag: not "*" } tag && tag.Equals(other.Probe.ETag) &&
        PrefixHash == other.PrefixHash;
}

internal sealed record DownloadSourceUnavailable : DownloadSourceObservation;
