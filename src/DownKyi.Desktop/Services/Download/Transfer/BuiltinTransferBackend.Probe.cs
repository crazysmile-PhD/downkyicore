using System;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Infrastructure.Bilibili;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Utils;

namespace DownKyi.Services.Download;

internal sealed partial class BuiltinTransferBackend
{
    public async Task<DownloadSourceObservation> ProbeAsync(
        DownloadTransferRequest transfer, string address, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3), _clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var started = _clock.GetTimestamp();
        try
        {
            var network = _settingsStore.Current.Network;
            var proxy = ResolveProxyAddress(network);
            using var resolver = _addressResolverFactory(proxy);
            using var opening = new DownloadOpeningRange(0, 65535, 0, null);
            var resolution = await ResolveAddressAsync(resolver, address, network.UserAgent,
                "survey", transfer.DiagnosticContext(address), deadline.Token, opening).ConfigureAwait(false);
            if (resolution is not DownloadAddressAccepted accepted)
            {
                return new DownloadSourceUnavailable();
            }

            if (opening.Response is { } first)
                return await ReadSampleAsync(first, accepted, opening).ConfigureAwait(false);

            using var handler = CreateHttpHandler(network, proxy);
            using var http = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = accepted.Headers.CreateRequest(accepted.Address, 0, 65535);
            var response = await http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (opening.TryAccept(response))
                return await ReadSampleAsync(response, accepted, opening).ConfigureAwait(false);
            using (response)
                return await ReadSampleAsync(response, accepted, null).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable("timeout", exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or System.IO.IOException or TimeoutException)
        {
            return Unavailable("request-failed", exception);
        }

        async Task<DownloadSourceObservation> ReadSampleAsync(
            HttpResponseMessage response, DownloadAddressAccepted resolved, DownloadOpeningRange? verified)
        {
            var ranges = response.StatusCode == HttpStatusCode.PartialContent;
            if (!ranges && response.StatusCode != HttpStatusCode.OK)
            {
                return Unavailable($"unexpected-status; httpStatus={(int)response.StatusCode}");
            }

            var contentRange = response.Content.Headers.ContentRange;
            if (ranges && contentRange is not { From: 0, Length: > 0 })
            {
                return Unavailable($"invalid-content-range; httpStatus={(int)response.StatusCode}; " +
                    $"responseStart={contentRange?.From}; responseTotalBytes={contentRange?.Length}");
            }

            var buffer = new byte[65536];
            var bytes = 0;
            var source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using var sourceLifetime = source.ConfigureAwait(false);
            while (bytes < buffer.Length)
            {
                var read = await source.ReadAsync(buffer.AsMemory(bytes), deadline.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                bytes += read;
            }

            if (bytes == 0) return Unavailable($"empty-body; httpStatus={(int)response.StatusCode}");
            var elapsed = _clock.GetElapsedTime(started);
            DownloadSourceSample? sample = null;
            if (transfer.AdaptiveSession is { MaximumWorkers: > 1 } && verified != null &&
                bytes == verified.End + 1 &&
                (transfer.ExpectedBytes == 0 || transfer.ExpectedBytes == verified.TotalBytes) &&
                response.Headers.ETag is { IsWeak: false, Tag: not "*" } tag)
            {
                sample = new DownloadSourceSample(
                    new BuiltinRangeSource(resolved.Address, resolved.Headers),
                    new DownloadRangeProbe(verified.TotalBytes, tag, null, null),
                    Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, bytes))));
            }

            return new DownloadSourceReady(elapsed, bytes, ranges,
                BuiltinRangeResourceIdentity.Create(resolved.Address, response).HasContinuityValidator)
            {
                Sample = sample
            };
        }

        DownloadSourceUnavailable Unavailable(string reason, Exception? exception = null)
        {
            _logger.LogWarningMessage(
                $"Download source survey probe failed; {transfer.DiagnosticContext(address)}; reason={reason}",
                exception);
            return new DownloadSourceUnavailable();
        }
    }
}
