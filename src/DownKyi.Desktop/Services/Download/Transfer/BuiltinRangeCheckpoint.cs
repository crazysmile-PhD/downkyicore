using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DownKyi.Services.Download;

internal static class BuiltinRangeCheckpoint
{
    private const int MaximumMetadataBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static async Task<(BuiltinRangeChunk[] Chunks, BuiltinRangeResourceIdentity? Identity)> ReadAsync(
        FileStream storage, long totalBytes, CancellationToken cancellationToken)
    {
        var metadataLength = storage.Length - totalBytes;
        if (metadataLength <= 0 || metadataLength > MaximumMetadataBytes)
        {
            throw new BuiltinResumeRejectedException(
                "The built-in partial file has no valid resume metadata.",
                new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.CheckpointMetadataLengthInvalid)
                {
                    ExpectedBytes = totalBytes,
                    ActualBytes = storage.Length,
                    MetadataBytes = metadataLength
                });
        }

        var metadata = new byte[checked((int)metadataLength)];
        storage.Position = totalBytes;
        await storage.ReadExactlyAsync(metadata, cancellationToken).ConfigureAwait(false);
        BuiltinRangeResumeDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<BuiltinRangeResumeDocument>(metadata, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new BuiltinResumeRejectedException("The built-in resume metadata is malformed.",
                new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.CheckpointJsonInvalid), exception);
        }

        if (document == null)
        {
            throw new BuiltinResumeRejectedException(
                "The built-in resume metadata does not match the media file.",
                new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.CheckpointDocumentMissing));
        }

        if (document.TotalFileSize != totalBytes)
        {
            throw new BuiltinResumeRejectedException(
                "The built-in resume metadata does not match the media file.",
                new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.CheckpointLengthMismatch)
                {
                    ExpectedBytes = totalBytes,
                    ActualBytes = document.TotalFileSize
                });
        }

        return (ValidateChunks(document.Chunks, totalBytes), document.ResourceIdentity);
    }

    public static async Task WriteAsync(
        FileStream storage, BuiltinRangeResumeState state, CancellationToken cancellationToken)
    {
        var document = new BuiltinRangeResumeDocument(
            state.TotalBytes,
            state.Chunks.Select(static chunk => new BuiltinRangeResumeChunk(
                chunk.Start, chunk.End, chunk.Position)).ToArray(),
            state.ResourceIdentity);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        if (metadata.Length > MaximumMetadataBytes)
        {
            throw new IOException("The built-in resume metadata exceeded its safety limit.");
        }

        await storage.FlushAsync(cancellationToken).ConfigureAwait(false);
        storage.SetLength(state.TotalBytes);
        await RandomAccess.WriteAsync(
            storage.SafeFileHandle, metadata, state.TotalBytes, cancellationToken).ConfigureAwait(false);
        storage.SetLength(checked(state.TotalBytes + metadata.Length));
        await storage.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static BuiltinRangeChunk[] ValidateChunks(
        BuiltinRangeResumeChunk?[]? serializedChunks,
        long totalBytes)
    {
        if (serializedChunks is not { Length: > 0 })
        {
            throw InvalidChunks(new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.CheckpointChunksMissing));
        }

        var validated = new BuiltinRangeChunk[serializedChunks.Length];
        var expectedStart = 0L;
        for (var index = 0; index < serializedChunks.Length; index++)
        {
            var serialized = serializedChunks[index];
            BuiltinResumeRejectionDiagnostic Diagnose(BuiltinResumeValidation validation) => new(validation)
            {
                ExpectedBytes = totalBytes,
                ExpectedChunkStart = expectedStart,
                ChunkIndex = index,
                ChunkCount = serializedChunks.Length,
                ChunkStart = serialized?.Start,
                ChunkEnd = serialized?.End,
                ChunkPosition = serialized?.Position
            };

            if (serialized == null)
            {
                throw InvalidChunks(Diagnose(BuiltinResumeValidation.CheckpointChunkMissing));
            }

            if (serialized.Start != expectedStart)
            {
                throw InvalidChunks(Diagnose(BuiltinResumeValidation.CheckpointChunkStartMismatch));
            }

            if (serialized.End < serialized.Start || serialized.End >= totalBytes)
            {
                throw InvalidChunks(Diagnose(BuiltinResumeValidation.CheckpointChunkEndInvalid));
            }

            var length = checked(serialized.End - serialized.Start + 1);
            if (serialized.Position < 0 || serialized.Position > length)
            {
                throw InvalidChunks(Diagnose(BuiltinResumeValidation.CheckpointChunkPositionInvalid));
            }

            validated[index] = new BuiltinRangeChunk(
                serialized.Start,
                serialized.End,
                serialized.Position);
            expectedStart = checked(serialized.End + 1);
        }

        if (expectedStart != totalBytes)
        {
            throw InvalidChunks(new BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation.CheckpointCoverageIncomplete)
            {
                ExpectedBytes = totalBytes,
                ActualBytes = expectedStart,
                ChunkCount = serializedChunks.Length
            });
        }

        return validated;
    }

    private static BuiltinResumeRejectedException InvalidChunks(BuiltinResumeRejectionDiagnostic diagnostic) =>
        new("The built-in resume metadata does not match the media file.", diagnostic);
}

internal sealed record BuiltinRangeResumeDocument(
    long TotalFileSize,
    BuiltinRangeResumeChunk[] Chunks,
    BuiltinRangeResourceIdentity? ResourceIdentity = null);

internal sealed record BuiltinRangeResumeChunk(long Start, long End, long Position);
