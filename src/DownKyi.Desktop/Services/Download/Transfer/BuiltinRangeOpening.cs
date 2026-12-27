using System;
using System.IO;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Infrastructure.Downloads;

namespace DownKyi.Services.Download;

internal sealed class BuiltinRangeOpening : IAsyncDisposable
{
    private BuiltinRangeOpening(DownloadOpeningRange? range) => Range = range;

    public DownloadOpeningRange? Range { get; }
    public FileStream? Storage { get; private init; }
    public (BuiltinRangeChunk[] Chunks, BuiltinRangeResourceIdentity? Identity)? Checkpoint { get; private init; }

    public static async ValueTask<BuiltinRangeOpening> PrepareAsync(
        string targetFile, string address, long length, int parallelCount, CancellationToken token,
        long? resumeLengthHint = null, long? initialSegmentBytes = null)
    {
        if (length == 1 || (length == 0 && File.Exists(targetFile))) return new BuiltinRangeOpening(null);
        token.ThrowIfCancellationRequested();
        var partial = targetFile + ".download";
        if (!File.Exists(partial))
        {
            var size = length == 0
                ? (parallelCount == 1 ? BuiltinRangeDownloader.DefaultSegmentSize : 256 * 1024)
                : BuiltinRangeDownloader.CalculateAdaptiveSegmentSize(
                    length, parallelCount, BuiltinRangeDownloader.DefaultSegmentSize);
            if (initialSegmentBytes.HasValue) size = Math.Min(initialSegmentBytes.Value, size);
            return new BuiltinRangeOpening(size <= 1 ? null : new DownloadOpeningRange(0, size - 1, length, null));
        }

        if (length == 0) length = resumeLengthHint.GetValueOrDefault();
        if (length <= 1) return new BuiltinRangeOpening(null);

        // Keep the same exclusive writer from checkpoint validation through the last write.
        FileStream? storage = BuiltinRangeDownloader.OpenStorage(partial, resume: true);
        try
        {
            var checkpoint = await BuiltinRangeCheckpoint.ReadAsync(storage, length, token).ConfigureAwait(false);
            var chunk = Array.Find(checkpoint.Chunks, static c => !c.IsComplete);
            var identity = checkpoint.Identity;
            DownloadOpeningRange? range = null;
            if (chunk != null && chunk.End > chunk.Start + chunk.Position &&
                chunk.End - chunk.Start - chunk.Position + 1 <= (initialSegmentBytes ?? BuiltinRangeDownloader.DefaultSegmentSize) &&
                identity?.StrongETag is { } tag &&
                EntityTagHeaderValue.TryParse(tag, out var validator) &&
                !validator.IsWeak && validator.Tag != "*" && validator.Tag == tag &&
                Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
                identity.AddressHash == BuiltinRangeResourceIdentity.HashAddress(uri))
            {
                range = new DownloadOpeningRange(chunk.Start + chunk.Position, chunk.End, length, validator);
            }

            var opening = new BuiltinRangeOpening(range) { Storage = storage, Checkpoint = checkpoint };
            storage = null;
            return opening;
        }
        catch (BuiltinResumeRejectedException)
        {
            // A refreshed source may have changed length. Check it before classifying the local file.
            return new BuiltinRangeOpening(null);
        }
        finally
        {
            if (storage != null) await storage.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Range?.Dispose();
        if (Storage != null) await Storage.DisposeAsync().ConfigureAwait(false);
    }
}
