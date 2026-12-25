using System.Globalization;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Media;
using Microsoft.Extensions.Logging;

namespace DownKyi.Infrastructure.FFmpeg;

internal sealed class FfmpegConcatRuntime
{
    private static readonly TimeSpan ConcatTimeout = TimeSpan.FromHours(2);
    private readonly AsyncConcurrencyGate _concurrencyGate;
    private readonly IFfmpegProcessRunner _processRunner;
    private readonly ILogger<FfmpegConcatRuntime> _logger;

    public FfmpegConcatRuntime(
        IFfmpegProcessRunner processRunner,
        AsyncConcurrencyGate concurrencyGate,
        ILogger<FfmpegConcatRuntime> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _concurrencyGate = concurrencyGate ?? throw new ArgumentNullException(nameof(concurrencyGate));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<FfmpegOperationResult> ConcatAsync(
        IReadOnlyList<FfmpegConcatSegment> segments,
        string outputFile,
        Func<CancellationToken, Task<FfmpegHardwareEncoderProfile?>>? resolveHardwareEncoder,
        bool allowStreamCopy,
        bool overwriteDestination,
        Action<string>? progress = null,
        FfmpegEmbeddedAudioMode embeddedAudioMode = FfmpegEmbeddedAudioMode.Optional,
        string? coverFile = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFile);
        cancellationToken.ThrowIfCancellationRequested();
        if (segments.Count == 0)
        {
            return FfmpegOperationResult.Failure(
                "No input segments were provided.",
                FfmpegOperationFailureKind.NoInput);
        }

        var orderedSegments = segments.OrderBy(segment => segment.Order).ToArray();
        var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputFile))
            ?? throw new InvalidOperationException("The output directory is unavailable.");
        var listFile = Path.Combine(outputDirectory, $".downkyi-concat-{Guid.NewGuid():N}.txt");
        try
        {
            Directory.CreateDirectory(outputDirectory);
            using var slot = await _concurrencyGate.EnterAsync(cancellationToken).ConfigureAwait(false);
            var canStreamCopy = false;
            if (allowStreamCopy)
            {
                var inspection = await new FfmpegConcatInputInspector(_processRunner)
                    .InspectAsync(orderedSegments, embeddedAudioMode, cancellationToken).ConfigureAwait(false);
                if (inspection.Failure is { } failure)
                {
                    return failure;
                }

                canStreamCopy = inspection.Status == FfmpegConcatInputStatus.Compatible;
            }

            var hardwareEncoder = !canStreamCopy && resolveHardwareEncoder != null
                ? await resolveHardwareEncoder(cancellationToken).ConfigureAwait(false)
                : null;
            await File.WriteAllLinesAsync(
                    listFile,
                    orderedSegments.SelectMany(ToConcatFileLines),
                    cancellationToken)
                .ConfigureAwait(false);

            var strategy = canStreamCopy ? FfmpegConcatStrategy.StreamCopy
                : hardwareEncoder != null ? FfmpegConcatStrategy.HardwareEncoder : FfmpegConcatStrategy.CpuEncoder;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var temporaryOutput = FfmpegCommandFactory.CreateTemporaryOutputPath(outputDirectory, ".mp4");
                try
                {
                    progress?.Invoke($"FFmpeg {strategy}");
                    var command = FfmpegCommandFactory.BuildConcat(
                        listFile,
                        temporaryOutput,
                        strategy,
                        hardwareEncoder,
                        embeddedAudioMode,
                        coverFile);
                    var processResult = await _processRunner
                        .RunAsync(command, ConcatTimeout, cancellationToken)
                        .ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!processResult.Succeeded)
                    {
                        _logger.LogErrorMessage(processResult.FormatFailureDiagnostic(command.Operation));
                        if (strategy == FfmpegConcatStrategy.HardwareEncoder && processResult.FailureKind == FfmpegOperationFailureKind.EncoderUnavailable)
                        {
                            strategy = FfmpegConcatStrategy.CpuEncoder;
                            continue;
                        }
                        return FfmpegOperationResult.Failure(processResult.FailureDetail, processResult.FailureKind) with
                        { CompatibilityKind = processResult.CompatibilityError?.Kind };
                    }

                    _logger.LogInformationMessage($"FFmpeg operation completed. operation={command.Operation}; exit={processResult.ExitCode}");
                    if (!File.Exists(temporaryOutput) || new FileInfo(temporaryOutput).Length == 0)
                    {
                        return FfmpegOperationResult.Failure("FFmpeg did not produce a non-empty output.", FfmpegOperationFailureKind.OutputInvalid);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(temporaryOutput, outputFile, overwrite: overwriteDestination);
                    return new FfmpegOperationResult(
                        true,
                        outputFile,
                        null,
                        FfmpegOperationFailureKind.None);
                }
                finally
                {
                    DeleteFile(temporaryOutput);
                }
            }

        }
        catch (IOException e)
        {
            _logger.LogErrorMessage("FFmpeg concat output could not be finalized.", e);
            var conflict = !overwriteDestination && File.Exists(outputFile);
            return FfmpegOperationResult.Failure(conflict ? "The destination file already exists."
                : $"Could not write the output file (0x{e.HResult:X8}).",
                conflict ? FfmpegOperationFailureKind.DestinationConflict : FfmpegOperationFailureKind.OutputIoFailure);
        }
        catch (UnauthorizedAccessException e)
        {
            _logger.LogErrorMessage("FFmpeg concat output finalization was denied.", e);
            return FfmpegOperationResult.Failure(
                "Permission to write the output file was denied.",
                FfmpegOperationFailureKind.DestinationAccessDenied);
        }
        finally
        {
            DeleteFile(listFile);
        }
    }

    private static IEnumerable<string> ToConcatFileLines(FfmpegConcatSegment segment)
    {
        var normalizedPath = Path.GetFullPath(segment.FilePath).Replace('\\', '/');
        yield return $"file '{normalizedPath.Replace("'", "'\\''", StringComparison.Ordinal)}'";
        if (segment.ExpectedDuration is { } duration && duration > TimeSpan.Zero)
        {
            yield return "duration " + duration.TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture);
        }
    }

    private void DeleteFile(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
        catch (IOException e)
        {
            _logger.LogDebugMessage($"FFmpeg cleanup failed: {e.Message}");
        }
        catch (UnauthorizedAccessException e)
        {
            _logger.LogDebugMessage($"FFmpeg cleanup was denied: {e.Message}");
        }
    }
}
