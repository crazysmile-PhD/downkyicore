using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Services.Download;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class BuiltinRangeDownloaderTests
{
    [Fact]
    public async Task AdaptiveCancellationResumesOnlyMissingBytesWithDifferentConcurrency()
    {
        var token = TestContext.Current.CancellationToken;
        var payload = new byte[8 * 1024 * 1024 + 119];
        RandomNumberGenerator.Fill(payload);
        var directory = CreateTemporaryDirectory("adaptive-resume");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var first = new RangePayloadHandler(payload, requiredConcurrentReads: 2);
            var initialRanges = 0;
            using var downloader = CreateDownloader(first, 4, BuiltinRangeDownloader.DefaultSegmentSize,
                progress: (bytes, _) =>
                {
                    if (bytes >= 1024 * 1024) stop.Cancel();
                }, planCreated: count => initialRanges = count,
                adaptiveSession: new AdaptiveDownloadSession(4, TimeProvider.System));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                downloader.DownloadAsync(target, payload.Length, stop.Token));
            Assert.Equal(1, initialRanges);
            Assert.True(first.MaximumConcurrentReads >= 2);
            Assert.False(File.Exists(target));

            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(0, (int)(File.GetAttributes(target + ".download") & FileAttributes.SparseFile));
            }

            BuiltinRangeChunk[] chunks;
            await using (var stream = File.OpenRead(target + ".download"))
            {
                (chunks, _) = await BuiltinRangeCheckpoint.ReadAsync(stream, payload.Length, token);
            }
            var retained = chunks.Sum(static chunk => chunk.Position);
            Assert.InRange(retained, 1024 * 1024, payload.LongLength - 1);
            using var second = new RangePayloadHandler(payload);
            using var resumed = CreateDownloader(second, 2, BuiltinRangeDownloader.DefaultSegmentSize,
                adaptiveSession: new AdaptiveDownloadSession(2, TimeProvider.System));
            await resumed.DownloadAsync(target, payload.Length, token);
            Assert.Equal(payload.Length - retained, second.ChunkRanges.Sum(static range => range.End - range.Start + 1));
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ResumeDoesNotPreopenTheEntireUnassignedTail()
    {
        var token = TestContext.Current.CancellationToken;
        var payload = new byte[4 * 1024 * 1024 + 5];
        RandomNumberGenerator.Fill(payload);
        var directory = CreateTemporaryDirectory("adaptive-open");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WriteSingleChunkPartialAsync(target, payload, ResourceIdentity("\"resource-v1\""), 8192);
            var session = new AdaptiveDownloadSession(4, TimeProvider.System);
            var opening = await BuiltinRangeOpening.PrepareAsync(target, MediaAddress.AbsoluteUri,
                payload.LongLength, 4, token, initialSegmentBytes: session.SegmentBytes);
            await using var lifetime = opening.ConfigureAwait(true);
            Assert.Null(opening.Range);
            using var source = new RangePayloadHandler(payload, requiredConcurrentReads: 2);
            using var downloader = CreateDownloader(source, 4, BuiltinRangeDownloader.DefaultSegmentSize,
                opening: opening, adaptiveSession: session);
            await downloader.DownloadAsync(target, payload.Length, token);
            Assert.True(source.MaximumConcurrentReads >= 2);
            Assert.Equal(payload.Length - 8192L, source.ChunkRanges.Sum(static r => r.End - r.Start + 1));
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AdaptiveDownloadWithoutValidatorNeverSplitsTheResource()
    {
        var token = TestContext.Current.CancellationToken;
        var payload = new byte[3 * 1024 * 1024];
        var directory = CreateTemporaryDirectory("adaptive-single");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var source = new RangePayloadHandler(payload, entityTag: null);
            using var downloader = CreateDownloader(source, 16, BuiltinRangeDownloader.DefaultSegmentSize,
                adaptiveSession: new AdaptiveDownloadSession(16, TimeProvider.System));
            await downloader.DownloadAsync(target, payload.Length, token);
            Assert.Equal([(0L, payload.LongLength - 1)], source.ChunkRanges);
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(0, 3, 0)]
    [InlineData(12345, 1, 0)]
    [InlineData(12345, 3, 1)]
    public async Task UnknownMediaLengthComesFromResponseAndStaleHintsCannotMoveTheOffset(
        int retained, int parallel, int hintError)
    {
        var payload = new byte[1024 * 1024 + 359];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)((i ^ (i >> 10)) % 251);
        var directory = CreateTemporaryDirectory("range-unknown");
        var target = Path.Combine(directory, "media.bin");
        var token = TestContext.Current.CancellationToken;
        try
        {
            if (retained > 0) await WriteSingleChunkPartialAsync(target, payload, ResourceIdentity("\"resource-v1\""), retained);
            using var handler = new RangePayloadHandler(payload) { ClampRangeEnd = true };
            using var resolver = new DownloadAddressResolver(handler);
            var opening = await BuiltinRangeOpening.PrepareAsync(
                target, MediaAddress.AbsoluteUri, 0, parallel, token, payload.LongLength + hintError);
            await using var lifetime = opening.ConfigureAwait(true);
            var accepted = Assert.IsType<DownloadAddressAccepted>(await resolver.ResolveAsync(
                MediaAddress.AbsoluteUri, "DownKyi-Test", null, opening.Range, token));

            using var downloader = CreateDownloader(handler, parallel, BuiltinRangeDownloader.DefaultSegmentSize, opening: opening);
            await downloader.DownloadAsync(target, 0, token, addressProbe: accepted.RangeProbe);

            Assert.Equal(hintError == 0 ? 0 : 1, handler.Probes);
            Assert.Equal(retained, handler.ChunkRanges[0].Start);
            Assert.Equal(payload.LongLength - retained, handler.ChunkRanges.Sum(range => range.End - range.Start + 1));
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 3)]
    [InlineData(true, true, 3)]
    public async Task OpeningResponseSuppliesTheFirstMissingRangeOnce(bool resolve, bool resume, int parallel)
    {
        var payload = CreatePayload(108);
        var directory = CreateTemporaryDirectory("opening-range");
        var target = Path.Combine(directory, "media.bin");
        var token = TestContext.Current.CancellationToken;
        try
        {
            if (resume) await WriteSingleChunkPartialAsync(target, payload, ResourceIdentity("\"resource-v1\""), 13);
            using var handler = new RangePayloadHandler(payload);
            using var resolver = new DownloadAddressResolver(handler);
            var opening = await BuiltinRangeOpening.PrepareAsync(
                target, MediaAddress.AbsoluteUri, payload.Length, parallel, token);
            await using var lifetime = opening.ConfigureAwait(true);
            if (resolve)
            {
                Assert.IsType<DownloadAddressAccepted>(await resolver.ResolveAsync(
                    MediaAddress.AbsoluteUri, "DownKyi-Test", null, opening.Range, token));
                Assert.NotNull(opening.Range?.Response);
            }

            using var downloader = CreateDownloader(handler, parallel, BuiltinRangeDownloader.DefaultSegmentSize, opening: opening);
            await downloader.DownloadAsync(target, payload.Length, token);

            Assert.Equal(0, handler.Probes);
            Assert.Null(opening.Range?.Response);
            Assert.Equal(resume ? 1 : parallel, handler.ChunkRanges.Length);
            Assert.Equal((resume ? 13L : 0L, resume ? 107L : (108L / parallel) - 1), handler.ChunkRanges[0]);
            Assert.Equal(resume ? "\"resource-v1\"" : null, handler.IfRangeValues.First());
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, token));
            Assert.False(File.Exists(target + ".download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningCannotAppendToChangedOrUnverifiedRetainedBytes(bool strongIdentity)
    {
        var payload = CreatePayload(64);
        var directory = CreateTemporaryDirectory("opening-change");
        var target = Path.Combine(directory, "media.bin");
        var token = TestContext.Current.CancellationToken;
        try
        {
            await WriteSingleChunkPartialAsync(target, payload, strongIdentity ? ResourceIdentity("\"resource-v1\"") : null, 7);
            var before = await File.ReadAllBytesAsync(target + ".download", token);
            payload[1] ^= 1;
            using var handler = new RangePayloadHandler(payload, entityTag: strongIdentity ? "\"resource-v2\"" : null);
            var opening = await BuiltinRangeOpening.PrepareAsync(target, MediaAddress.AbsoluteUri, payload.Length, 1, token);
            await using (opening.ConfigureAwait(true))
            {
                Assert.Equal(strongIdentity, opening.Range != null);
                using var downloader = CreateDownloader(handler, 1, BuiltinRangeDownloader.DefaultSegmentSize, opening: opening);
                await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(target, payload.Length, token));
            }

            Assert.Equal(1, handler.Probes);
            Assert.False(File.Exists(target));
            Assert.Equal(before, await File.ReadAllBytesAsync(target + ".download", token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CanceledOpeningLeavesTheCheckpointUntouchedAndReleasesTheResponse()
    {
        var payload = CreatePayload(64);
        var directory = CreateTemporaryDirectory("opening-cancel");
        var target = Path.Combine(directory, "media.bin");
        var token = TestContext.Current.CancellationToken;
        try
        {
            await WriteSingleChunkPartialAsync(target, payload, ResourceIdentity("\"resource-v1\""), 7);
            var before = await File.ReadAllBytesAsync(target + ".download", token);
            using var handler = new RangePayloadHandler(payload);
            using var resolver = new DownloadAddressResolver(handler);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var opening = await BuiltinRangeOpening.PrepareAsync(target, MediaAddress.AbsoluteUri, payload.Length, 1, token);
            await using (opening.ConfigureAwait(true))
            {
                await resolver.ResolveAsync(MediaAddress.AbsoluteUri, "DownKyi-Test", null, opening.Range, token);
                Assert.NotNull(opening.Range?.Response);
                using var downloader = CreateDownloader(handler, 1, BuiltinRangeDownloader.DefaultSegmentSize, opening: opening);
                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(target, payload.Length, cancel.Token));
            }

            Assert.Null(opening.Range.Response);
            Assert.False(File.Exists(target));
            Assert.Equal(before, await File.ReadAllBytesAsync(target + ".download", token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolverProbeIsTheOnlyZeroByteRangeProbeForFreshAndResumedTransfers(bool resume)
    {
        var payload = CreatePayload(12);
        var directory = CreateTemporaryDirectory("range-resolver");
        var target = Path.Combine(directory, "media.bin");
        var token = TestContext.Current.CancellationToken;
        try
        {
            if (resume) await WritePartialAsync(target, payload, ResourceIdentity("\"resource-v1\""));
            using var handler = new RangePayloadHandler(payload);
            using var resolver = new DownloadAddressResolver(handler);
            var accepted = Assert.IsType<DownloadAddressAccepted>(
                await resolver.ResolveAsync(MediaAddress.AbsoluteUri, "DownKyi-Test", null, token));
            using var downloader = CreateDownloader(handler, parallelCount: 2, segmentSize: 4);

            await downloader.DownloadAsync(target, payload.Length, token, addressProbe: accepted.RangeProbe);

            Assert.Equal(1, handler.Probes);
            Assert.Equal(resume ? 2 : 3, handler.ChunkRanges.Length);
            Assert.All(handler.IfRangeValues, value => Assert.Equal("\"resource-v1\"", value));
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ResolverProbeCannotOverrideConflictingCheckpointValidator()
    {
        var payload = CreatePayload(12);
        var directory = CreateTemporaryDirectory("range-resolver-conflict");
        var target = Path.Combine(directory, "media.bin");
        var token = TestContext.Current.CancellationToken;
        try
        {
            await WritePartialAsync(target, payload, ResourceIdentity("\"previous\""));
            var before = await File.ReadAllBytesAsync(target + ".download", token);
            using var handler = new RangePayloadHandler(payload);
            using var resolver = new DownloadAddressResolver(handler);
            var accepted = Assert.IsType<DownloadAddressAccepted>(
                await resolver.ResolveAsync(MediaAddress.AbsoluteUri, "DownKyi-Test", null, token));
            using var downloader = CreateDownloader(handler, parallelCount: 2, segmentSize: 4);

            var error = await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() =>
                downloader.DownloadAsync(target, payload.Length, token, addressProbe: accepted.RangeProbe));

            Assert.Contains("validation=ResumeIdentityMismatch", error.FormatDiagnostic(), StringComparison.Ordinal);
            Assert.Equal(1, handler.Probes);
            Assert.Empty(handler.ChunkRanges);
            Assert.Equal(before, await File.ReadAllBytesAsync(target + ".download", token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{", "CheckpointJsonInvalid")]
    [InlineData("null", "CheckpointDocumentMissing")]
    [InlineData("""{"TotalFileSize":12,"Chunks":null}""", "CheckpointChunksMissing")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[]}""", "CheckpointChunksMissing")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[null]}""", "CheckpointChunkMissing")]
    [InlineData("""{"TotalFileSize":13,"Chunks":[{"Start":0,"End":11,"Position":4}]}""", "CheckpointLengthMismatch")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[{"Start":0,"End":11,"Position":13}]}""", "CheckpointChunkPositionInvalid")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[{"Start":0,"End":11,"Position":-1}]}""", "CheckpointChunkPositionInvalid")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[{"Start":0,"End":12,"Position":0}]}""", "CheckpointChunkEndInvalid")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[{"Start":0,"End":-1,"Position":0}]}""", "CheckpointChunkEndInvalid")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[{"Start":0,"End":10,"Position":0}]}""", "CheckpointCoverageIncomplete")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[{"Start":1,"End":11,"Position":0}]}""", "CheckpointChunkStartMismatch")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[{"Start":0,"End":5,"Position":4},{"Start":5,"End":11,"Position":0}]}""", "CheckpointChunkStartMismatch")]
    [InlineData("""{"TotalFileSize":12,"Chunks":[{"Start":0,"End":5,"Position":4},{"Start":7,"End":11,"Position":0}]}""", "CheckpointChunkStartMismatch")]
    public async Task InvalidCheckpointIsRejectedWithoutChangingRetainedBytes(string metadata, string validation)
    {
        var payload = CreatePayload(12);
        using var handler = new RangePayloadHandler(payload);
        var directory = CreateTemporaryDirectory("range-invalid-checkpoint");
        var target = Path.Combine(directory, "media.bin");
        var retained = payload.Concat(Encoding.UTF8.GetBytes(metadata)).ToArray();
        try
        {
            await File.WriteAllBytesAsync(target + ".download", retained, TestContext.Current.CancellationToken);
            using var downloader = CreateDownloader(handler, parallelCount: 2, segmentSize: 4);

            var exception = await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() =>
                downloader.DownloadAsync(target, payload.Length, TestContext.Current.CancellationToken));

            Assert.Contains($"validation={validation}", exception.FormatDiagnostic(), StringComparison.Ordinal);
            Assert.Empty(handler.ChunkRanges);
            Assert.False(File.Exists(target));
            Assert.Equal(retained, await File.ReadAllBytesAsync(target + ".download", TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("status", "ChunkStatusInvalid", "httpStatus=200")]
    [InlineData("range", "ChunkContentRangeInvalid", "responseStart=1")]
    [InlineData("unit", "ChunkContentRangeInvalid", "rangeUnitIsBytes=False")]
    [InlineData("length", "ChunkLengthMismatch", "responseContentLength=12")]
    [InlineData("unsatisfiable", "RangeNotSatisfiable", "httpStatus=416")]
    public async Task RangeFallbackLogsTheFailedValidationAndSafeResponseFields(
        string failure, string validation, string responseField)
    {
        var payload = CreatePayload(12);
        const string privateValue = "private-header-value";
        using var handler = new RangeRejectedThenSequentialPayloadHandler(payload,
            entityTag: $"\"{privateValue}\"",
            rejectedResponseMutation: response =>
            {
                response.Headers.Add("Set-Cookie", $"SESSDATA={privateValue}");
                response.ReasonPhrase = privateValue;
                if (failure is "range" or "unit" or "length")
                {
                    response.StatusCode = HttpStatusCode.PartialContent;
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                        failure == "range" ? 1 : 0, 3, payload.Length)
                    {
                        Unit = failure == "unit" ? privateValue : "bytes"
                    };
                }
                else if (failure == "unsatisfiable")
                {
                    response.StatusCode = HttpStatusCode.RequestedRangeNotSatisfiable;
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(payload.Length);
                }
            });
        var logger = new RecordingLogger();
        var directory = CreateTemporaryDirectory("range-validation-log");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(handler, parallelCount: 1, segmentSize: 4,
                address: new Uri($"https://media.invalid/private-file?token={privateValue}"), logger: logger);

            await downloader.DownloadAsync(target, payload.Length, TestContext.Current.CancellationToken);

            var warning = Assert.Single(logger.Warnings);
            Assert.Contains($"validation={validation}", warning, StringComparison.Ordinal);
            Assert.Contains(responseField, warning, StringComparison.Ordinal);
            Assert.Contains("requestStart=0", warning, StringComparison.Ordinal);
            Assert.Contains("requestEnd=3", warning, StringComparison.Ordinal);
            Assert.DoesNotContain(privateValue, warning, StringComparison.Ordinal);
            Assert.DoesNotContain("private-file", warning, StringComparison.Ordinal);
            Assert.DoesNotContain(directory, warning, StringComparison.Ordinal);
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken));
            Assert.Equal(1, handler.SequentialRequests);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ResumeVerificationReportsWireBytesBeforeAnyCommittedProgress()
    {
        var payload = CreatePayload(12);
        using var handler = new RangePayloadHandler(payload, entityTag: null);
        var directory = CreateTemporaryDirectory("verification-wire-bytes");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WriteSingleChunkPartialAsync(target, payload, ResourceIdentity(strongETag: null), 6)
                .ConfigureAwait(true);
            var wireBytes = 0L;
            long? firstProgressWireBytes = null;
            using var downloader = new BuiltinRangeDownloader(handler, MediaAddress,
                new DownloadRequestHeaders([], "DownKyi-Test", false), 1,
                (_, _) => firstProgressWireBytes ??= Interlocked.Read(ref wireBytes),
                NullLogger.Instance, segmentSize: 4, disposeHandler: false,
                networkBytesReceived: count => Interlocked.Add(ref wireBytes, count));

            var result = await downloader.DownloadAsync(target, payload.Length, TestContext.Current.CancellationToken);

            Assert.Equal(6, firstProgressWireBytes);
            Assert.Equal(12, wireBytes);
            Assert.Equal(payload.Length, result.ReceivedBytes);
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ExistingCompletedTargetIsRecoveredWithoutAnotherRequest()
    {
        var payload = CreatePayload(12);
        using var handler = new UnexpectedRequestHandler();
        var directory = CreateTemporaryDirectory("range-completed-recovery");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await File.WriteAllBytesAsync(
                target,
                payload,
                TestContext.Current.CancellationToken);
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 2,
                segmentSize: 4);

            var result = await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(payload.Length, result.TotalBytes);
            Assert.Equal(payload.Length, result.ReceivedBytes);
            Assert.Equal(0, handler.Requests);
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists($"{target}.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FreshDownloadWithoutValidatorsUsesOneRangeAndProducesExactFile()
    {
        var payload = CreatePayload(12);
        using var handler = new RangePayloadHandler(
            payload,
            entityTag: null);
        var directory = CreateTemporaryDirectory("range-workers");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            int? plannedChunkCount = null;
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 2,
                segmentSize: 4,
                planCreated: count => plannedChunkCount = count);

            var result = await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(payload.Length, result.TotalBytes);
            Assert.Equal(payload.Length, result.ReceivedBytes);
            Assert.Equal(1, plannedChunkCount);
            Assert.Equal([(0L, 11L)], handler.ChunkRanges);
            Assert.All(handler.IfRangeValues, Assert.Null);
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists($"{target}.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FreshDownloadWithStrongValidatorUsesParallelRangesAndProducesExactFile()
    {
        var payload = CreatePayload(12);
        using var handler = new RangePayloadHandler(
            payload,
            requiredConcurrentReads: 2);
        var directory = CreateTemporaryDirectory("range-workers-validated");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            int? plannedChunkCount = null;
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 2,
                segmentSize: 4,
                planCreated: count => plannedChunkCount = count);

            var result = await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(payload.Length, result.TotalBytes);
            Assert.Equal(payload.Length, result.ReceivedBytes);
            Assert.Equal(3, plannedChunkCount);
            Assert.Equal(2, handler.MaximumConcurrentReads);
            Assert.Equal(
                [(0L, 3L), (4L, 7L), (8L, 11L)],
                handler.ChunkRanges.OrderBy(static range => range.Start).ToArray());
            Assert.All(
                handler.IfRangeValues,
                value => Assert.Equal("\"resource-v1\"", value));
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists($"{target}.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RangeProtocolRejectionFallsBackToSequentialDownload()
    {
        var payload = CreatePayload(12);
        using var handler = new RangeRejectedThenSequentialPayloadHandler(payload);
        var directory = CreateTemporaryDirectory("range-sequential-fallback");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            var result = await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(payload.Length, result.TotalBytes);
            Assert.Equal(payload.Length, result.ReceivedBytes);
            Assert.Equal(2, handler.RangeRequests);
            Assert.Equal(1, handler.SequentialRequests);
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists($"{target}.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProbedLengthIsUsedWhenSequentialResponseOmitsLength()
    {
        var payload = CreatePayload(12);
        using var handler = new RangeRejectedThenSequentialPayloadHandler(
            payload,
            sequentialDeclaresLength: false);
        var directory = CreateTemporaryDirectory("range-sequential-probed-length");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            var result = await downloader.DownloadAsync(
                target,
                expectedBytes: 0,
                TestContext.Current.CancellationToken);

            Assert.Equal(payload.Length, result.TotalBytes);
            Assert.Equal(payload.Length, result.ReceivedBytes);
            Assert.Equal(2, handler.RangeRequests);
            Assert.Equal(1, handler.SequentialRequests);
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MatchingValidatorOnIgnoredRangeFallsBackToSequentialDownload()
    {
        var payload = CreatePayload(12);
        using var handler = new RangeRejectedThenSequentialPayloadHandler(
            payload,
            entityTag: "\"resource-v1\"");
        var directory = CreateTemporaryDirectory("range-sequential-matching-validator");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            var result = await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(payload.Length, result.TotalBytes);
            Assert.Equal(payload.Length, result.ReceivedBytes);
            Assert.Equal(2, handler.RangeRequests);
            Assert.Equal(1, handler.SequentialRequests);
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, "Mismatch")]
    [InlineData(true, "Unavailable")]
    public async Task ChangedValidatorOnIgnoredRangeDoesNotFallback(bool omitValidator, string comparison)
    {
        var payload = CreatePayload(12);
        using var handler = new RangeRejectedThenSequentialPayloadHandler(
            payload,
            entityTag: "\"resource-v1\"",
            rejectedEntityTag: "\"resource-v2\"",
            rejectedResponseMutation: response =>
            {
                if (omitValidator)
                {
                    response.Headers.ETag = null;
                }
            });
        var directory = CreateTemporaryDirectory("range-sequential-changed-validator");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            var exception = await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken));

            var diagnostic = exception.FormatDiagnostic();
            Assert.Contains("validation=ChunkIdentityUnconfirmed", diagnostic, StringComparison.Ordinal);
            Assert.Contains("could not be confirmed", diagnostic, StringComparison.Ordinal);
            Assert.Contains("httpStatus=200", diagnostic, StringComparison.Ordinal);
            Assert.Contains("requestStart=0", diagnostic, StringComparison.Ordinal);
            Assert.Contains("requestEnd=3", diagnostic, StringComparison.Ordinal);
            Assert.Contains($"etagComparison={comparison}", diagnostic, StringComparison.Ordinal);
            Assert.Contains($"identityComparison={comparison}", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("resource-v1", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("resource-v2", diagnostic, StringComparison.Ordinal);
            Assert.Equal(2, handler.RangeRequests);
            Assert.Equal(0, handler.SequentialRequests);
            Assert.False(File.Exists(target));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FailedSequentialFallbackPreservesExistingRangeCheckpoint()
    {
        var payload = CreatePayload(12);
        var directory = CreateTemporaryDirectory("range-sequential-fallback-failure");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                payload,
                ResourceIdentity(strongETag: null));
            var partialFile = $"{target}.download";
            var checkpoint = await File.ReadAllBytesAsync(
                partialFile,
                TestContext.Current.CancellationToken);
            using var handler = new RangeRejectedThenSequentialPayloadHandler(
                payload,
                sequentialBodyLength: 2);
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            await Assert.ThrowsAsync<HttpIOException>(() => downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken));

            Assert.Equal(1, handler.SequentialRequests);
            Assert.Equal(checkpoint, await File.ReadAllBytesAsync(
                partialFile,
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists(target));
            Assert.False(File.Exists($"{target}.sequential.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SmallValidatedFileStillUsesConfiguredParallelism()
    {
        var payload = CreatePayload(8);
        using var handler = new RangePayloadHandler(payload);
        var directory = CreateTemporaryDirectory("range-small-parallel");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 4,
                segmentSize: 20);

            await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(
                [(0L, 1L), (2L, 3L), (4L, 5L), (6L, 7L)],
                handler.ChunkRanges.OrderBy(static range => range.Start).ToArray());
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadBodyReadsUseTheSharedBandwidthLease()
    {
        var payload = Enumerable.Range(0, 2048)
            .Select(static value => checked((byte)(value % 251)))
            .ToArray();
        using var handler = new RangePayloadHandler(payload);
        var clock = new AdvancingTimeProvider(DateTimeOffset.UnixEpoch);
        var delays = new List<TimeSpan>();
        var limiter = new DownloadBandwidthLimiter(
            static () => new DownloadBandwidthLimits(0, 10 * 1024),
            clock,
            (delay, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                delays.Add(delay);
                clock.Advance(delay);
                return Task.CompletedTask;
            });
        var directory = CreateTemporaryDirectory("range-bandwidth-limit");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: payload.Length,
                bandwidthLimiter: limiter.CreateTransferLease());

            var result = await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(payload.Length, result.ReceivedBytes);
            Assert.Equal(TimeSpan.FromMilliseconds(100), Assert.Single(delays));
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MultiRangeCheckpointIsRejectedWhenServerStopsSupportingRanges()
    {
        var payload = CreatePayload(12);
        var directory = CreateTemporaryDirectory("range-support-removed");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            var metadata = JsonSerializer.SerializeToUtf8Bytes(new
            {
                TotalFileSize = payload.Length,
                Chunks = new[]
                {
                    new { Start = 0, End = 3, Position = 0 },
                    new { Start = 4, End = 7, Position = 0 },
                    new { Start = 8, End = 11, Position = 0 }
                },
                ResourceIdentity = ResourceIdentity(strongETag: null)
            });
            var stream = new FileStream(
                $"{target}.download",
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(true))
            {
                stream.SetLength(payload.Length);
                stream.Position = payload.Length;
                await stream.WriteAsync(metadata, TestContext.Current.CancellationToken)
                    .ConfigureAwait(true);
            }

            using var handler = new NonRangePayloadHandler(payload);
            using var downloader = CreateDownloader(handler, parallelCount: 2, segmentSize: 4);

            await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken));

            Assert.Equal(1, handler.Requests);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task InterruptedRangeWithoutValidatorRejectsChangedSameLengthResource()
    {
        var previousPayload = CreatePayload(12);
        var currentPayload = previousPayload
            .Select(static value => checked((byte)(value + 32)))
            .ToArray();
        var directory = CreateTemporaryDirectory("range-interrupted-unvalidated");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using (var firstHandler = new RangePayloadHandler(
                previousPayload,
                failOnceAtStart: 0,
                failureBytes: 2,
                entityTag: null))
            using (var firstAttempt = CreateDownloader(
                firstHandler,
                parallelCount: 1,
                segmentSize: 4))
            {
                await Assert.ThrowsAsync<HttpIOException>(() => firstAttempt.DownloadAsync(
                    target,
                    previousPayload.Length,
                    TestContext.Current.CancellationToken));

                Assert.Equal([(0L, 11L)], firstHandler.ChunkRanges);
            }

            Assert.True(File.Exists($"{target}.download"));
            using var secondHandler = new RangePayloadHandler(currentPayload, entityTag: null);
            using var secondAttempt = CreateDownloader(
                secondHandler,
                parallelCount: 1,
                segmentSize: 4);

            await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => secondAttempt.DownloadAsync(
                target,
                currentPayload.Length,
                TestContext.Current.CancellationToken));

            Assert.Equal([(0L, 1L)], secondHandler.ChunkRanges);
            Assert.False(File.Exists(target));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TwoPausesPreserveUnalignedOffsetsAndPublishOnlyTheCompletePayload()
    {
        var payload = new byte[1024 * 1024 + 37];
        for (var index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)((index + (index >> 8) + (index >> 16)) % 251);
        }
        var directory = CreateTemporaryDirectory("range-pause-twice");
        var target = Path.Combine(directory, "media.bin");
        var partial = $"{target}.download";
        var token = TestContext.Current.CancellationToken;
        try
        {
            var start = 0;
            foreach (var pauseAt in new[] { 65_537, 196_613 })
            {
                using var pause = CancellationTokenSource.CreateLinkedTokenSource(token);
                // Limit this response to the exact bytes to commit before requesting a pause.
                using var handler = new RangePayloadHandler(
                    payload, failOnceAtStart: start, failureBytes: pauseAt - start);
                using var downloader = CreateDownloader(
                    handler, parallelCount: 1, segmentSize: payload.Length,
                    progress: (received, _) =>
                    {
                        if (received == pauseAt) pause.Cancel();
                    });

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    downloader.DownloadAsync(target, payload.Length, pause.Token));

                Assert.Equal(((long)start, payload.LongLength - 1), Assert.Single(handler.ChunkRanges));
                Assert.False(File.Exists(target));
                await using var file = File.OpenRead(partial);
                file.Position = payload.Length;
                using var metadata = await JsonDocument.ParseAsync(file, cancellationToken: token);
                Assert.Equal(payload.Length, metadata.RootElement.GetProperty("TotalFileSize").GetInt64());
                var chunk = Assert.Single(metadata.RootElement.GetProperty("Chunks").EnumerateArray());
                Assert.Equal(pauseAt, chunk.GetProperty("Position").GetInt64());
                start = pauseAt;
            }

            using var finalHandler = new RangePayloadHandler(payload);
            using var finalAttempt = CreateDownloader(finalHandler, parallelCount: 1, segmentSize: payload.Length);
            await finalAttempt.DownloadAsync(target, payload.Length, token);

            Assert.Equal(((long)start, payload.LongLength - 1), Assert.Single(finalHandler.ChunkRanges));
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, token));
            Assert.False(File.Exists(partial));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PauseAfterLastChunkPreservesCompleteCheckpointUntilSourceIsConfirmed()
    {
        var payload = CreatePayload(12);
        var directory = CreateTemporaryDirectory("range-pause-last-chunk");
        var target = Path.Combine(directory, "media.bin");
        var token = TestContext.Current.CancellationToken;
        try
        {
            using var pause = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var handler = new RangePayloadHandler(payload);
            using var downloader = CreateDownloader(handler, parallelCount: 1, segmentSize: 4,
                progress: (received, total) =>
                {
                    if (received == total) pause.Cancel();
                });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                downloader.DownloadAsync(target, payload.Length, pause.Token));
            Assert.False(File.Exists(target));

            using var changed = new RangePayloadHandler(payload, entityTag: "\"resource-v2\"");
            using var rejected = CreateDownloader(changed, parallelCount: 1, segmentSize: 4);
            var error = await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() =>
                rejected.DownloadAsync(target, payload.Length, token));
            Assert.Equal(BuiltinResumeValidation.ResumeIdentityMismatch, error.Diagnostic.Validation);
            Assert.False(File.Exists(target));

            using var resumed = new RangePayloadHandler(payload);
            var opening = await BuiltinRangeOpening.PrepareAsync(target, MediaAddress.AbsoluteUri, payload.Length, 1, token);
            await using var lifetime = opening.ConfigureAwait(true);
            using var finalAttempt = CreateDownloader(resumed, parallelCount: 1, segmentSize: 4, opening: opening);
            await finalAttempt.DownloadAsync(target, payload.Length, token);

            Assert.Equal(1, resumed.Probes);
            Assert.Empty(resumed.ChunkRanges);
            Assert.Equal(payload, await File.ReadAllBytesAsync(target, token));
            Assert.False(File.Exists(target + ".download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ResumeWithMatchingStrongEntityTagRequestsOnlyMissingRangeBytes()
    {
        var payload = CreatePayload(12);
        var directory = CreateTemporaryDirectory("range-resume");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using (var firstHandler = new RangePayloadHandler(
                payload,
                failOnceAtStart: 4,
                failureBytes: 2))
            using (var firstAttempt = CreateDownloader(
                firstHandler,
                parallelCount: 1,
                segmentSize: 4))
            {
                await Assert.ThrowsAsync<HttpIOException>(() => firstAttempt.DownloadAsync(
                    target,
                    payload.Length,
                    TestContext.Current.CancellationToken));
            }

            Assert.True(File.Exists($"{target}.download"));
            using var secondHandler = new RangePayloadHandler(payload);
            using var secondAttempt = CreateDownloader(
                secondHandler,
                parallelCount: 1,
                segmentSize: 4);

            await secondAttempt.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.DoesNotContain(secondHandler.ChunkRanges, range => range.Start is 0 or 4);
            Assert.Contains(secondHandler.ChunkRanges, range => range == (6L, 7L));
            Assert.Contains(secondHandler.ChunkRanges, range => range == (8L, 11L));
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ChangedEntityTagRejectsSameLengthPartialBeforeRequestingMissingRanges()
    {
        var previousPayload = CreatePayload(12);
        var currentPayload = previousPayload.Select(static value => checked((byte)(value + 32))).ToArray();
        var directory = CreateTemporaryDirectory("range-resource-etag-change");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                previousPayload,
                ResourceIdentity("\"resource-v1\""));
            using var handler = new RangePayloadHandler(
                currentPayload,
                entityTag: "\"resource-v2\"");
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                currentPayload.Length,
                TestContext.Current.CancellationToken));

            Assert.Empty(handler.ChunkRanges);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ResumeWithoutValidatorUsesMatchingOverlapBytes()
    {
        var payload = CreatePayload(12);
        var directory = CreateTemporaryDirectory("range-overlap-match");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                payload,
                ResourceIdentity(strongETag: null),
                secondChunkPosition: 2);
            using var handler = new RangePayloadHandler(payload, entityTag: null);
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 2,
                segmentSize: 4);

            await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(
                [(0L, 3L), (4L, 5L), (6L, 7L), (8L, 11L)],
                handler.ChunkRanges.OrderBy(static range => range.Start).ToArray());
            Assert.All(handler.IfRangeValues, Assert.Null);
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ResumeWithoutValidatorRejectsMismatchInEarlierScatteredChunk()
    {
        var previousPayload = CreatePayload(12);
        var currentPayload = previousPayload.ToArray();
        currentPayload[0] = checked((byte)(currentPayload[0] + 32));
        var directory = CreateTemporaryDirectory("range-scattered-overlap-mismatch");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                previousPayload,
                ResourceIdentity(strongETag: null),
                thirdChunkPosition: 4);
            using var handler = new RangePayloadHandler(currentPayload, entityTag: null);
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 2,
                segmentSize: 4);

            await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                currentPayload.Length,
                TestContext.Current.CancellationToken));

            Assert.Equal([(0L, 3L)], handler.ChunkRanges);
            Assert.True(File.Exists($"{target}.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ResumeWithoutValidatorValidatesBytesBeforeTheFormerOverlapWindow()
    {
        var previousPayload = Enumerable.Range(0, 128 * 1024)
            .Select(static value => (byte)(value % 251))
            .ToArray();
        var currentPayload = previousPayload.ToArray();
        currentPayload[0] = checked((byte)(currentPayload[0] + 1));
        const int retainedLength = 96 * 1024;
        var directory = CreateTemporaryDirectory("range-full-retained-mismatch");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WriteSingleChunkPartialAsync(
                target,
                previousPayload,
                ResourceIdentity(strongETag: null),
                retainedLength);
            using var handler = new RangePayloadHandler(currentPayload, entityTag: null);
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: currentPayload.Length);

            await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                currentPayload.Length,
                TestContext.Current.CancellationToken));

            Assert.Equal([(0L, retainedLength - 1L)], handler.ChunkRanges);
            Assert.True(File.Exists($"{target}.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ResumeWithoutValidatorRejectsMismatchingOverlapBytes()
    {
        var previousPayload = CreatePayload(12);
        var currentPayload = previousPayload
            .Select(static value => checked((byte)(value + 32)))
            .ToArray();
        var directory = CreateTemporaryDirectory("range-overlap-mismatch");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                previousPayload,
                ResourceIdentity(strongETag: null));
            using var handler = new RangePayloadHandler(currentPayload, entityTag: null);
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 2,
                segmentSize: 4);

            await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                currentPayload.Length,
                TestContext.Current.CancellationToken));

            Assert.Equal([(0L, 3L)], handler.ChunkRanges);
            Assert.True(File.Exists($"{target}.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ConflictingOverlapValidatorRejectsPartialWhenProbeHasNoValidator()
    {
        var payload = CreatePayload(12);
        var directory = CreateTemporaryDirectory("range-overlap-validator-mismatch");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                payload,
                ResourceIdentity("\"resource-v1\""));
            using var handler = new RangePayloadHandler(
                payload,
                entityTag: null,
                overlapEntityTag: "\"resource-v2\"");
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken));

            Assert.Equal([(0L, 3L)], handler.ChunkRanges);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ChangedResourceScopeUsesOverlapBeforeResuming()
    {
        var payload = CreatePayload(12);
        var previousAddress = new Uri("https://previous-media.invalid/file");
        var directory = CreateTemporaryDirectory("range-resource-scope-change");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                payload,
                ResourceIdentity("\"resource-v1\"", previousAddress));
            using var handler = new RangePayloadHandler(payload);
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(
                [(0L, 3L), (4L, 7L), (8L, 11L)],
                handler.ChunkRanges.OrderBy(static range => range.Start).ToArray());
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MatchingStrongLastModifiedResumesOnlyMissingRangeBytes()
    {
        var payload = CreatePayload(12);
        var lastModified = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var responseDate = lastModified.AddMinutes(1);
        var directory = CreateTemporaryDirectory("range-last-modified-resume");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using (var firstHandler = new RangePayloadHandler(
                payload,
                failOnceAtStart: 4,
                failureBytes: 2,
                entityTag: null,
                lastModified: lastModified,
                responseDate: responseDate))
            using (var firstAttempt = CreateDownloader(
                firstHandler,
                parallelCount: 1,
                segmentSize: 4))
            {
                await Assert.ThrowsAsync<HttpIOException>(() => firstAttempt.DownloadAsync(
                    target,
                    payload.Length,
                    TestContext.Current.CancellationToken));
            }

            using var secondHandler = new RangePayloadHandler(
                payload,
                entityTag: null,
                lastModified: lastModified,
                responseDate: responseDate);
            using var secondAttempt = CreateDownloader(
                secondHandler,
                parallelCount: 1,
                segmentSize: 4);

            await secondAttempt.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.DoesNotContain(secondHandler.ChunkRanges, range => range.Start is 0 or 4);
            Assert.Contains(secondHandler.ChunkRanges, range => range == (6L, 7L));
            Assert.All(
                secondHandler.IfRangeValues,
                value => Assert.Equal(lastModified.ToString("R"), value));
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MatchingStrongEntityTagOverridesLastModifiedDriftWhenResuming()
    {
        var payload = CreatePayload(12);
        var previousLastModified = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var currentLastModified = previousLastModified.AddMinutes(1);
        var directory = CreateTemporaryDirectory("range-etag-precedence");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using (var firstHandler = new RangePayloadHandler(
                payload,
                failOnceAtStart: 4,
                failureBytes: 2,
                lastModified: previousLastModified,
                responseDate: previousLastModified.AddMinutes(1)))
            using (var firstAttempt = CreateDownloader(
                firstHandler,
                parallelCount: 1,
                segmentSize: 4))
            {
                await Assert.ThrowsAsync<HttpIOException>(() => firstAttempt.DownloadAsync(
                    target,
                    payload.Length,
                    TestContext.Current.CancellationToken));
            }

            using var secondHandler = new RangePayloadHandler(
                payload,
                lastModified: currentLastModified,
                responseDate: currentLastModified.AddMinutes(1));
            using var secondAttempt = CreateDownloader(
                secondHandler,
                parallelCount: 1,
                segmentSize: 4);

            await secondAttempt.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.DoesNotContain(secondHandler.ChunkRanges, range => range.Start is 0 or 4);
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LastModifiedInsideClockSkewWindowIsNotUsedAsStrongValidator()
    {
        var lastModified = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        using var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent([0])
        };
        response.Content.Headers.LastModified = lastModified;
        response.Headers.Date = lastModified.AddSeconds(59);

        var identity = BuiltinRangeResourceIdentity.Create(MediaAddress, response);

        Assert.Null(identity.LastModified);
        Assert.Null(identity.IfRangeValue);
    }

    [Fact]
    public async Task ChangedChunkEntityTagIsRejectedWhenServerIgnoresIfRange()
    {
        var payload = CreatePayload(12);
        using var handler = new RangePayloadHandler(
            payload,
            entityTag: "\"resource-v1\"",
            chunkEntityTag: "\"resource-v2\"");
        var directory = CreateTemporaryDirectory("range-if-range-ignored");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            var exception = await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken));

            var diagnostic = exception.FormatDiagnostic();
            Assert.Contains("validation=ChunkIdentityMismatch", diagnostic, StringComparison.Ordinal);
            Assert.Contains("httpStatus=206", diagnostic, StringComparison.Ordinal);
            Assert.Contains("etagComparison=Mismatch", diagnostic, StringComparison.Ordinal);
            Assert.Contains("lastModifiedComparison=Unavailable", diagnostic, StringComparison.Ordinal);
            Assert.Equal([(0L, 3L)], handler.ChunkRanges);
            Assert.Equal(["\"resource-v1\""], handler.IfRangeValues);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ChangedLastModifiedReportsTheValidatorThatRejectedTheFirstChunk()
    {
        var payload = CreatePayload(12);
        var modified = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        using var handler = new RangePayloadHandler(payload, entityTag: null,
            lastModified: modified, responseDate: modified.AddHours(1),
            chunkLastModified: modified.AddSeconds(1));
        var directory = CreateTemporaryDirectory("range-last-modified-diagnostic");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(handler, parallelCount: 1, segmentSize: 4);

            var exception = await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target, payload.Length, TestContext.Current.CancellationToken));

            var diagnostic = exception.FormatDiagnostic();
            Assert.Contains("validation=ChunkIdentityMismatch", diagnostic, StringComparison.Ordinal);
            Assert.Contains("etagComparison=Unavailable", diagnostic, StringComparison.Ordinal);
            Assert.Contains("lastModifiedComparison=Mismatch", diagnostic, StringComparison.Ordinal);
            Assert.Contains("identityComparison=Mismatch", diagnostic, StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task OverlapVerifiedResumeAllowsLaterResponsesWithoutValidators()
    {
        var payload = CreatePayload(12);
        var previousAddress = new Uri("https://previous-media.invalid/file");
        var directory = CreateTemporaryDirectory("range-if-range-omitted-validator");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                payload,
                ResourceIdentity("\"resource-v1\"", previousAddress));
            using var handler = new RangePayloadHandler(
                payload,
                omitChunkValidators: true);
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            await downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken);

            Assert.Equal(
                [(0L, 3L), (4L, 7L), (8L, 11L)],
                handler.ChunkRanges.OrderBy(static range => range.Start).ToArray());
            Assert.Equal(payload, await File.ReadAllBytesAsync(
                target,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task OverlapVerifiedResumeRejectsConflictingLaterValidator()
    {
        var payload = CreatePayload(12);
        var previousAddress = new Uri("https://previous-media.invalid/file");
        var directory = CreateTemporaryDirectory("range-overlap-later-validator-mismatch");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            await WritePartialAsync(
                target,
                payload,
                ResourceIdentity("\"resource-v1\"", previousAddress));
            using var handler = new RangePayloadHandler(
                payload,
                chunkEntityTag: "\"resource-v2\"",
                overlapEntityTag: "\"resource-v1\"");
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            await Assert.ThrowsAsync<BuiltinResumeRejectedException>(() => downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken));

            Assert.Equal([(0L, 3L), (4L, 7L)], handler.ChunkRanges);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task BodyWithoutDataTriggersBoundedTransientFailure()
    {
        var payload = CreatePayload(4);
        using var handler = new RangePayloadHandler(payload, stallAtStart: 0);
        var directory = CreateTemporaryDirectory("range-stall");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4,
                readStallTimeout: TimeSpan.FromMilliseconds(50));

            var error = await Assert.ThrowsAsync<TimeoutException>(() => downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken));
            var classified = BuiltinTransferBackend.ClassifyFailure(
                error,
                reportedCanceled: false);

            Assert.Equal(DownloadTransferFailureKind.TransientNetwork, classified.FailureKind);
            Assert.True(File.Exists($"{target}.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ResponseHeadersWithoutDataTriggerBoundedTransientFailure(
        int stalledRequest)
    {
        var payload = CreatePayload(4);
        using var handler = new RangePayloadHandler(
            payload,
            stallBeforeHeadersAtRequest: stalledRequest);
        var directory = CreateTemporaryDirectory("range-header-stall");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4,
                readStallTimeout: TimeSpan.FromMilliseconds(50));

            var error = await Assert.ThrowsAsync<TimeoutException>(() => downloader.DownloadAsync(
                target,
                payload.Length,
                TestContext.Current.CancellationToken));
            var classified = BuiltinTransferBackend.ClassifyFailure(
                error,
                reportedCanceled: false);

            Assert.Equal(DownloadTransferFailureKind.TransientNetwork, classified.FailureKind);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MissingResponseLengthIsAProtocolFailureInsteadOfADiskFailure()
    {
        using var handler = new UnknownLengthHandler();
        var directory = CreateTemporaryDirectory("range-missing-length");
        var target = Path.Combine(directory, "media.bin");
        try
        {
            using var downloader = CreateDownloader(
                handler,
                parallelCount: 1,
                segmentSize: 4);

            var error = await Assert.ThrowsAsync<HttpIOException>(() => downloader.DownloadAsync(
                target,
                expectedBytes: 0,
                cancellationToken: TestContext.Current.CancellationToken));
            var classified = BuiltinTransferBackend.ClassifyFailure(
                error,
                reportedCanceled: false);

            Assert.Equal(DownloadTransferFailureKind.TransientNetwork, classified.FailureKind);
            Assert.Equal(HttpRequestError.InvalidResponse, error.HttpRequestError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static BuiltinRangeDownloader CreateDownloader(
        HttpMessageHandler handler,
        int parallelCount,
        long segmentSize,
        TimeSpan? readStallTimeout = null,
        Uri? address = null,
        DownloadBandwidthLimiter.TransferLease? bandwidthLimiter = null,
        Action<int>? planCreated = null,
        ILogger? logger = null,
        Action<long, long>? progress = null,
        BuiltinRangeOpening? opening = null,
        AdaptiveDownloadSession? adaptiveSession = null)
    {
        return new BuiltinRangeDownloader(
            handler,
            address ?? MediaAddress,
            new DownloadRequestHeaders(
                ["Origin: https://www.bilibili.com", "Referer: https://www.bilibili.com"],
                "DownKyi-Test",
                CarriesCredentials: false),
            parallelCount,
            progress ?? (static (_, _) => { }),
            logger ?? NullLogger.Instance,
            segmentSize,
            readStallTimeout,
            disposeHandler: false,
            bandwidthLimiter: bandwidthLimiter,
            planCreated: planCreated,
            opening: opening,
            adaptiveSession: adaptiveSession);
    }

    private static byte[] CreatePayload(int length) =>
        Enumerable.Range(0, length).Select(static value => checked((byte)value)).ToArray();

    private sealed class AdvancingTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan elapsed)
        {
            _utcNow += elapsed;
            _timestamp += elapsed.Ticks;
        }
    }

    private static readonly Uri MediaAddress = new("https://media.invalid/file");

    private static object ResourceIdentity(string? strongETag, Uri? address = null) =>
        new
        {
            AddressHash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes((address ?? MediaAddress).AbsoluteUri))),
            StrongETag = strongETag,
            LastModified = (DateTimeOffset?)null
        };

    private static async Task WritePartialAsync(
        string target,
        byte[] payload,
        object? resourceIdentity,
        int secondChunkPosition = 0,
        int thirdChunkPosition = 0)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            TotalFileSize = payload.Length,
            Chunks = new[]
            {
                new { Start = 0, End = 3, Position = 4 },
                new { Start = 4, End = 7, Position = secondChunkPosition },
                new { Start = 8, End = 11, Position = thirdChunkPosition }
            },
            ResourceIdentity = resourceIdentity
        });
        var stream = new FileStream(
            $"{target}.download",
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.Asynchronous);
        await using (var streamLifetime = stream.ConfigureAwait(false))
        {
            stream.SetLength(payload.Length);
            await stream.WriteAsync(
                payload.AsMemory(0, 4 + secondChunkPosition),
                TestContext.Current.CancellationToken).ConfigureAwait(false);
            if (thirdChunkPosition > 0)
            {
                stream.Position = 8;
                await stream.WriteAsync(
                    payload.AsMemory(8, thirdChunkPosition),
                    TestContext.Current.CancellationToken).ConfigureAwait(false);
            }

            stream.Position = payload.Length;
            await stream.WriteAsync(
                metadata,
                TestContext.Current.CancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WriteSingleChunkPartialAsync(
        string target,
        byte[] payload,
        object? resourceIdentity,
        int retainedLength)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            TotalFileSize = payload.Length,
            Chunks = new[]
            {
                new { Start = 0, End = payload.Length - 1, Position = retainedLength }
            },
            ResourceIdentity = resourceIdentity
        });
        var stream = new FileStream(
            $"{target}.download",
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.Asynchronous);
        await using (var streamLifetime = stream.ConfigureAwait(false))
        {
            stream.SetLength(payload.Length);
            await stream.WriteAsync(
                payload.AsMemory(0, retainedLength),
                TestContext.Current.CancellationToken).ConfigureAwait(false);
            stream.Position = payload.Length;
            await stream.WriteAsync(
                metadata,
                TestContext.Current.CancellationToken).ConfigureAwait(false);
        }
    }

    private static string CreateTemporaryDirectory(string purpose)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-{purpose}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class RangePayloadHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;
        private readonly int? _failOnceAtStart;
        private readonly int _failureBytes;
        private readonly ConcurrentQueue<(long Start, long End)> _chunkRanges = new();
        private readonly ConcurrentQueue<string?> _ifRangeValues = new();
        private readonly ConcurrentReadGate? _readGate;
        private readonly int? _stallAtStart;
        private readonly int? _stallBeforeHeadersAtRequest;
        private readonly string? _entityTag;
        private readonly string? _chunkEntityTag;
        private readonly string? _overlapEntityTag;
        private readonly bool _omitChunkValidators;
        private readonly DateTimeOffset? _lastModified;
        private readonly DateTimeOffset? _responseDate;
        private readonly DateTimeOffset? _chunkLastModified;
        private int _failureReturned;
        private int _requests;

        public RangePayloadHandler(
            byte[] payload,
            int requiredConcurrentReads = 0,
            int? failOnceAtStart = null,
            int failureBytes = 0,
            int? stallAtStart = null,
            int? stallBeforeHeadersAtRequest = null,
            string? entityTag = "\"resource-v1\"",
            string? chunkEntityTag = null,
            string? overlapEntityTag = null,
            bool omitChunkValidators = false,
            DateTimeOffset? lastModified = null,
            DateTimeOffset? responseDate = null,
            DateTimeOffset? chunkLastModified = null)
        {
            _payload = payload ?? throw new ArgumentNullException(nameof(payload));
            _failOnceAtStart = failOnceAtStart;
            _failureBytes = failureBytes;
            _stallAtStart = stallAtStart;
            _stallBeforeHeadersAtRequest = stallBeforeHeadersAtRequest;
            _entityTag = entityTag;
            _chunkEntityTag = chunkEntityTag;
            _overlapEntityTag = overlapEntityTag;
            _omitChunkValidators = omitChunkValidators;
            _lastModified = lastModified;
            _responseDate = responseDate;
            _chunkLastModified = chunkLastModified;
            if (requiredConcurrentReads > 0)
            {
                _readGate = new ConcurrentReadGate(requiredConcurrentReads);
            }
        }

        public bool ClampRangeEnd { get; init; }

        public (long Start, long End)[] ChunkRanges =>
            _chunkRanges.ToArray();

        public int Probes => Volatile.Read(ref _requests) - _chunkRanges.Count;

        public IReadOnlyCollection<string?> IfRangeValues => _ifRangeValues.ToArray();

        public int MaximumConcurrentReads => _readGate?.MaximumConcurrentReads ?? 0;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _requests) == _stallBeforeHeadersAtRequest)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                    .ConfigureAwait(false);
            }

            var range = Assert.Single(request.Headers.Range?.Ranges ?? []);
            var start = range.From ?? 0;
            var end = range.To ?? (_payload.LongLength - 1);
            if (ClampRangeEnd) end = Math.Min(end, _payload.LongLength - 1);
            var isProbe = start == 0 && end == 0;
            if (!isProbe)
            {
                _chunkRanges.Enqueue((start, end));
                _ifRangeValues.Enqueue(
                    request.Headers.TryGetValues("If-Range", out var values)
                        ? values.Single()
                        : null);
            }

            Stream contentStream;
            var declaredLength = checked((int)(end - start + 1));
            if (!isProbe && _stallAtStart == start)
            {
                contentStream = new StallingStream();
            }
            else
            {
                var actualLength = declaredLength;
                if (!isProbe
                    && _failOnceAtStart == start
                    && Interlocked.Exchange(ref _failureReturned, 1) == 0)
                {
                    actualLength = Math.Min(_failureBytes, declaredLength);
                }

                var body = _payload.AsMemory(checked((int)start), actualLength).ToArray();
                contentStream = new MemoryStream(body, writable: false);
                if (!isProbe && _readGate != null)
                {
                    contentStream = new GatedReadStream(contentStream, _readGate);
                }
            }

            var content = new StreamContent(contentStream);
            content.Headers.ContentLength = declaredLength;
            content.Headers.ContentRange = new ContentRangeHeaderValue(
                start,
                end,
                _payload.LongLength);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = content,
                RequestMessage = request
            };
            var entityTag = GetEntityTag(isProbe, start);
            if (entityTag != null)
            {
                response.Headers.ETag = EntityTagHeaderValue.Parse(entityTag);
            }
            if (_lastModified != null && (isProbe || !_omitChunkValidators))
            {
                response.Content.Headers.LastModified = isProbe ? _lastModified : _chunkLastModified ?? _lastModified;
            }
            if (_responseDate != null)
            {
                response.Headers.Date = _responseDate;
            }

            return response;
        }

        private string? GetEntityTag(bool isProbe, long start)
        {
            if (isProbe)
            {
                return _entityTag;
            }

            if (start == 0 && _overlapEntityTag != null)
            {
                return _overlapEntityTag;
            }

            return _omitChunkValidators ? null : _chunkEntityTag ?? _entityTag;
        }
    }

    private sealed class UnexpectedRequestHandler : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromException<HttpResponseMessage>(
                new InvalidOperationException("The completed target must not be downloaded again."));
        }
    }

    private sealed class RangeRejectedThenSequentialPayloadHandler(
        byte[] payload,
        int? sequentialBodyLength = null,
        bool sequentialDeclaresLength = true,
        string? entityTag = null,
        string? rejectedEntityTag = null,
        Action<HttpResponseMessage>? rejectedResponseMutation = null)
        : HttpMessageHandler
    {
        private int _rangeRequests;
        private int _sequentialRequests;

        public int RangeRequests => Volatile.Read(ref _rangeRequests);

        public int SequentialRequests => Volatile.Read(ref _sequentialRequests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Headers.Range == null)
            {
                Interlocked.Increment(ref _sequentialRequests);
                var bodyLength = sequentialBodyLength ?? payload.Length;
                var content = new StreamContent(new MemoryStream(
                    payload.AsMemory(0, bodyLength).ToArray(),
                    writable: false));
                if (sequentialDeclaresLength)
                {
                    content.Headers.ContentLength = payload.LongLength;
                }

                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = content,
                    RequestMessage = request
                };
                if (entityTag != null)
                {
                    response.Headers.ETag = EntityTagHeaderValue.Parse(entityTag);
                }

                return Task.FromResult(response);
            }

            Interlocked.Increment(ref _rangeRequests);
            var range = Assert.Single(request.Headers.Range.Ranges);
            var start = range.From ?? 0;
            var end = range.To ?? (payload.LongLength - 1);
            if (start == 0 && end == 0)
            {
                var content = new ByteArrayContent([payload[0]]);
                content.Headers.ContentRange = new ContentRangeHeaderValue(
                    0,
                    0,
                    payload.LongLength);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = content,
                    RequestMessage = request
                };
                if (entityTag != null)
                {
                    response.Headers.ETag = EntityTagHeaderValue.Parse(entityTag);
                }

                return Task.FromResult(response);
            }

            var rejectedResponse = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
                RequestMessage = request
            };
            var responseEntityTag = rejectedEntityTag ?? entityTag;
            if (responseEntityTag != null)
            {
                rejectedResponse.Headers.ETag = EntityTagHeaderValue.Parse(responseEntityTag);
            }

            rejectedResponseMutation?.Invoke(rejectedResponse);
            return Task.FromResult(rejectedResponse);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();
        public IReadOnlyCollection<string> Warnings => _warnings.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed class NonRangePayloadHandler(byte[] payload) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _requests);
            var content = new ByteArrayContent(payload);
            content.Headers.ContentLength = payload.LongLength;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
                RequestMessage = request
            });
        }
    }

    private sealed class UnknownLengthHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new UnknownLengthContent(),
                RequestMessage = request
            });
        }
    }

    private sealed class UnknownLengthContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ConcurrentReadGate(int requiredConcurrentReads)
    {
        private readonly TaskCompletionSource _ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _activeReads;
        private int _maximumConcurrentReads;

        public int MaximumConcurrentReads => Volatile.Read(ref _maximumConcurrentReads);

        public async Task EnterAsync(CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _activeReads);
            UpdateMaximum(active);
            if (active >= requiredConcurrentReads)
            {
                _ready.TrySetResult();
            }

            await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public void Exit() => Interlocked.Decrement(ref _activeReads);

        private void UpdateMaximum(int active)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maximumConcurrentReads);
                if (active <= current
                    || Interlocked.CompareExchange(
                        ref _maximumConcurrentReads,
                        active,
                        current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class GatedReadStream(Stream inner, ConcurrentReadGate gate) : Stream
    {
        private int _entered;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _entered, 1) == 0)
            {
                await gate.EnterAsync(cancellationToken).ConfigureAwait(false);
            }

            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                if (Interlocked.Exchange(ref _entered, 0) != 0)
                {
                    gate.Exit();
                }
            }

            base.Dispose(disposing);
        }
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
