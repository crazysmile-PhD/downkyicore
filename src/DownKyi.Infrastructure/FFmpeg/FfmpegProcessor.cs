using System.Text;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;
using Microsoft.Extensions.Logging;

namespace DownKyi.Infrastructure.FFmpeg;

public sealed class FfmpegProcessor : IFfmpegMediaMuxer
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromHours(2);
    private readonly AsyncConcurrencyGate _operationGate;
    private readonly FfmpegConcatRuntime _concatRuntime;
    private readonly IFfmpegProcessRunner _processRunner;
    private readonly ISettingsStore _settingsStore;
    private readonly ILogger<FfmpegProcessor> _logger;
    private readonly FfmpegHardwareEncoderDetector _hardwareEncoderDetector;

    public FfmpegProcessor(ISettingsStore settingsStore, ILoggerFactory loggerFactory)
        : this(settingsStore, loggerFactory, new FfmpegProcessRunner())
    {
    }

    internal FfmpegProcessor(
        ISettingsStore settingsStore,
        ILoggerFactory loggerFactory,
        IFfmpegProcessRunner processRunner)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _settingsStore = settingsStore;
        _logger = loggerFactory.CreateLogger<FfmpegProcessor>();
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _hardwareEncoderDetector = new FfmpegHardwareEncoderDetector(
            loggerFactory.CreateLogger<FfmpegHardwareEncoderDetector>(),
            _processRunner);
        _operationGate = new AsyncConcurrencyGate(
            () => _settingsStore.Current.Video.FfmpegMaxParallelJobs);
        _concatRuntime = new FfmpegConcatRuntime(
            _processRunner,
            _operationGate,
            loggerFactory.CreateLogger<FfmpegConcatRuntime>());
    }

    public async Task<FfmpegOperationResult> ConcatDurlVideosAsync(
        VideoApplicationSettings videoSettings,
        IReadOnlyList<FfmpegConcatSegment> segments,
        string outputVideo,
        bool overwriteDestination,
        Action<string>? action = null,
        FfmpegEmbeddedAudioMode embeddedAudioMode = FfmpegEmbeddedAudioMode.Optional,
        string? cover = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(videoSettings);
        return await RunWithPreparedCoverAsync(
                NormalizeOptionalInput(cover),
                outputVideo,
                normalizedCover => _concatRuntime.ConcatAsync(
                    segments,
                    outputVideo,
                    token => _hardwareEncoderDetector.SelectAsync(
                        videoSettings.FfmpegHardwareAcceleration, token),
                    allowStreamCopy: true,
                    overwriteDestination,
                    action,
                    embeddedAudioMode,
                    normalizedCover,
                    cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<FfmpegOperationResult> MergeMediaAsync(
        string? audio,
        string? video,
        string destination,
        bool overwriteDestination,
        FfmpegEmbeddedAudioMode embeddedAudioMode = FfmpegEmbeddedAudioMode.Optional,
        string? cover = null,
        CancellationToken cancellationToken = default)
    {
        var audioPath = !string.IsNullOrWhiteSpace(audio) ? audio : null;
        var videoPath = !string.IsNullOrWhiteSpace(video) ? video : null;
        if (audioPath == null && videoPath == null)
        {
            return FfmpegOperationResult.Failure(
                "No media inputs were provided.",
                FfmpegOperationFailureKind.NoInput);
        }

        return await RunWithPreparedCoverAsync(
                videoPath == null ? null : NormalizeOptionalInput(cover),
                destination,
                async normalizedCover =>
                {
                    var outputResult = await RunToFileAsync(
                        temporaryOutput => FfmpegCommandFactory.BuildMerge(
                            audioPath,
                            videoPath,
                            temporaryOutput,
                            embeddedAudioMode,
                            normalizedCover),
                        destination,
                        overwriteDestination,
                        action: null,
                        cancellationToken).ConfigureAwait(false);
                    return outputResult.Output;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static string? NormalizeOptionalInput(string? path) =>
        !string.IsNullOrWhiteSpace(path) ? path : null;

    private async Task<FfmpegOperationResult> RunWithPreparedCoverAsync(
        string? cover,
        string destination,
        Func<string?, Task<FfmpegOperationResult>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        string? normalizedCover = null;
        try
        {
            if (cover != null)
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(destination))
                    ?? throw new InvalidOperationException("The output directory is unavailable.");
                normalizedCover = Path.Combine(
                    directory,
                    $".downkyi-cover-{Guid.NewGuid():N}.jpg");
                var coverResult = await RunToFileAsync(
                    temporaryOutput => FfmpegCommandFactory.BuildNormalizeCover(
                        cover,
                        temporaryOutput),
                    normalizedCover,
                    overwriteDestination: false,
                    action: null,
                    cancellationToken, FfmpegOperationFailureStage.Cover).ConfigureAwait(false);
                if (!coverResult.Output.Succeeded)
                {
                    return coverResult.Output;
                }
            }

            return await operation(normalizedCover).ConfigureAwait(false);
        }
        finally
        {
            DeleteFile(normalizedCover);
        }
    }

    public Task<bool> DelogoAsync(
        string video,
        string destination,
        int x,
        int y,
        int width,
        int height,
        Action<string>? action = null,
        CancellationToken cancellationToken = default)
    {
        return RunDelogoToFileAsync(
            temporaryOutput => FfmpegCommandFactory.BuildDelogo(
                video,
                temporaryOutput,
                x,
                y,
                width,
                height),
            destination,
            overwriteDestination: false,
            action,
            cancellationToken);
    }

    public Task<bool> DelogoMaskedAsync(
        string video, string destination, int width, int height, byte[] pixels,
        Action<string>? action = null, CancellationToken cancellationToken = default) =>
        WithMaskAsync(width, height, pixels, async directory =>
            await RunDelogoToFileAsync(
                temporaryOutput => FfmpegCommandFactory.BuildMaskedDelogo(video, temporaryOutput, directory),
                destination, overwriteDestination: false, action, cancellationToken).ConfigureAwait(false),
            cancellationToken);

    public Task<MemoryStream> ExtractMaskedFrameAsync(
        string video, TimeSpan timestamp, int width, int height, byte[] pixels,
        CancellationToken cancellationToken = default) =>
        WithMaskAsync(width, height, pixels, async directory =>
        {
            var preview = Path.Combine(directory, "preview.jpg");
            return await ExtractFrameAsync(
                FfmpegCommandFactory.BuildExtractMaskedFrame(video, preview, timestamp, directory), preview,
                "FFmpeg could not extract the masked preview frame.", cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private async Task<T> WithMaskAsync<T>(int width, int height, byte[] pixels,
        Func<string, Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if ((long)width * height != pixels.Length || !pixels.Any(pixel => pixel != 0) ||
            pixels.Any(pixel => pixel != 0 && pixel != 255))
            throw new ArgumentException("The mask must contain binary pixels and at least one selected pixel.", nameof(pixels));
        cancellationToken.ThrowIfCancellationRequested();

        var snapshot = pixels.ToArray();
        var directory = Directory.CreateTempSubdirectory("downkyi-mask-").FullName;
        var path = Path.Combine(directory, "mask.pgm");
        try
        {
            var header = Encoding.ASCII.GetBytes(FormattableString.Invariant($"P5\n{width} {height}\n255\n"));
            {
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.Asynchronous);
                await using var streamLease = stream.ConfigureAwait(false);
                await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(snapshot, cancellationToken).ConfigureAwait(false);
            }
            return await operation(directory).ConfigureAwait(false);
        }
        finally
        {
            DeleteFile(path);
            try
            {
                Directory.Delete(directory);
            }
            catch (IOException)
            {
                _logger.LogDebugMessage("FFmpeg mask directory cleanup failed.");
            }
            catch (UnauthorizedAccessException)
            {
                _logger.LogDebugMessage("FFmpeg mask directory cleanup was denied.");
            }
        }
    }

    public async Task<string> GetAudioExtractionExtensionAsync(
        string video, CancellationToken cancellationToken = default)
    {
        using var slot = await _operationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        var command = FfmpegCommandFactory.BuildAudioCodecProbe(video);
        var probe = await _processRunner.RunAsync(command, TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!probe.Succeeded)
        {
            LogResult(probe, command.Operation, action: null);
            return ".mka";
        }

        return probe.StandardOutput.Trim() switch
        {
            "aac" => ".aac",
            "mp3" => ".mp3",
            "flac" => ".flac",
            "alac" => ".m4a",
            "opus" => ".opus",
            _ => ".mka"
        };
    }

    public Task<bool> ExtractAudioAsync(
        string video,
        string audio,
        Action<string>? action = null,
        CancellationToken cancellationToken = default)
    {
        return RunToFileSucceededAsync(
            temporaryOutput => FfmpegCommandFactory.BuildExtractAudio(video, temporaryOutput),
            audio,
            action,
            cancellationToken);
    }

    public Task<bool> ExtractVideoAsync(
        string video,
        string destination,
        Action<string>? action = null,
        CancellationToken cancellationToken = default)
    {
        return RunToFileSucceededAsync(
            temporaryOutput => FfmpegCommandFactory.BuildExtractVideo(video, temporaryOutput),
            destination,
            action,
            cancellationToken);
    }

    public async Task<MemoryStream> ExtractVideoFrameAsync(
        string inputPath,
        TimeSpan timestamp,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        var temporaryFile = Path.Combine(Path.GetTempPath(), $"downkyi-frame-{Guid.NewGuid():N}.jpg");
        return await ExtractFrameAsync(
            FfmpegCommandFactory.BuildExtractFrame(inputPath, temporaryFile, timestamp), temporaryFile,
            "FFmpeg could not extract the requested frame.", cancellationToken).ConfigureAwait(false);
    }

    private async Task<MemoryStream> ExtractFrameAsync(
        FfmpegCommand command, string temporaryFile, string failureMessage, CancellationToken cancellationToken)
    {
        try
        {
            using var slot = await _operationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
            var result = await _processRunner.RunAsync(
                command, OperationTimeout, cancellationToken).ConfigureAwait(false);
            LogResult(result, command.Operation, action: null);
            if (!result.Succeeded || !File.Exists(temporaryFile))
            {
                if (!result.Succeeded && result.CompatibilityError is { } compatibilityError)
                    throw compatibilityError;
                throw new InvalidOperationException(failureMessage);
            }

            var bytes = await File.ReadAllBytesAsync(temporaryFile, cancellationToken).ConfigureAwait(false);
            return new MemoryStream(bytes, writable: false);
        }
        finally
        {
            DeleteFile(temporaryFile);
        }
    }

    private async Task<bool> RunToFileSucceededAsync(
        Func<string, FfmpegCommand> commandFactory,
        string destination,
        Action<string>? action,
        CancellationToken cancellationToken)
    {
        var result = await RunToFileAsync(
            commandFactory,
            destination,
            overwriteDestination: false,
            action,
            cancellationToken).ConfigureAwait(false);
        return result.Output.Succeeded;
    }

    private async Task<bool> RunDelogoToFileAsync(
        Func<string, FfmpegCommand> commandFactory,
        string destination,
        bool overwriteDestination,
        Action<string>? action,
        CancellationToken cancellationToken)
    {
        var result = await RunToFileAsync(
            commandFactory, destination, overwriteDestination, action, cancellationToken).ConfigureAwait(false);
        if (result.CompatibilityError is { } compatibilityError) throw compatibilityError;
        return result.Output.Succeeded;
    }

    private async Task<(FfmpegOperationResult Output, FfmpegRuntimeCompatibilityException? CompatibilityError)> RunToFileAsync(
        Func<string, FfmpegCommand> commandFactory,
        string destination,
        bool overwriteDestination,
        Action<string>? action,
        CancellationToken cancellationToken,
        FfmpegOperationFailureStage stage = FfmpegOperationFailureStage.Media)
    {
        ArgumentNullException.ThrowIfNull(commandFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var temporaryOutput = FfmpegCommandFactory.CreateTemporaryOutputPath(
            Path.GetDirectoryName(Path.GetFullPath(destination))!, Path.GetExtension(destination));
        try
        {
            using var slot = await _operationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
            var command = commandFactory(temporaryOutput);
            var result = action == null
                ? await _processRunner.RunAsync(command, OperationTimeout, cancellationToken).ConfigureAwait(false)
                : await _processRunner.RunWithProgressAsync(command, OperationTimeout, action, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            LogResult(result, command.Operation, action);
            if (!result.Succeeded)
            {
                return (FfmpegOperationResult.Failure(result.FailureDetail, result.FailureKind, stage) with
                { CompatibilityKind = result.CompatibilityError?.Kind },
                    result.CompatibilityError);
            }

            if (!File.Exists(temporaryOutput) || new FileInfo(temporaryOutput).Length == 0)
            {
                const string reason = "FFmpeg did not produce a non-empty output file.";
                action?.Invoke(reason);
                return (FfmpegOperationResult.Failure(reason, FfmpegOperationFailureKind.OutputInvalid, stage), null);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryOutput, destination, overwrite: overwriteDestination);
            return (new FfmpegOperationResult(true, destination, null), null);
        }
        catch (IOException e)
        {
            _logger.LogErrorMessage("FFmpeg output finalization failed.", e);
            action?.Invoke($"The output file could not be saved: {e.Message}");
            var conflict = !overwriteDestination && File.Exists(destination);
            return (FfmpegOperationResult.Failure(conflict ? "The destination file already exists."
                    : $"Could not write the output file (0x{e.HResult:X8}).",
                conflict ? FfmpegOperationFailureKind.DestinationConflict : FfmpegOperationFailureKind.OutputIoFailure, stage), null);
        }
        catch (UnauthorizedAccessException e)
        {
            _logger.LogErrorMessage("FFmpeg output finalization was denied.", e);
            action?.Invoke($"The output file could not be saved: {e.Message}");
            return (FfmpegOperationResult.Failure("Permission to write the output file was denied.",
                FfmpegOperationFailureKind.DestinationAccessDenied, stage), null);
        }
        finally
        {
            DeleteFile(temporaryOutput);
        }
    }

    private void LogResult(FfmpegProcessResult result, string operation, Action<string>? action)
    {
        var diagnostic = string.IsNullOrWhiteSpace(result.StandardError)
            ? $"FFmpeg {operation}: exit={result.ExitCode}; timedOut={result.TimedOut}"
            : result.StandardError;
        action?.Invoke(diagnostic);
        if (result.Succeeded)
        {
            _logger.LogInformationMessage($"FFmpeg operation completed. operation={operation}; exit={result.ExitCode}");
        }
        else
        {
            _logger.LogErrorMessage(result.FormatFailureDiagnostic(operation));
        }
    }

    private void DeleteFile(string? file)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return;
        }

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
