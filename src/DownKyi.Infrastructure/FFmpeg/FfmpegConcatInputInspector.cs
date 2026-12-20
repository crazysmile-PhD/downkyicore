using System.Text.Json;
using System.Text.Json.Serialization;
using DownKyi.Application.Media;
using DownKyi.Infrastructure.Logging;

namespace DownKyi.Infrastructure.FFmpeg;

internal enum FfmpegConcatInputStatus
{
    Compatible,
    RequiresEncoding,
    Failed
}

internal readonly record struct FfmpegConcatInputInspection(
    FfmpegConcatInputStatus Status,
    FfmpegOperationResult? Failure = null);

internal sealed class FfmpegConcatInputInspector(IFfmpegProcessRunner processRunner)
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    private sealed record ProbeFailure([property: JsonPropertyName("code")] int? Code,
        [property: JsonPropertyName("string")] string? Description);
    private static readonly string[] StreamFields =
    [
        "codec_name", "codec_type", "profile", "level", "width", "height", "pix_fmt",
        "sample_aspect_ratio", "field_order", "sample_rate", "channels", "channel_layout",
        "time_base", "extradata_hash"
    ];

    public async Task<FfmpegConcatInputInspection> InspectAsync(
        IReadOnlyList<FfmpegConcatSegment> segments,
        FfmpegEmbeddedAudioMode audioMode,
        CancellationToken cancellationToken)
    {
        if (segments.Any(segment => segment.ExpectedDuration is not { } duration || duration <= TimeSpan.Zero))
        {
            return new(FfmpegConcatInputStatus.RequiresEncoding);
        }

        string[]? reference = null;
        foreach (var segment in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var command = FfmpegCommandFactory.BuildConcatInputProbe(segment.FilePath);
            var probe = await processRunner.RunAsync(command, ProbeTimeout, cancellationToken).ConfigureAwait(false);
            try
            {
                using var document = JsonDocument.Parse(probe.StandardOutput);
                if (!probe.Succeeded)
                {
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        document.RootElement.TryGetProperty("error", out var error) &&
                        error.Deserialize<ProbeFailure>() is { Code: { } number, Description: { Length: > 0 and <= FfmpegDiagnostic.Limit } description })
                    {
                        var detail = new SensitiveDataRedactor().Redact(description);
                        return new(FfmpegConcatInputStatus.Failed,
                            FfmpegOperationResult.Failure($"FFprobe segment {segment.Order}: {detail} ({number}).",
                                FfmpegOperationFailureKind.ProcessFailure) with
                            { ProbeError = new(segment.Order, number, detail) });
                    }
                    return FailedProbe(segment.Order, probe, command.Operation);
                }
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("streams", out var streams) ||
                    streams.ValueKind != JsonValueKind.Array ||
                    streams.EnumerateArray().Any(stream => stream.ValueKind != JsonValueKind.Object))
                {
                    return InvalidOutput($"Segment {segment.Order} inspection returned an invalid stream list.");
                }

                var videos = streams.EnumerateArray()
                    .Where(stream => GetField(stream, "codec_type") == "video").ToArray();
                var audios = streams.EnumerateArray()
                    .Where(stream => GetField(stream, "codec_type") == "audio").ToArray();
                if (videos.Length == 0 || audioMode == FfmpegEmbeddedAudioMode.Required && audios.Length == 0)
                {
                    return InvalidOutput($"Segment {segment.Order} inspection found videoStreams={videos.Length}; audioStreams={audios.Length}; audioMode={audioMode}.");
                }

                IEnumerable<JsonElement> selectedAudio = audioMode switch
                {
                    FfmpegEmbeddedAudioMode.Excluded => [],
                    FfmpegEmbeddedAudioMode.Required => audios.Take(1),
                    _ => audios
                };
                var selected = new[] { videos[0] }.Concat(selectedAudio).ToArray();
                if (GetField(videos[0], "codec_name") != "h264" ||
                    selected.Skip(1).Any(stream => GetField(stream, "codec_name") != "aac") ||
                    selected.Any(stream => string.IsNullOrEmpty(GetField(stream, "extradata_hash")) ||
                        string.IsNullOrEmpty(GetField(stream, "time_base"))))
                {
                    return new(FfmpegConcatInputStatus.RequiresEncoding);
                }

                var signature = selected.SelectMany(stream => StreamFields.Select(field => GetField(stream, field))).ToArray();
                if (reference != null && !reference.SequenceEqual(signature, StringComparer.Ordinal))
                {
                    return new(FfmpegConcatInputStatus.RequiresEncoding);
                }

                reference = signature;
            }
            catch (JsonException)
            {
                return probe.Succeeded ? InvalidOutput($"Segment {segment.Order} inspection returned malformed JSON.")
                    : FailedProbe(segment.Order, probe, command.Operation);
            }
        }

        return new(FfmpegConcatInputStatus.Compatible);
    }

    private static string GetField(JsonElement element, string field) =>
        element.TryGetProperty(field, out var value) ? value.ToString() : string.Empty;

    private static FfmpegConcatInputInspection InvalidOutput(string reason) =>
        new(FfmpegConcatInputStatus.Failed, FfmpegOperationResult.Failure(reason, FfmpegOperationFailureKind.OutputInvalid));

    private static FfmpegConcatInputInspection FailedProbe(int segment, FfmpegProcessResult probe, string operation) =>
        new(FfmpegConcatInputStatus.Failed, FfmpegOperationResult.Failure(
            $"segment={segment}; {probe.FormatFailureDiagnostic(operation)}",
            probe.FailureKind == FfmpegOperationFailureKind.InputInvalid
                ? FfmpegOperationFailureKind.ProcessFailure : probe.FailureKind) with
        { CompatibilityKind = probe.CompatibilityError?.Kind });
}
