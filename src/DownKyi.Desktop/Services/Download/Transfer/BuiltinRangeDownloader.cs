using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Platform;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

// Adapted from BBDown's MIT-licensed range download pipeline.
// See THIRD-PARTY-NOTICES.md.
internal sealed class BuiltinRangeDownloader : IDisposable
{
    internal const long DefaultSegmentSize = 20L * 1024 * 1024;
    internal static readonly TimeSpan DefaultReadStallTimeout = TimeSpan.FromSeconds(60);

    private const int BufferSize = 256 * 1024;
    private readonly BuiltinRangeOpening? _opening;
    private readonly Uri _address;
    private readonly HttpMessageInvoker _http;
    private readonly DownloadRequestHeaders _headers;
    private readonly ILogger _logger;
    private readonly Action<int>? _planCreated;
    private readonly Action<bool>? _networkReadStateChanged;
    private readonly Action<int>? _networkBytesReceived;
    private readonly int _parallelCount;
    private readonly Action<long, long> _progress;
    private readonly TimeSpan _readStallTimeout;
    private readonly long _segmentSize;
    private readonly DownloadBandwidthLimiter.TransferLease? _bandwidthLimiter;
    private readonly BuiltinRangeSchedulingPolicy _schedulingPolicy;
    private readonly AdaptiveDownloadSession? _adaptive;
    private readonly IReadOnlyList<BuiltinRangeSource>? _mirrors;
    private readonly DownloadRangeProbe? _mirrorProbe;
    private AdaptiveSourcePool? _sources;
    internal bool MultiSourceActive => _sources?.MultiSourceActive == true;
    internal double PrimaryBytesPerSecond => _sources?.SingleRate ?? 0;
    internal double TrialBytesPerSecond => _sources?.TrialRate ?? 0;
    private TimeProvider Clock => _schedulingPolicy.Clock;
    private bool _disposed;

    public BuiltinRangeDownloader(
        HttpMessageHandler handler,
        Uri address,
        DownloadRequestHeaders headers,
        int parallelCount,
        Action<long, long> progress,
        ILogger logger,
        long segmentSize = DefaultSegmentSize,
        TimeSpan? readStallTimeout = null,
        bool disposeHandler = true,
        DownloadBandwidthLimiter.TransferLease? bandwidthLimiter = null,
        Action<int>? planCreated = null,
        Action<bool>? networkReadStateChanged = null,
        Action<int>? networkBytesReceived = null,
        BuiltinRangeSchedulingPolicy? schedulingPolicy = null,
        BuiltinRangeOpening? opening = null,
        AdaptiveDownloadSession? adaptiveSession = null,
        IReadOnlyList<BuiltinRangeSource>? mirrors = null,
        DownloadRangeProbe? mirrorProbe = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _opening = opening;
        _adaptive = adaptiveSession;
        _mirrors = mirrors;
        _mirrorProbe = mirrorProbe;
        _address = address ?? throw new ArgumentNullException(nameof(address));
        _headers = headers ?? throw new ArgumentNullException(nameof(headers));
        ArgumentOutOfRangeException.ThrowIfLessThan(parallelCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentSize, 1);
        _progress = progress ?? throw new ArgumentNullException(nameof(progress));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _planCreated = planCreated;
        _networkReadStateChanged = networkReadStateChanged;
        _networkBytesReceived = networkBytesReceived;
        _schedulingPolicy = schedulingPolicy ?? new BuiltinRangeSchedulingPolicy(TimeProvider.System);
        _parallelCount = parallelCount;
        _segmentSize = segmentSize;
        _bandwidthLimiter = bandwidthLimiter;
        _readStallTimeout = readStallTimeout ?? DefaultReadStallTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            _readStallTimeout,
            TimeSpan.Zero);

        _http = new HttpMessageInvoker(handler, disposeHandler);
    }

    public async Task<BuiltinRangeDownloadResult> DownloadAsync(
        string targetFile,
        long expectedBytes,
        CancellationToken cancellationToken,
        string? diagnosticContext = null,
        DownloadRangeProbe? addressProbe = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFile);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedBytes);
        cancellationToken.ThrowIfCancellationRequested();

        if (_opening == null && TryRecoverCompletedTarget(targetFile, expectedBytes) is { } recovered)
        {
            return recovered;
        }

        var sequentialExpectedBytes = expectedBytes;
        try
        {
            var probe = await GetProbeAsync(addressProbe, expectedBytes, cancellationToken).ConfigureAwait(false);
            sequentialExpectedBytes = probe.TotalBytes;
            return await DownloadCoreAsync(
                targetFile,
                probe,
                cancellationToken).ConfigureAwait(false);
        }
        catch (BuiltinRangeProtocolException exception) when (!File.Exists(targetFile))
        {
            _logger.LogWarningMessage(
                $"Built-in range transfer was rejected by the media server; " +
                $"fallback=sequential; {(diagnosticContext == null ? string.Empty : diagnosticContext + "; ")}{exception.FormatDiagnostic()}");
            if (_opening != null) await _opening.DisposeAsync().ConfigureAwait(false);
            if (_adaptive != null) await _adaptive.EnterSequentialAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await DownloadSequentialAsync(
                    targetFile,
                    sequentialExpectedBytes,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _adaptive?.Release(null);
            }
        }
    }

    private async ValueTask<BuiltinRangeProbe> GetProbeAsync(
        DownloadRangeProbe? addressProbe, long expectedBytes, CancellationToken token)
    {
        if (addressProbe != null && (expectedBytes == 0 || addressProbe.TotalBytes == expectedBytes))
        {
            return new BuiltinRangeProbe(addressProbe.TotalBytes, true, BuiltinRangeResourceIdentity.Create(
                _address, addressProbe.ETag, addressProbe.LastModified, addressProbe.Date));
        }

        if (_opening?.Range is { } range && (expectedBytes == 0 || range.TotalBytes == expectedBytes) &&
            (range.Validator == null || _opening.Checkpoint?.Identity?.AddressHash == BuiltinRangeResourceIdentity.HashAddress(_address)))
        {
            if (!range.Attempted)
            {
                using var request = range.CreateRequest(_address, _headers);
                var response = await SendWithStallTimeoutAsync(request, token).ConfigureAwait(false);
                if (!range.TryAccept(response)) response.Dispose();
            }

            if (range.Response is { } first)
            {
                return new BuiltinRangeProbe(range.TotalBytes, true, BuiltinRangeResourceIdentity.Create(_address, first));
            }
        }

        return await ProbeAsync(expectedBytes, token).ConfigureAwait(false);
    }

    internal static FileStream OpenStorage(string partialFile, bool resume)
    {
        if (resume && (File.GetAttributes(partialFile) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("The built-in partial file cannot be a redirected file.");
        }

        if (!resume && Path.GetDirectoryName(partialFile) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }

        return new FileStream(
            partialFile,
            resume ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
    }

    private AdaptiveSourcePool? CreateSourcePool(BuiltinRangeProbe probe)
    {
        if (_adaptive is not { MaximumWorkers: > 1 } || _parallelCount == 1 || _bandwidthLimiter?.IsLimited == true ||
            _mirrors is not { Count: > 0 } || !probe.SupportsRanges ||
            probe.ResourceIdentity.StrongETag is not { Length: > 0 } tag || tag == "*") return null;
        if (_mirrorProbe == null || _mirrorProbe.TotalBytes != probe.TotalBytes ||
            _mirrorProbe.ETag is not { IsWeak: false } surveyed || surveyed.Tag != tag) return null;
        return new AdaptiveSourcePool(Clock, _mirrors);
    }

    private async Task<BuiltinRangeDownloadResult> DownloadCoreAsync(
        string targetFile,
        BuiltinRangeProbe probe,
        CancellationToken cancellationToken)
    {
        var recovered = TryRecoverCompletedTarget(targetFile, probe.TotalBytes);
        if (recovered != null)
        {
            return recovered;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var partialFile = $"{targetFile}.download";
        var resume = _opening?.Storage != null || File.Exists(partialFile);
        _sources = resume ? null : CreateSourcePool(probe);
        var storage = _opening?.Storage ?? OpenStorage(partialFile, resume);
        await using var storageLifetime = storage.ConfigureAwait(false);
        var sparse = resume
            ? (File.GetAttributes(storage.SafeFileHandle) & FileAttributes.SparseFile) != 0
            : _adaptive == null && WindowsSparseFile.TrySet(storage.SafeFileHandle, enabled: true);
        var state = resume
            ? await LoadResumeStateAsync(storage, probe.TotalBytes, probe.SupportsRanges, probe.ResourceIdentity, cancellationToken)
                .ConfigureAwait(false)
            : CreateFreshState(storage, probe);
        _planCreated?.Invoke(state.Chunks.Length);
        var receivedBytes = state.Chunks.Sum(static chunk => chunk.Position);
        _logger.LogInformationMessage(
            $"Built-in range plan; ranges={probe.SupportsRanges}; " +
            $"validator={probe.ResourceIdentity.HasContinuityValidator}; " +
            $"adaptive={_adaptive != null}; " +
            $"workers={Math.Min(_adaptive?.TargetWorkers ?? _parallelCount, state.Chunks.Count(static chunk => !chunk.IsComplete))}; " +
            $"retainedBytes={receivedBytes}.");
        _progress(receivedBytes, probe.TotalBytes);

        try
        {
            receivedBytes = await DownloadPendingChunksAsync(
                storage,
                state,
                probe.SupportsRanges,
                receivedBytes,
                cancellationToken).ConfigureAwait(false);

            if (state.Chunks.Any(static chunk => !chunk.IsComplete))
            {
                throw new HttpIOException(
                    HttpRequestError.ResponseEnded,
                    "The range queue ended before every segment completed.");
            }

            await storage.FlushAsync(cancellationToken).ConfigureAwait(false);
            storage.SetLength(probe.TotalBytes);
        }
        catch
        {
            try
            {
                await BuiltinRangeCheckpoint.WriteAsync(storage, state, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception checkpointException) when (checkpointException is IOException
                or UnauthorizedAccessException)
            {
                _logger.LogWarningMessage(
                    $"Built-in range checkpoint failed while preserving the primary transfer failure; type={checkpointException.GetType().Name}.",
                    checkpointException);
            }

            throw;
        }

        if (sparse) WindowsSparseFile.TrySet(storage.SafeFileHandle, enabled: false);
        await storage.DisposeAsync().ConfigureAwait(false);
        File.Move(partialFile, targetFile, overwrite: false);
        _progress(probe.TotalBytes, probe.TotalBytes);
        return new BuiltinRangeDownloadResult(receivedBytes, probe.TotalBytes);
    }

    private async Task<BuiltinRangeDownloadResult> DownloadSequentialAsync(
        string targetFile,
        long expectedBytes,
        CancellationToken cancellationToken)
    {
        var temporaryFile = $"{targetFile}.sequential.download";
        try
        {
            File.Delete(temporaryFile);
            using var request = CreateRequest(rangeStart: null, rangeEnd: null);
            using var response = await SendWithStallTimeoutAsync(request, cancellationToken)
                .ConfigureAwait(false);
            ThrowForHttpFailure(response);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new BuiltinRangeProtocolException(
                    "The media server did not return a complete sequential response.",
                    BuiltinResumeRejectionDiagnostic.FromResponse(
                        BuiltinResumeValidation.SequentialStatusInvalid, response));
            }

            var totalBytes = response.Content.Headers.ContentLength ?? expectedBytes;
            if (totalBytes <= 0)
            {
                throw new HttpIOException(
                    HttpRequestError.InvalidResponse,
                    "The media response did not declare its total length.");
            }

            if (expectedBytes > 0 && expectedBytes != totalBytes)
            {
                throw new BuiltinResumeRejectedException(
                    "The media length changed before the sequential transfer started.",
                    BuiltinResumeRejectionDiagnostic.FromResponse(
                        BuiltinResumeValidation.SequentialLengthMismatch, response,
                        expectedBytes: expectedBytes) with
                    { ActualBytes = totalBytes });
            }

            var directory = Path.GetDirectoryName(temporaryFile);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _planCreated?.Invoke(1);
            _progress(0, totalBytes);
            var source = await response.Content
                .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var sourceLifetime = source.ConfigureAwait(false);
            var storage = new FileStream(
                temporaryFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var storageLifetime = storage.ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            long receivedBytes = 0;
            try
            {
                while (receivedBytes < totalBytes)
                {
                    var read = await ReadWithBandwidthLimitAsync(
                        source,
                        buffer.AsMemory(
                            0,
                            (int)Math.Min(buffer.Length, totalBytes - receivedBytes)),
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new HttpIOException(
                            HttpRequestError.ResponseEnded,
                            "The sequential media response ended before the expected length.");
                    }

                    await storage.WriteAsync(
                        buffer.AsMemory(0, read),
                        cancellationToken).ConfigureAwait(false);
                    receivedBytes += read;
                    _adaptive?.RecordBytes(read);
                    _progress(receivedBytes, totalBytes);
                }

                if (await ReadWithBandwidthLimitAsync(
                        source,
                        buffer.AsMemory(0, 1),
                        cancellationToken).ConfigureAwait(false) != 0)
                {
                    throw new BuiltinResumeRejectedException(
                        "The sequential media response exceeded the expected length.",
                        BuiltinResumeRejectionDiagnostic.FromResponse(
                            BuiltinResumeValidation.SequentialBodyTooLong, response,
                            expectedBytes: totalBytes) with
                        { ActualBytes = receivedBytes + 1 });
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            await storage.FlushAsync(cancellationToken).ConfigureAwait(false);
            await storage.DisposeAsync().ConfigureAwait(false);
            File.Move(temporaryFile, targetFile, overwrite: false);
            try
            {
                File.Delete($"{targetFile}.download");
            }
            catch (Exception cleanupException) when (cleanupException is IOException
                or UnauthorizedAccessException)
            {
                _logger.LogWarningMessage(
                    $"Built-in range checkpoint cleanup failed after the sequential transfer committed; type={cleanupException.GetType().Name}.",
                    cleanupException);
            }

            return new BuiltinRangeDownloadResult(receivedBytes, totalBytes);
        }
        catch
        {
            try
            {
                File.Delete(temporaryFile);
            }
            catch (Exception cleanupException) when (cleanupException is IOException
                or UnauthorizedAccessException)
            {
                _logger.LogWarningMessage(
                    $"Built-in sequential temporary cleanup failed while preserving the primary transfer failure; type={cleanupException.GetType().Name}.",
                    cleanupException);
            }

            throw;
        }
    }

    internal static IReadOnlyList<BuiltinRangeChunk> CreateChunks(
        long totalBytes,
        long segmentSize = DefaultSegmentSize,
        long? openingEnd = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(totalBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentSize, 1);
        var chunks = new List<BuiltinRangeChunk>();
        if (openingEnd.HasValue) chunks.Add(new BuiltinRangeChunk(0, openingEnd.Value, 0));
        for (var start = (openingEnd ?? -1) + 1; start < totalBytes; start = checked(start + segmentSize))
        {
            var end = Math.Min(totalBytes - 1, checked(start + segmentSize - 1));
            chunks.Add(new BuiltinRangeChunk(start, end, position: 0));
        }

        return chunks;
    }

    private async Task<BuiltinRangeProbe> ProbeAsync(
        long expectedBytes,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(rangeStart: 0, rangeEnd: 0);
        using var response = await SendWithStallTimeoutAsync(request, cancellationToken)
            .ConfigureAwait(false);
        ThrowForHttpFailure(response);

        long totalBytes;
        bool supportsRanges;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (DownloadRangeProbe.ReadLength(response.Content.Headers.ContentRange) is not { } length)
            {
                throw new BuiltinRangeProtocolException(
                    "The range probe returned an invalid Content-Range header.",
                    BuiltinResumeRejectionDiagnostic.FromResponse(
                        BuiltinResumeValidation.ProbeContentRangeInvalid, response, 0, 0,
                        expectedBytes));
            }

            totalBytes = length;
            supportsRanges = true;
        }
        else if (response.StatusCode == HttpStatusCode.OK)
        {
            totalBytes = response.Content.Headers.ContentLength ?? expectedBytes;
            supportsRanges = false;
        }
        else
        {
            throw new BuiltinHttpStatusException(response.StatusCode, retryAfter: null);
        }

        if (totalBytes <= 0)
        {
            throw new HttpIOException(
                HttpRequestError.InvalidResponse,
                "The media response did not declare its total length.");
        }

        if (expectedBytes > 0 && expectedBytes != totalBytes)
        {
            throw new BuiltinResumeRejectedException(
                "The media length changed before the transfer started.",
                BuiltinResumeRejectionDiagnostic.FromResponse(
                    BuiltinResumeValidation.ProbeLengthMismatch, response, 0, 0,
                    expectedBytes) with
                { ActualBytes = totalBytes });
        }

        return new BuiltinRangeProbe(
            totalBytes,
            supportsRanges,
            BuiltinRangeResourceIdentity.Create(_address, response));
    }

    private async Task<BuiltinRangeResumeState> LoadResumeStateAsync(
        FileStream stream,
        long totalBytes,
        bool supportsRanges,
        BuiltinRangeResourceIdentity resourceIdentity,
        CancellationToken cancellationToken)
    {
        var (chunks, persistedIdentity) = _opening?.Checkpoint is { } saved && saved.Chunks[^1].End == totalBytes - 1
            ? saved
            : await BuiltinRangeCheckpoint.ReadAsync(stream, totalBytes, cancellationToken).ConfigureAwait(false);

        var hasResumedBytes = chunks.Any(static chunk => chunk.Position > 0);
        if (!supportsRanges && (hasResumedBytes || chunks.Length != 1))
        {
            throw new BuiltinResumeRejectedException(
                "The server no longer supports resuming the partial media file.",
                new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.ResumeRangesUnsupported)
                {
                    ExpectedBytes = totalBytes,
                    RetainedBytes = chunks.Sum(static chunk => chunk.Position),
                    ChunkCount = chunks.Length
                });
        }

        if (hasResumedBytes)
        {
            var continuity = persistedIdentity?.CompareContinuity(resourceIdentity)
                ?? BuiltinRangeContinuity.Unavailable;
            switch (continuity)
            {
                case BuiltinRangeContinuity.Match:
                    break;
                case BuiltinRangeContinuity.Mismatch:
                    throw new BuiltinResumeRejectedException(
                        "The built-in resume metadata does not match the media file.",
                        new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.ResumeIdentityMismatch)
                        {
                            RetainedBytes = chunks.Sum(static chunk => chunk.Position)
                        }.WithIdentity(persistedIdentity, resourceIdentity));
                case BuiltinRangeContinuity.Unavailable:
                    resourceIdentity = await VerifyRetainedRangesAsync(
                        stream,
                        chunks,
                        totalBytes,
                        persistedIdentity,
                        resourceIdentity,
                        cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new UnreachableException();
            }
        }

        if (_adaptive != null && !resourceIdentity.HasContinuityValidator &&
            chunks.Count(static chunk => !chunk.IsComplete) > 1)
        {
            throw new BuiltinRangeProtocolException(
                "Cannot fill scattered ranges without a stable media version.",
                new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.ChunkIdentityUnconfirmed));
        }

        if (supportsRanges && resourceIdentity.HasContinuityValidator && _adaptive == null &&
            chunks.Any(static chunk => !chunk.IsComplete && chunk.End - chunk.Start - chunk.Position + 1 > DefaultSegmentSize))
        {
            chunks = chunks.SelectMany(SplitAdaptiveRemainder).ToArray();
        }

        return new BuiltinRangeResumeState(
            totalBytes,
            chunks,
            resourceIdentity);
    }

    private static IEnumerable<BuiltinRangeChunk> SplitAdaptiveRemainder(BuiltinRangeChunk chunk)
    {
        var start = chunk.Start + chunk.Position;
        if (chunk.End - start + 1 <= DefaultSegmentSize)
        {
            yield return chunk;
            yield break;
        }

        if (chunk.Position > 0)
            yield return new BuiltinRangeChunk(chunk.Start, start - 1, chunk.Position);
        while (start <= chunk.End)
        {
            var end = start + Math.Min(DefaultSegmentSize, chunk.End - start + 1) - 1;
            yield return new BuiltinRangeChunk(start, end, 0);
            start = end + 1;
        }
    }

    private BuiltinRangeResumeState CreateFreshState(FileStream storage, BuiltinRangeProbe probe)
    {
        var totalBytes = probe.TotalBytes;
        var chunks = probe.SupportsRanges && probe.ResourceIdentity.HasContinuityValidator
            ? CreateChunks(totalBytes, CalculateAdaptiveSegmentSize(totalBytes, _parallelCount, _segmentSize),
                _opening?.Range is { Start: 0, Response: not null } first ? first.End : null).ToArray()
            : [new BuiltinRangeChunk(0, totalBytes - 1, position: 0)];
        storage.SetLength(totalBytes);
        return new BuiltinRangeResumeState(totalBytes, chunks, probe.ResourceIdentity);
    }

    internal static long CalculateAdaptiveSegmentSize(
        long totalBytes,
        int parallelCount,
        long segmentSize) =>
        Math.Min(segmentSize, Math.Max(1, ((totalBytes - 1) / parallelCount) + 1));

    private async Task<BuiltinRangeResourceIdentity> VerifyRetainedRangesAsync(
        FileStream partialFile,
        BuiltinRangeChunk[] chunks,
        long totalBytes,
        BuiltinRangeResourceIdentity? persistedIdentity,
        BuiltinRangeResourceIdentity resourceIdentity,
        CancellationToken cancellationToken)
    {
        var verifiedIdentity = resourceIdentity;
        foreach (var resumeChunk in chunks
                     .Where(static chunk => chunk.Position > 0)
                     .OrderBy(static chunk => chunk.Start))
        {
            verifiedIdentity = await VerifyRetainedChunkAsync(
                partialFile,
                resumeChunk,
                totalBytes,
                persistedIdentity,
                verifiedIdentity,
                cancellationToken).ConfigureAwait(false);
        }

        return verifiedIdentity;
    }

    private async Task<BuiltinRangeResourceIdentity> VerifyRetainedChunkAsync(
        FileStream partialFile,
        BuiltinRangeChunk resumeChunk,
        long totalBytes,
        BuiltinRangeResourceIdentity? persistedIdentity,
        BuiltinRangeResourceIdentity resourceIdentity,
        CancellationToken cancellationToken)
    {
        var retainedStart = resumeChunk.Start;
        var retainedEnd = checked(retainedStart + resumeChunk.Position - 1);
        using var request = CreateRequest(retainedStart, retainedEnd);
        using var response = await SendWithStallTimeoutAsync(request, cancellationToken)
            .ConfigureAwait(false);
        ValidateChunkResponse(
            response,
            retainedStart,
            retainedEnd,
            totalBytes,
            supportsRanges: true,
            resourceIdentity);
        var retainedIdentity = BuiltinRangeResourceIdentity.Create(_address, response);
        if (persistedIdentity?.CompareContinuity(retainedIdentity)
            == BuiltinRangeContinuity.Mismatch)
        {
            throw new BuiltinResumeRejectedException(
                "The persisted resource identity changed before retained-range verification.",
                BuiltinResumeRejectionDiagnostic.FromResponse(
                    BuiltinResumeValidation.RetainedIdentityMismatch, response,
                    retainedStart, retainedEnd, totalBytes, persistedIdentity, retainedIdentity));
        }

        var source = await response.Content
            .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var sourceLifetime = source.ConfigureAwait(false);
        var localBytes = ArrayPool<byte>.Shared.Rent(BufferSize);
        var remoteBytes = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var remaining = resumeChunk.Position;
            var fileOffset = retainedStart;
            while (remaining > 0)
            {
                var blockLength = checked((int)Math.Min(BufferSize, remaining));
                var localOffset = 0;
                while (localOffset < blockLength)
                {
                    var read = await RandomAccess.ReadAsync(
                        partialFile.SafeFileHandle,
                        localBytes.AsMemory(localOffset, blockLength - localOffset),
                        checked(fileOffset + localOffset),
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new EndOfStreamException(
                            "The local partial media ended before verification completed.");
                    }

                    localOffset += read;
                }

                var remoteOffset = 0;
                while (remoteOffset < blockLength)
                {
                    var read = await ReadWithBandwidthLimitAsync(
                        source,
                        remoteBytes.AsMemory(remoteOffset, blockLength - remoteOffset),
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new HttpIOException(
                            HttpRequestError.ResponseEnded,
                            "The media retained-range response ended before verification completed.");
                    }

                    remoteOffset += read;
                }

                if (!localBytes.AsSpan(0, blockLength)
                        .SequenceEqual(remoteBytes.AsSpan(0, blockLength)))
                {
                    throw new BuiltinResumeRejectedException(
                        "The persisted partial media does not match the current resource.",
                        BuiltinResumeRejectionDiagnostic.FromResponse(
                            BuiltinResumeValidation.RetainedBytesMismatch, response,
                            retainedStart, retainedEnd, totalBytes) with
                        {
                            RetainedBytes = resumeChunk.Position,
                            MismatchBlockStart = fileOffset,
                            ComparedBytes = blockLength
                        });
                }

                fileOffset = checked(fileOffset + blockLength);
                remaining -= blockLength;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(localBytes);
            ArrayPool<byte>.Shared.Return(remoteBytes);
        }

        return resourceIdentity with
        {
            StrongETag = retainedIdentity.StrongETag ?? resourceIdentity.StrongETag,
            LastModified = retainedIdentity.LastModified ?? resourceIdentity.LastModified
        };
    }

    private async Task<long> DownloadPendingChunksAsync(
        FileStream storage,
        BuiltinRangeResumeState state,
        bool supportsRanges,
        long initialReceivedBytes,
        CancellationToken cancellationToken)
    {
        var pending = state.Chunks.Where(static chunk => !chunk.IsComplete).ToArray();
        if (pending.Length == 0)
        {
            return initialReceivedBytes;
        }

        var queue = new ConcurrentQueue<BuiltinRangeChunk>(pending);
        var canSplit = supportsRanges && state.ResourceIdentity.HasContinuityValidator;
        var adaptiveQueue = _adaptive == null ? null : state.EnableAdaptiveRanges(
            canSplit, _opening?.Range is { Response: not null } first ? first.End : null, _sources);

        ValueTask<BuiltinRangeChunk?> NextAsync(CancellationToken token) =>
            adaptiveQueue != null ? _adaptive!.TakeAsync(adaptiveQueue, token) :
            ValueTask.FromResult(queue.TryDequeue(out var item) ? item : null);

        var workersCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        ExceptionDispatchInfo? firstFailure = null;
        var receivedBytes = initialReceivedBytes;
        _schedulingPolicy.InitializeBudget(state.TotalBytes - initialReceivedBytes);
        var workerCount = adaptiveQueue != null && canSplit ? _parallelCount : Math.Min(_parallelCount, queue.Count);
        var workers = Enumerable.Range(0, workerCount)
            .Select(async _ =>
            {
                while (await NextAsync(workersCancellation.Token).ConfigureAwait(false) is { } chunk)
                {
                    try
                    {
                        await DownloadChunkAsync(
                            storage,
                            state,
                            chunk,
                            supportsRanges,
                            bytesReceived =>
                            {
                                var total = Interlocked.Add(ref receivedBytes, bytesReceived);
                                _adaptive?.RecordBytes(bytesReceived);
                                _progress(total, state.TotalBytes);
                            },
                            workersCancellation.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        Interlocked.CompareExchange(
                            ref firstFailure,
                            ExceptionDispatchInfo.Capture(exception),
                            null);
                        await workersCancellation.CancelAsync().ConfigureAwait(false);
                        throw;
                    }
                    finally
                    {
                        chunk.Assignment?.Finish();
                        chunk.Assignment = null;
                        if (adaptiveQueue != null) _adaptive!.Release(adaptiveQueue);
                    }
                }
            })
            .ToArray();

        var completion = Task.WhenAll(workers);
        var observer = ObserveTransferAsync(storage, state, completion, workersCancellation);
        try
        {
            await completion.ConfigureAwait(false);
        }
        catch
        {
            cancellationToken.ThrowIfCancellationRequested();
            firstFailure?.Throw();
            throw;
        }
        finally
        {
            try
            {
                await observer.ConfigureAwait(false);
            }
            finally
            {
                if (adaptiveQueue != null) _adaptive!.Detach(adaptiveQueue);
                workersCancellation.Dispose();
            }
        }

        return receivedBytes;
    }

    private async Task ObserveTransferAsync(
        FileStream storage, BuiltinRangeResumeState state, Task workers, CancellationTokenSource lifetime)
    {
        if (workers.IsCompleted) return;

        var cancellationToken = lifetime.Token;
        using var timer = new PeriodicTimer(_schedulingPolicy.PollInterval, Clock);
        var lastCheckpoint = Clock.GetTimestamp();
        try
        {
            while (!workers.IsCompleted)
            {
                if (await Task.WhenAny(workers, timer.WaitForNextTickAsync(cancellationToken).AsTask()).ConfigureAwait(false) == workers)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (Clock.GetElapsedTime(lastCheckpoint) >= TimeSpan.FromSeconds(1))
                {
                    await BuiltinRangeCheckpoint.WriteAsync(storage, state, cancellationToken).ConfigureAwait(false);
                    lastCheckpoint = Clock.GetTimestamp();
                }

                if (_sources?.PrimaryFailed == true) continue;
                var samples = state.Chunks.Select(static chunk => chunk.Activity)
                    .Where(static activity => activity != null).Select(static activity => activity!.Sample()).ToArray();
                var hedge = _schedulingPolicy.TryReserve(samples, _bandwidthLimiter?.IsLimited == true);
                if (hedge != null && !hedge.Chunk.Activity!.TryRequest(hedge))
                {
                    _schedulingPolicy.Complete(hedge, won: false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebugMessage("Range observer acknowledged worker cancellation.");
        }
        catch
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task DownloadChunkAsync(
        FileStream storage,
        BuiltinRangeResumeState state,
        BuiltinRangeChunk chunk,
        bool supportsRanges,
        Action<int> reportBytes,
        CancellationToken cancellationToken)
    {
        if (!supportsRanges || !state.ResourceIdentity.HasContinuityValidator)
        {
            await DownloadChunkBodyAsync(storage, state, chunk, supportsRanges,
                reportBytes, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var activity = new BuiltinRangeActivity(chunk, Clock, _schedulingPolicy.Warmup / 2);
        chunk.Activity = activity;
        var primary = DownloadChunkBodyAsync(storage, state, chunk, supportsRanges,
            reportBytes, lifetime.Token, activity);
        var won = false;
        try
        {
            if (await Task.WhenAny(primary, activity.HedgeRequested.Task).ConfigureAwait(false) == primary)
            {
                await primary.ConfigureAwait(false);
                return;
            }

            try
            {
                var hedge = await activity.HedgeRequested.Task.ConfigureAwait(false);
                won = await RaceChunkAsync(storage, state, chunk, primary, lifetime,
                    reportBytes, hedge, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                await ObserveRevokedWorkerAsync(primary, lifetime.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            var hedge = activity.Finish();
            if (hedge != null)
            {
                _schedulingPolicy.Complete(hedge, won);
                _logger.LogInformationMessage($"Speculative range settled; won={won}; " +
                    $"bodyBytes={hedge.BytesReceived}; reservedBytes={hedge.ReservedBytes}.");
            }
        }
    }

    private async Task<bool> RaceChunkAsync(
        FileStream storage, BuiltinRangeResumeState state, BuiltinRangeChunk chunk,
        Task primary, CancellationTokenSource primaryLifetime, Action<int> reportBytes,
        BuiltinRangeHedge hedge,
        CancellationToken cancellationToken)
    {
        using var hedgeLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var candidateStart = checked(chunk.Start + chunk.Position);
        if (candidateStart > chunk.End)
        {
            await primary.ConfigureAwait(false);
            return false;
        }

        _logger.LogInformationMessage("Slow range suspected; speculativeAttempt=started; maximumHedges=1.");
        hedge.Started = true;
        var candidate = ReadChunkCandidateAsync(state, candidateStart, chunk.End, hedge, hedgeLifetime.Token);
        try
        {
            var winner = await Task.WhenAny(primary, candidate).ConfigureAwait(false);
            if (winner == primary)
            {
                try
                {
                    await primary.ConfigureAwait(false);
                    return false;
                }
                catch (Exception exception) when (exception is HttpRequestException or HttpIOException or TimeoutException)
                {
                    _logger.LogWarningMessage(
                        $"Primary range failed during speculation; failure={exception.GetType().Name}; chunkStart={chunk.Start}; chunkEnd={chunk.End}.",
                        exception);
                }
            }

            byte[] bytes;
            try
            {
                bytes = await candidate.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException)
            {
                if (exception is BuiltinResumeRejectedException)
                {
                    throw;
                }

                _logger.LogWarningMessage(
                    $"Speculative range failed; failure={exception.GetType().Name}; requestStart={candidateStart}; requestEnd={chunk.End}.",
                    exception);
                await primary.ConfigureAwait(false);
                return false;
            }
            await primaryLifetime.CancelAsync().ConfigureAwait(false);
            await ObserveRevokedWorkerAsync(primary, primaryLifetime.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            chunk.Assignment?.Finish();
            chunk.Assignment = null;
            await RandomAccess.WriteAsync(storage.SafeFileHandle, bytes, candidateStart,
                cancellationToken).ConfigureAwait(false);
            var committed = checked((int)(chunk.End - chunk.Start + 1 - chunk.Position));
            chunk.Advance(committed);
            reportBytes(committed);
            _logger.LogInformationMessage("Speculative range committed; predecessor=drained.");
            return true;
        }
        finally
        {
            await hedgeLifetime.CancelAsync().ConfigureAwait(false);
            await ObserveRevokedWorkerAsync(candidate, hedgeLifetime.Token).ConfigureAwait(false);
        }
    }

    private async Task<byte[]> ReadChunkCandidateAsync(
        BuiltinRangeResumeState state, long start, long end, BuiltinRangeHedge hedge, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(start, end, state.ResourceIdentity.IfRangeValue);
        using var response = await SendWithStallTimeoutAsync(request, cancellationToken).ConfigureAwait(false);
        var continuity = ValidateChunkResponse(response, start, end, state.TotalBytes, true, state.ResourceIdentity,
            _sources == null ? null : _address);
        if (continuity != BuiltinRangeContinuity.Match)
        {
            throw new BuiltinResumeRejectedException(
                "A speculative range must confirm the same resource version.",
                BuiltinResumeRejectionDiagnostic.FromResponse(
                    BuiltinResumeValidation.SpeculativeIdentityUnconfirmed, response,
                    start, end, state.TotalBytes, state.ResourceIdentity,
                    BuiltinRangeResourceIdentity.Create(_address, response)));
        }
        var bytes = new byte[checked((int)(end - start + 1))];
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var streamLifetime = stream.ConfigureAwait(false);
        var position = 0;
        while (position < bytes.Length)
        {
            var read = await ReadWithBandwidthLimitAsync(stream, bytes.AsMemory(position), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded, "The speculative range ended early.");
            }

            position += read;
            hedge.RecordBytes(read);
        }

        return bytes;
    }

    private async Task ObserveRevokedWorkerAsync(Task worker, CancellationToken revoked)
    {
        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (revoked.IsCancellationRequested)
        {
            _logger.LogDebugMessage("Revoked range worker acknowledged cancellation.");
        }
        catch (Exception exception) when (exception is not BuiltinResumeRejectedException &&
            exception is HttpRequestException or IOException or TimeoutException)
        {
            _logger.LogDebugMessage($"Revoked range joined; failure={exception.GetType().Name}.", exception);
        }
    }

    private async Task<HttpResponseMessage> OpenChunkAsync(
        long start, long end, bool supportsRanges, string? validator,
        BuiltinRangeActivity? activity, BuiltinRangeSource? mirror, CancellationToken cancellationToken)
    {
        if (mirror == null && supportsRanges && _opening?.Range?.TakeResponse(start, end) is { } first) return first;
        using var request = supportsRanges
            ? mirror?.Headers.CreateRequest(mirror.Address, start, end, validator) ?? CreateRequest(start, end, validator)
            : CreateRequest(rangeStart: null, rangeEnd: null);
        return await SendWithStallTimeoutAsync(request, cancellationToken, activity).ConfigureAwait(false);
    }

    private async Task DownloadChunkBodyAsync(
        FileStream storage,
        BuiltinRangeResumeState state,
        BuiltinRangeChunk chunk,
        bool supportsRanges,
        Action<int> reportBytes,
        CancellationToken cancellationToken,
        BuiltinRangeActivity? activity = null)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await DownloadChunkFromSourceAsync(storage, state, chunk, supportsRanges, reportBytes,
                    activity, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (chunk.Assignment != null && !chunk.IsComplete &&
                !cancellationToken.IsCancellationRequested &&
                (error is HttpRequestException or HttpIOException or TimeoutException ||
                 DownloadDiagnosticLogger.FindException<SocketException>(error) != null ||
                 (chunk.Assignment.Mirror != null && error is BuiltinResumeRejectedException)))
            {
                var next = chunk.Assignment.Replace();
                if (next == null) throw;
                chunk.Assignment.Finish();
                chunk.Assignment = next;
                _logger.LogWarningMessage($"Range source removed; retry=remaining-bytes; failure={error.GetType().Name}.");
            }
        }
    }

    private async Task DownloadChunkFromSourceAsync(
        FileStream storage,
        BuiltinRangeResumeState state,
        BuiltinRangeChunk chunk,
        bool supportsRanges,
        Action<int> reportBytes,
        BuiltinRangeActivity? activity,
        CancellationToken cancellationToken)
    {
        var mirror = chunk.Assignment?.Mirror;
        var requestStart = checked(chunk.Start + chunk.Position);
        using var response = await OpenChunkAsync(
            requestStart, chunk.End, supportsRanges, state.ResourceIdentity.IfRangeValue, activity, mirror, cancellationToken)
            .ConfigureAwait(false);
        activity?.HeadersReceived();
        ValidateChunkResponse(
            response,
            requestStart,
            chunk.End,
            state.TotalBytes,
            supportsRanges,
            state.ResourceIdentity,
            chunk.Assignment == null ? null : mirror?.Address ?? _address);

        var remaining = checked(chunk.End - requestStart + 1);
        var source = await response.Content
            .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var sourceLifetime = source.ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (remaining > 0)
            {
                var capacity = (int)Math.Min(buffer.Length, remaining);
                var read = await ReadWithBandwidthLimitAsync(source, buffer.AsMemory(0, capacity),
                    cancellationToken, activity).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new HttpIOException(
                        HttpRequestError.ResponseEnded,
                        "The media response ended before the requested range completed.");
                }

                chunk.Assignment?.Record(read);
                if (_adaptive?.SegmentBytes >= 2 * 1024 * 1024 && _bandwidthLimiter?.IsLimited != true)
                {
                    while (read >= 16 * 1024 && read < capacity)
                    {
                        var extra = await ReadWithBandwidthLimitAsync(source, buffer.AsMemory(read, capacity - read),
                            cancellationToken, activity).ConfigureAwait(false);
                        if (extra == 0) break;
                        chunk.Assignment?.Record(extra);
                        read += extra;
                    }
                }

                var fileOffset = checked(chunk.Start + chunk.Position);
                await RandomAccess.WriteAsync(
                    storage.SafeFileHandle,
                    buffer.AsMemory(0, read),
                    fileOffset,
                    cancellationToken).ConfigureAwait(false);
                chunk.Advance(read);
                remaining -= read;
                reportBytes(read);
            }

        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private BuiltinRangeDownloadResult? TryRecoverCompletedTarget(
        string targetFile,
        long expectedBytes)
    {
        if (!TryGetCompletedTarget(targetFile, expectedBytes, out var result))
        {
            return null;
        }

        _progress(result.ReceivedBytes, result.TotalBytes);
        return result;
    }

    internal static bool TryGetCompletedTarget(
        string targetFile,
        long expectedBytes,
        out BuiltinRangeDownloadResult result)
    {
        result = null!;
        if (expectedBytes <= 0 || !File.Exists(targetFile))
        {
            return false;
        }

        if ((File.GetAttributes(targetFile) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("The completed built-in download cannot be a redirected file.");
        }

        var actualBytes = new FileInfo(targetFile).Length;
        if (actualBytes != expectedBytes)
        {
            throw new BuiltinResumeRejectedException(
                "The completed built-in download does not match the expected length.",
                new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.CompletedLengthMismatch)
                {
                    ExpectedBytes = expectedBytes,
                    ActualBytes = actualBytes
                });
        }

        var integrity = DownloadFileIntegrity.Check(targetFile, expectedBytes);
        if (!integrity.IsUsable)
        {
            throw new BuiltinResumeRejectedException(
                integrity.Reason ?? "The completed built-in download is not usable.",
                new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.CompletedIntegrityInvalid)
                {
                    ExpectedBytes = expectedBytes,
                    ActualBytes = actualBytes
                });
        }

        result = new BuiltinRangeDownloadResult(actualBytes, expectedBytes);
        return true;
    }

    private async Task<HttpResponseMessage> SendWithStallTimeoutAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        BuiltinRangeActivity? activity = null)
    {
        using var deadline = new CancellationTokenSource(_readStallTimeout, Clock);
        using var stallCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        activity?.SetWaiting(true);
        _networkReadStateChanged?.Invoke(true);
        try
        {
            return await _http.SendAsync(request, stallCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (
            !cancellationToken.IsCancellationRequested
            && stallCancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                "The media server stopped before sending response headers.",
                exception);
        }
        finally
        {
            activity?.SetWaiting(false);
            _networkReadStateChanged?.Invoke(false);
        }
    }

    private async ValueTask<int> ReadWithStallTimeoutAsync(
        Stream source,
        Memory<byte> buffer,
        CancellationToken cancellationToken,
        BuiltinRangeActivity? activity = null)
    {
        using var deadline = new CancellationTokenSource(_readStallTimeout, Clock);
        using var stallCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        _networkReadStateChanged?.Invoke(true);
        activity?.SetWaiting(true);
        try
        {
            var read = await source.ReadAsync(buffer, stallCancellation.Token).ConfigureAwait(false);
            _networkBytesReceived?.Invoke(read);
            activity?.RecordBytes(read);
            return read;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                "The media response stopped producing data.",
                exception);
        }
        finally
        {
            activity?.SetWaiting(false);
            _networkReadStateChanged?.Invoke(false);
        }
    }

    private async ValueTask<int> ReadWithBandwidthLimitAsync(
        Stream source,
        Memory<byte> buffer,
        CancellationToken cancellationToken,
        BuiltinRangeActivity? activity = null)
    {
        if (_bandwidthLimiter == null)
        {
            return await ReadWithStallTimeoutAsync(source, buffer, cancellationToken, activity)
                .ConfigureAwait(false);
        }

        var permit = await _bandwidthLimiter
            .AcquireAsync(buffer.Length, cancellationToken)
            .ConfigureAwait(false);
        var unusedBytes = permit.ByteCount;
        try
        {
            var read = await ReadWithStallTimeoutAsync(
                source,
                buffer[..permit.ByteCount],
                cancellationToken, activity).ConfigureAwait(false);
            unusedBytes -= read;
            return read;
        }
        finally
        {
            _bandwidthLimiter.ReturnUnused(permit, unusedBytes);
        }
    }

    private HttpRequestMessage CreateRequest(
        long? rangeStart, long? rangeEnd, string? ifRange = null) =>
        _headers.CreateRequest(_address, rangeStart, rangeEnd, ifRange);

    private BuiltinRangeContinuity ValidateChunkResponse(
        HttpResponseMessage response,
        long requestStart,
        long requestEnd,
        long totalBytes,
        bool supportsRanges,
        BuiltinRangeResourceIdentity resourceIdentity,
        Uri? pooledAddress = null)
    {
        ThrowForHttpFailure(response);
        var current = BuiltinRangeResourceIdentity.Create(pooledAddress ?? _address, response);
        var expectedLength = checked(requestEnd - requestStart + 1);
        BuiltinResumeRejectionDiagnostic Diagnose(BuiltinResumeValidation validation) =>
            BuiltinResumeRejectionDiagnostic.FromResponse(
                validation, response, requestStart, requestEnd, totalBytes,
                resourceIdentity, current) with
            {
                RangesSupported = supportsRanges
            };

        if (pooledAddress != null &&
            (current.StrongETag == null || current.StrongETag != resourceIdentity.StrongETag ||
             response.Content.Headers.ContentEncoding.Any(static value =>
                 !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase))))
        {
            throw new BuiltinResumeRejectedException(
                "A pooled range must confirm the original strong validator and byte representation.",
                Diagnose(BuiltinResumeValidation.ChunkIdentityUnconfirmed));
        }

        if (supportsRanges
            && response.StatusCode == HttpStatusCode.OK
            && !string.IsNullOrWhiteSpace(resourceIdentity.IfRangeValue))
        {
            var continuity = resourceIdentity.CompareContinuity(current);
            if (continuity != BuiltinRangeContinuity.Match)
            {
                throw new BuiltinResumeRejectedException(
                    "The media response resource identity could not be confirmed during the transfer.",
                    Diagnose(BuiltinResumeValidation.ChunkIdentityUnconfirmed));
            }

            throw new BuiltinRangeProtocolException(
                "The media server did not honor the requested byte range.",
                Diagnose(BuiltinResumeValidation.ChunkStatusInvalid));
        }

        if (supportsRanges)
        {
            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                throw new BuiltinRangeProtocolException(
                    "The media server did not honor the requested byte range.",
                    Diagnose(BuiltinResumeValidation.ChunkStatusInvalid));
            }

            var contentRange = response.Content.Headers.ContentRange;
            if (contentRange?.From != requestStart
                || contentRange.To != requestEnd
                || contentRange.Length != totalBytes
                || !string.Equals(contentRange.Unit, "bytes", StringComparison.OrdinalIgnoreCase))
            {
                throw new BuiltinRangeProtocolException(
                    "The media server did not honor the requested byte range.",
                    Diagnose(BuiltinResumeValidation.ChunkContentRangeInvalid));
            }
        }
        else if (response.StatusCode != HttpStatusCode.OK || requestStart != 0)
        {
            throw new BuiltinRangeProtocolException(
                "The media server cannot resume the partial response.",
                Diagnose(BuiltinResumeValidation.ChunkStatusInvalid));
        }

        if (response.Content.Headers.ContentLength is { } contentLength
            && contentLength != expectedLength)
        {
            throw new BuiltinRangeProtocolException(
                "The media response length did not match the requested byte range.",
                Diagnose(BuiltinResumeValidation.ChunkLengthMismatch));
        }

        if (!supportsRanges) return BuiltinRangeContinuity.Unavailable;

        var comparison = resourceIdentity.CompareContinuity(current);
        if (comparison == BuiltinRangeContinuity.Mismatch)
        {
            throw new BuiltinResumeRejectedException(
                "The media response resource identity changed during the transfer.",
                Diagnose(BuiltinResumeValidation.ChunkIdentityMismatch));
        }
        return comparison;
    }

    private static void ThrowForHttpFailure(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var retryAfter = response.Headers.RetryAfter?.Delta;
        if (retryAfter == null && response.Headers.RetryAfter?.Date is { } retryDate)
        {
            retryAfter = retryDate - DateTimeOffset.UtcNow;
            if (retryAfter < TimeSpan.Zero)
            {
                retryAfter = TimeSpan.Zero;
            }
        }

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            var range = response.RequestMessage?.Headers.Range?.Ranges.FirstOrDefault();
            throw new BuiltinRangeProtocolException(
                "The media server rejected the requested resume range.",
                BuiltinResumeRejectionDiagnostic.FromResponse(
                    BuiltinResumeValidation.RangeNotSatisfiable, response, range?.From, range?.To));
        }

        throw new BuiltinHttpStatusException(response.StatusCode, retryAfter);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _http.Dispose();
    }
}

internal sealed class BuiltinRangeChunk(long start, long end, long position)
{
    public AdaptiveSourcePool.Assignment? Assignment { get; set; }
    private long _position = position;
    private BuiltinRangeActivity? _activity;

    public BuiltinRangeActivity? Activity
    {
        get => Volatile.Read(ref _activity);
        set => Volatile.Write(ref _activity, value);
    }

    public long Start { get; } = start;

    public long End { get; } = end;

    public long Position => Interlocked.Read(ref _position);

    public bool IsComplete => Position >= checked(End - Start + 1);

    public void Advance(int count) => Interlocked.Add(ref _position, count);
}

internal sealed record BuiltinRangeDownloadResult(long ReceivedBytes, long TotalBytes);

internal sealed record BuiltinRangeProbe(
    long TotalBytes,
    bool SupportsRanges,
    BuiltinRangeResourceIdentity ResourceIdentity);

internal sealed class BuiltinRangeResumeState(
    long totalBytes,
    BuiltinRangeChunk[] chunks,
    BuiltinRangeResourceIdentity resourceIdentity)
{
    private AdaptiveRangeQueue? _ranges;
    public long TotalBytes { get; } = totalBytes;
    public BuiltinRangeResourceIdentity ResourceIdentity { get; } = resourceIdentity;
    public BuiltinRangeChunk[] Chunks => _ranges?.Snapshot() ?? chunks;

    public AdaptiveRangeQueue EnableAdaptiveRanges(bool canSplit, long? openingEnd, AdaptiveSourcePool? sources = null) =>
        _ranges = new AdaptiveRangeQueue(chunks, canSplit, openingEnd, sources);
}

internal sealed record BuiltinRangeResourceIdentity(
    string? AddressHash,
    string? StrongETag,
    DateTimeOffset? LastModified)
{
    private static readonly TimeSpan MinimumStrongLastModifiedAge =
        TimeSpan.FromSeconds(60);

    public string? IfRangeValue => StrongETag ?? LastModified?.ToString("R");

    public bool HasContinuityValidator => !string.IsNullOrWhiteSpace(IfRangeValue);

    public static BuiltinRangeResourceIdentity Create(
        Uri address,
        HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(response);
        return Create(address, response.Headers.ETag, response.Content.Headers.LastModified, response.Headers.Date);
    }

    public static BuiltinRangeResourceIdentity Create(
        Uri address,
        EntityTagHeaderValue? etag,
        DateTimeOffset? modifiedAt,
        DateTimeOffset? date)
    {
        var entityTag = etag is { IsWeak: false } strongEntityTag
            ? strongEntityTag.ToString()
            : null;
        var lastModified = modifiedAt is { } modified
                           && date is { } responseDate
                           && responseDate - modified >= MinimumStrongLastModifiedAge
            ? (DateTimeOffset?)modified
            : null;
        return new BuiltinRangeResourceIdentity(HashAddress(address), entityTag, lastModified);
    }

    internal static string HashAddress(Uri address) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.AbsoluteUri)));

    public BuiltinRangeContinuity CompareContinuity(
        BuiltinRangeResourceIdentity current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (AddressHash == null
            || current.AddressHash == null
            || !string.Equals(AddressHash, current.AddressHash, StringComparison.Ordinal))
        {
            return BuiltinRangeContinuity.Unavailable;
        }

        if (StrongETag != null && current.StrongETag != null)
        {
            return string.Equals(StrongETag, current.StrongETag, StringComparison.Ordinal)
                ? BuiltinRangeContinuity.Match
                : BuiltinRangeContinuity.Mismatch;
        }

        if (LastModified != null && current.LastModified != null)
        {
            return LastModified == current.LastModified
                ? BuiltinRangeContinuity.Match
                : BuiltinRangeContinuity.Mismatch;
        }

        return BuiltinRangeContinuity.Unavailable;
    }
}

internal enum BuiltinRangeContinuity
{
    Unavailable,
    Match,
    Mismatch
}

internal class BuiltinResumeRejectedException : IOException
{
    public BuiltinResumeRejectionDiagnostic Diagnostic { get; } = new(BuiltinResumeValidation.Unknown);

    public BuiltinResumeRejectedException()
    {
    }

    public BuiltinResumeRejectedException(string message)
        : base(message)
    {
    }

    public BuiltinResumeRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public BuiltinResumeRejectedException(
        string message, BuiltinResumeRejectionDiagnostic diagnostic, Exception? innerException = null)
        : base(message, innerException)
    {
        Diagnostic = diagnostic;
    }

    public string FormatDiagnostic() => Diagnostic.Validation == BuiltinResumeValidation.Unknown
        ? Diagnostic.Format() : $"{Diagnostic.Format()}; reason={Message}";

}

internal sealed class BuiltinRangeProtocolException : BuiltinResumeRejectedException
{
    public BuiltinRangeProtocolException()
    {
    }

    public BuiltinRangeProtocolException(string message)
        : base(message)
    {
    }

    public BuiltinRangeProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public BuiltinRangeProtocolException(string message, BuiltinResumeRejectionDiagnostic diagnostic)
        : base(message, diagnostic)
    {
    }
}

internal sealed class BuiltinHttpStatusException : HttpRequestException
{
    public BuiltinHttpStatusException()
    {
    }

    public BuiltinHttpStatusException(string message)
        : base(message)
    {
    }

    public BuiltinHttpStatusException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public BuiltinHttpStatusException(HttpStatusCode statusCode, TimeSpan? retryAfter)
        : base("The media server rejected the built-in download request.", null, statusCode)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}
