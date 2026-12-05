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
                    return outputResult.Succeeded
                        ? new FfmpegOperationResult(
                            true,
                            destination,
                            null,
                            FfmpegOperationFailureKind.None)
                        : FfmpegOperationResult.Failure(
                            "FFmpeg output could not be finalized.",
                            outputResult.FailureKind);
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
                    cancellationToken).ConfigureAwait(false);
                if (!coverResult.Succeeded)
                {
                    return FfmpegOperationResult.Failure(
                        "The cover image could not be converted to JPEG.",
                        coverResult.FailureKind,
                        FfmpegOperationFailureStage.Cover);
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
        return RunToFileSucceededAsync(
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
            await RunToFileSucceededAsync(
                temporaryOutput => FfmpegCommandFactory.BuildMaskedDelogo(video, temporaryOutput, directory),
                destination, overwriteDestination: false, action, cancellationToken).ConfigureAwait(false),
            cancellationToken);

    public Task<MemoryStream> ExtractMaskedFrameAsync(
        string video, TimeSpan timestamp, int width, int height, byte[] pixels,
        CancellationToken cancellationToken = default) =>
        WithMaskAsync(width, height, pixels, async directory =>
        {
            var preview = Path.Combine(directory, "preview.jpg");
            try
            {
                using var slot = await _operationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
                var result = await _processRunner.RunAsync(
                    FfmpegCommandFactory.BuildExtractMaskedFrame(video, preview, timestamp, directory),
                    OperationTimeout, cancellationToken).ConfigureAwait(false);
                LogResult(result, "extract-masked-frame", action: null);
                if (!result.Succeeded || !File.Exists(preview))
                    throw new InvalidOperationException("FFmpeg could not extract the masked preview frame.");
                var bytes = await File.ReadAllBytesAsync(preview, cancellationToken).ConfigureAwait(false);
                return new MemoryStream(bytes, writable: false);
            }
            finally
            {
                DeleteFile(preview);
            }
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

    public static Task<WatermarkTrack> TrackWatermarkAsync(
        string video, byte[] previewPng, int x, int y, int width, int height, TimeSpan previewTime,
        Action<int>? progress = null, CancellationToken cancellationToken = default) =>
        MovingWatermarkTracker.TrackAsync(video, previewPng, x, y, width, height, previewTime, progress, cancellationToken);

    public static Task<WatermarkTrack> ResumeWatermarkAsync(
        string video, byte[] previewPng, int x, int y, int width, int height, TimeSpan previewTime,
        WatermarkTrack prior, bool absentUntilSelection, Action<int>? progress, CancellationToken cancellationToken) =>
        MovingWatermarkTracker.ResumeAsync(video, previewPng, x, y, width, height, previewTime, prior,
            absentUntilSelection, progress, cancellationToken);

    public async Task<bool> DelogoTrackedAsync(
        string video, string destination, WatermarkTrack track,
        Action<string>? action = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentException.ThrowIfNullOrWhiteSpace(video);
        cancellationToken.ThrowIfCancellationRequested();
        using var sourceLease = OpenTrackedSource(video);
        if (sourceLease == null)
        {
            action?.Invoke("The source video is unavailable or in use. Select it and track it again.");
            return false;
        }
        if (!TrackMatchesSource(track, video))
        {
            action?.Invoke("The source video changed since tracking. Select it and track it again.");
            return false;
        }
        var filterFile = Path.Combine(Path.GetTempPath(), $"downkyi-delogo-{Guid.NewGuid():N}.txt");
        try
        {
            var filter = await Task.Run(track.ToFilter, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(filterFile, filter, cancellationToken).ConfigureAwait(false);
            return await RunToFileSucceededAsync(
                temporaryOutput => FfmpegCommandFactory.BuildTrackedDelogo(video, temporaryOutput, filterFile),
                destination, overwriteDestination: false, action, cancellationToken,
                () => TrackMatchesSource(track, video)).ConfigureAwait(false);
        }
        finally
        {
            DeleteFile(filterFile);
        }
    }

    private FileStream? OpenTrackedSource(string video)
    {
        try { return new FileStream(video, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarningMessage($"Could not secure the source video for tracked export: {e.GetType().Name}.");
            return null;
        }
    }

    private static bool TrackMatchesSource(WatermarkTrack track, string video)
    {
        if (!track.HasSourceIdentity) return false;
        try { return track.MatchesSource(WatermarkSourceIdentity.Read(video)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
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
            overwriteDestination: true,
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
            overwriteDestination: true,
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
        try
        {
            using var slot = await _operationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
            var result = await _processRunner.RunAsync(
                FfmpegCommandFactory.BuildExtractFrame(inputPath, temporaryFile, timestamp),
                OperationTimeout,
                cancellationToken).ConfigureAwait(false);
            LogResult(result, "extract-frame", action: null);
            if (!result.Succeeded || !File.Exists(temporaryFile))
            {
                throw new InvalidOperationException("FFmpeg could not extract the requested frame.");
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
        bool overwriteDestination,
        Action<string>? action,
        CancellationToken cancellationToken,
        Func<bool>? canCommit = null)
    {
        var result = await RunToFileAsync(
            commandFactory,
            destination,
            overwriteDestination,
            action,
            cancellationToken, canCommit).ConfigureAwait(false);
        return result.Succeeded;
    }

    private async Task<FfmpegOutputResult> RunToFileAsync(
        Func<string, FfmpegCommand> commandFactory,
        string destination,
        bool overwriteDestination,
        Action<string>? action,
        CancellationToken cancellationToken,
        Func<bool>? canCommit = null)
    {
        ArgumentNullException.ThrowIfNull(commandFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var extension = Path.GetExtension(destination);
        var temporaryOutput = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(destination))!,
            $".{Path.GetFileNameWithoutExtension(destination)}-{Guid.NewGuid():N}.partial{extension}");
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
                return FfmpegOutputResult.Failure(result.ToOperationFailureKind());
            }

            if (!File.Exists(temporaryOutput) || new FileInfo(temporaryOutput).Length == 0)
            {
                action?.Invoke("FFmpeg did not produce a usable output file.");
                return FfmpegOutputResult.Failure(FfmpegOperationFailureKind.OutputInvalid);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (canCommit != null && !canCommit())
            {
                action?.Invoke("The source video changed during processing. Select it and track it again.");
                return FfmpegOutputResult.Failure(FfmpegOperationFailureKind.InputInvalid);
            }
            File.Move(temporaryOutput, destination, overwrite: overwriteDestination);
            return FfmpegOutputResult.Success();
        }
        catch (IOException e)
        {
            _logger.LogErrorMessage("FFmpeg output finalization failed.", e);
            action?.Invoke($"The output file could not be saved: {e.Message}");
            return FfmpegOutputResult.Failure(
                !overwriteDestination && File.Exists(destination)
                    ? FfmpegOperationFailureKind.DestinationConflict
                    : FfmpegOperationFailureKind.OutputIoFailure);
        }
        catch (UnauthorizedAccessException e)
        {
            _logger.LogErrorMessage("FFmpeg output finalization was denied.", e);
            action?.Invoke($"The output file could not be saved: {e.Message}");
            return FfmpegOutputResult.Failure(
                FfmpegOperationFailureKind.DestinationAccessDenied);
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
            _logger.LogErrorMessage(
                $"FFmpeg operation failed. operation={operation}; exit={result.ExitCode}; timedOut={result.TimedOut}");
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

    private sealed record FfmpegOutputResult(
        bool Succeeded,
        FfmpegOperationFailureKind FailureKind)
    {
        public static FfmpegOutputResult Success() =>
            new(true, FfmpegOperationFailureKind.None);

        public static FfmpegOutputResult Failure(FfmpegOperationFailureKind failureKind) =>
            new(false, failureKind);
    }
}
