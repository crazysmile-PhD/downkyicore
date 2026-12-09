using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using DownKyi.Utils;

namespace DownKyi.Services.Download;

internal enum BuiltinResumeValidation
{
    Unknown,
    ProbeContentRangeInvalid,
    ProbeLengthMismatch,
    SequentialStatusInvalid,
    SequentialLengthMismatch,
    SequentialBodyTooLong,
    CheckpointMetadataLengthInvalid,
    CheckpointJsonInvalid,
    CheckpointDocumentMissing,
    CheckpointLengthMismatch,
    CheckpointChunksMissing,
    CheckpointChunkMissing,
    CheckpointChunkStartMismatch,
    CheckpointChunkEndInvalid,
    CheckpointChunkPositionInvalid,
    CheckpointCoverageIncomplete,
    ResumeRangesUnsupported,
    ResumeIdentityMismatch,
    RetainedIdentityMismatch,
    RetainedBytesMismatch,
    SpeculativeIdentityUnconfirmed,
    CompletedLengthMismatch,
    CompletedIntegrityInvalid,
    ChunkIdentityUnconfirmed,
    ChunkStatusInvalid,
    ChunkContentRangeInvalid,
    ChunkLengthMismatch,
    ChunkIdentityMismatch,
    RangeNotSatisfiable
}

internal sealed record BuiltinResumeRejectionDiagnostic(BuiltinResumeValidation Validation)
{
    public long? ExpectedBytes { get; init; }
    public long? ActualBytes { get; init; }
    public long? RequestStart { get; init; }
    public long? RequestEnd { get; init; }
    public long? ExpectedResponseBytes { get; init; }
    public long? RetainedBytes { get; init; }
    public long? MetadataBytes { get; init; }
    public long? MismatchBlockStart { get; init; }
    public long? ComparedBytes { get; init; }
    public bool? RangesSupported { get; init; }
    public int? ChunkIndex { get; init; }
    public int? ChunkCount { get; init; }
    public long? ChunkStart { get; init; }
    public long? ExpectedChunkStart { get; init; }
    public long? ChunkEnd { get; init; }
    public long? ChunkPosition { get; init; }
    public int? HttpStatus { get; init; }
    public bool? ContentRangePresent { get; init; }
    public bool? RangeUnitIsBytes { get; init; }
    public long? ResponseStart { get; init; }
    public long? ResponseEnd { get; init; }
    public long? ResponseTotalBytes { get; init; }
    public long? ResponseContentLength { get; init; }
    public bool? ExpectedStrongETagPresent { get; init; }
    public bool? ResponseStrongETagPresent { get; init; }
    public bool? ResponseWeakETagPresent { get; init; }
    public bool? ExpectedStrongLastModifiedPresent { get; init; }
    public bool? ResponseStrongLastModifiedPresent { get; init; }
    public bool? LastModifiedHeaderPresent { get; init; }
    public bool? ResponseDatePresent { get; init; }
    public BuiltinRangeContinuity? ETagComparison { get; init; }
    public BuiltinRangeContinuity? LastModifiedComparison { get; init; }
    public BuiltinRangeContinuity? AddressComparison { get; init; }
    public BuiltinRangeContinuity? IdentityComparison { get; init; }

    public bool RequiresDifferentSource => Validation is BuiltinResumeValidation.ProbeLengthMismatch
        or BuiltinResumeValidation.SequentialLengthMismatch or BuiltinResumeValidation.SequentialStatusInvalid
        or BuiltinResumeValidation.SequentialBodyTooLong or BuiltinResumeValidation.ChunkIdentityMismatch
        or BuiltinResumeValidation.ChunkIdentityUnconfirmed or BuiltinResumeValidation.SpeculativeIdentityUnconfirmed;

    public string Describe(string reason) => Validation switch
    {
        BuiltinResumeValidation.ProbeLengthMismatch or BuiltinResumeValidation.SequentialLengthMismatch =>
            DictionaryResource.Format("DownloadSourceLengthMismatch", "Expected {0} bytes, but the source reported {1} bytes.", ExpectedBytes, ActualBytes),
        BuiltinResumeValidation.SequentialBodyTooLong =>
            DictionaryResource.Format("DownloadSourceTooLong", "Expected {0} bytes, but received at least {1} bytes.", ExpectedBytes, ActualBytes),
        BuiltinResumeValidation.SequentialStatusInvalid =>
            DictionaryResource.Format("DownloadSequentialStatus", "The source returned HTTP {0} when a complete file (HTTP 200) was requested.", HttpStatus),
        BuiltinResumeValidation.CompletedLengthMismatch or BuiltinResumeValidation.CheckpointLengthMismatch or BuiltinResumeValidation.CheckpointCoverageIncomplete =>
            DictionaryResource.Format("DownloadLocalLengthMismatch", "Expected {0} bytes, but the local file or checkpoint records {1} bytes.", ExpectedBytes, ActualBytes),
        BuiltinResumeValidation.RetainedBytesMismatch =>
            DictionaryResource.Format("DownloadRetainedMismatch", "The saved data differs from the source in the block starting at byte {0} ({1} bytes checked).", MismatchBlockStart, ComparedBytes),
        BuiltinResumeValidation.ChunkIdentityMismatch or BuiltinResumeValidation.ChunkIdentityUnconfirmed
            or BuiltinResumeValidation.ResumeIdentityMismatch or BuiltinResumeValidation.RetainedIdentityMismatch
            or BuiltinResumeValidation.SpeculativeIdentityUnconfirmed =>
            DictionaryResource.Format("DownloadSourceIdentityMismatch", "Could not confirm the same media version. ETag: {0}, Last-Modified: {1}.",
                ETagComparison ?? BuiltinRangeContinuity.Unavailable, LastModifiedComparison ?? BuiltinRangeContinuity.Unavailable),
        BuiltinResumeValidation.Unknown => DictionaryResource.GetString("DownloadResumeUnknown", "The source or local file could not be resumed."),
        _ => $"{reason} ({Validation})"
    };

    public static BuiltinResumeRejectionDiagnostic FromResponse(
        BuiltinResumeValidation validation,
        HttpResponseMessage response,
        long? requestStart = null,
        long? requestEnd = null,
        long? expectedBytes = null,
        BuiltinRangeResourceIdentity? expectedIdentity = null,
        BuiltinRangeResourceIdentity? responseIdentity = null)
    {
        var range = response.Content.Headers.ContentRange;
        return new BuiltinResumeRejectionDiagnostic(validation)
        {
            RequestStart = requestStart,
            RequestEnd = requestEnd,
            ExpectedBytes = expectedBytes,
            ExpectedResponseBytes = requestStart.HasValue && requestEnd.HasValue
                ? checked(requestEnd.Value - requestStart.Value + 1) : null,
            HttpStatus = (int)response.StatusCode,
            ContentRangePresent = range != null,
            RangeUnitIsBytes = range == null ? null :
                string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase),
            ResponseStart = range?.From,
            ResponseEnd = range?.To,
            ResponseTotalBytes = range?.Length,
            ResponseContentLength = response.Content.Headers.ContentLength,
            ResponseStrongETagPresent = response.Headers.ETag is { IsWeak: false },
            ResponseWeakETagPresent = response.Headers.ETag?.IsWeak == true,
            LastModifiedHeaderPresent = response.Content.Headers.LastModified != null,
            ResponseDatePresent = response.Headers.Date != null
        }.WithIdentity(expectedIdentity, responseIdentity);
    }

    public BuiltinResumeRejectionDiagnostic WithIdentity(
        BuiltinRangeResourceIdentity? expected,
        BuiltinRangeResourceIdentity? actual) => expected == null && actual == null ? this : this with
        {
            ExpectedStrongETagPresent = expected?.StrongETag != null,
            ResponseStrongETagPresent = actual?.StrongETag != null,
            ExpectedStrongLastModifiedPresent = expected?.LastModified != null,
            ResponseStrongLastModifiedPresent = actual?.LastModified != null,
            ETagComparison = expected?.StrongETag is { } expectedTag && actual?.StrongETag is { } actualTag
                ? (string.Equals(expectedTag, actualTag, StringComparison.Ordinal)
                    ? BuiltinRangeContinuity.Match : BuiltinRangeContinuity.Mismatch)
                : BuiltinRangeContinuity.Unavailable,
            LastModifiedComparison = expected?.LastModified is { } expectedDate && actual?.LastModified is { } actualDate
                ? (expectedDate == actualDate ? BuiltinRangeContinuity.Match : BuiltinRangeContinuity.Mismatch)
                : BuiltinRangeContinuity.Unavailable,
            AddressComparison = expected?.AddressHash is { } expectedAddress && actual?.AddressHash is { } actualAddress
                ? (string.Equals(expectedAddress, actualAddress, StringComparison.Ordinal)
                    ? BuiltinRangeContinuity.Match : BuiltinRangeContinuity.Mismatch)
                : BuiltinRangeContinuity.Unavailable,
            IdentityComparison = expected != null && actual != null
                ? expected.CompareContinuity(actual) : BuiltinRangeContinuity.Unavailable
        };

    public string Format()
    {
        var result = new StringBuilder($"validation={Validation}");
        Append(result, "expectedBytes", ExpectedBytes);
        Append(result, "actualBytes", ActualBytes);
        Append(result, "requestStart", RequestStart);
        Append(result, "requestEnd", RequestEnd);
        Append(result, "expectedResponseBytes", ExpectedResponseBytes);
        Append(result, "retainedBytes", RetainedBytes);
        Append(result, "metadataBytes", MetadataBytes);
        Append(result, "mismatchBlockStart", MismatchBlockStart);
        Append(result, "comparedBytes", ComparedBytes);
        Append(result, "rangesSupported", RangesSupported);
        Append(result, "chunkIndex", ChunkIndex);
        Append(result, "chunkCount", ChunkCount);
        Append(result, "chunkStart", ChunkStart);
        Append(result, "expectedChunkStart", ExpectedChunkStart);
        Append(result, "chunkEnd", ChunkEnd);
        Append(result, "chunkPosition", ChunkPosition);
        Append(result, "httpStatus", HttpStatus);
        Append(result, "contentRangePresent", ContentRangePresent);
        Append(result, "rangeUnitIsBytes", RangeUnitIsBytes);
        Append(result, "responseStart", ResponseStart);
        Append(result, "responseEnd", ResponseEnd);
        Append(result, "responseTotalBytes", ResponseTotalBytes);
        Append(result, "responseContentLength", ResponseContentLength);
        Append(result, "expectedStrongETagPresent", ExpectedStrongETagPresent);
        Append(result, "responseStrongETagPresent", ResponseStrongETagPresent);
        Append(result, "responseWeakETagPresent", ResponseWeakETagPresent);
        Append(result, "expectedStrongLastModifiedPresent", ExpectedStrongLastModifiedPresent);
        Append(result, "responseStrongLastModifiedPresent", ResponseStrongLastModifiedPresent);
        Append(result, "lastModifiedHeaderPresent", LastModifiedHeaderPresent);
        Append(result, "responseDatePresent", ResponseDatePresent);
        Append(result, "etagComparison", ETagComparison);
        Append(result, "lastModifiedComparison", LastModifiedComparison);
        Append(result, "addressComparison", AddressComparison);
        Append(result, "identityComparison", IdentityComparison);
        return result.ToString();
    }

    private static void Append(StringBuilder result, string name, object? value)
    {
        if (value != null)
        {
            result.Append("; ").Append(name).Append('=')
                .Append(Convert.ToString(value, CultureInfo.InvariantCulture));
        }
    }
}
