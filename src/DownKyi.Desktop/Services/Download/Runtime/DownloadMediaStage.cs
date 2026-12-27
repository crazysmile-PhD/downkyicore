using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadMediaStage : IDownloadPipelineStage
{
    private readonly DownloadTaskProjectionStore _projectionStore;
    private readonly DownloadTaskStateWriter _stateWriter;
    private readonly DownloadTransferArtifactInvalidator _artifactInvalidator;
    private readonly DownloadTransferCoordinator _transferCoordinator;
    private readonly DownloadPlaybackResolver _playbackResolver;
    private readonly DownloadActivityPresenter _presenter;
    private readonly ILogger _logger;

    public DownloadMediaStage(
        DownloadTaskProjectionStore projectionStore,
        DownloadTaskStateWriter stateWriter,
        DownloadTransferArtifactInvalidator artifactInvalidator,
        DownloadTransferCoordinator transferCoordinator,
        DownloadPlaybackResolver playbackResolver,
        DownloadActivityPresenter presenter,
        ILogger logger)
    {
        _projectionStore = projectionStore
            ?? throw new ArgumentNullException(nameof(projectionStore));
        _stateWriter = stateWriter ?? throw new ArgumentNullException(nameof(stateWriter));
        _artifactInvalidator = artifactInvalidator
            ?? throw new ArgumentNullException(nameof(artifactInvalidator));
        _transferCoordinator = transferCoordinator
            ?? throw new ArgumentNullException(nameof(transferCoordinator));
        _playbackResolver = playbackResolver
            ?? throw new ArgumentNullException(nameof(playbackResolver));
        _presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => nameof(DownloadMediaStage);

    public async Task<OperationResult<DownloadStageResult>> ExecuteAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.EnsureActive(cancellationToken);
        var playUrl = context.PlayUrl;
        var contractFailure = DownloadMediaContract.Validate(context, playUrl);
        if (contractFailure != null)
        {
            return OperationResult.Failure<DownloadStageResult>(contractFailure);
        }

        if (!context.NeedsMedia)
        {
            context.MediaKind = DownloadMediaKind.None;
            return DownloadStageResult.Success(Name);
        }

        context.MediaKind = context.Input.RequestedContent.MediaKind!.Value;
        if (context.TryReuseStagedMedia())
        {
            return DownloadStageResult.Success(Name);
        }

        if (context.MediaKind == DownloadMediaKind.Dash)
        {
            return await DownloadDashAsync(context, cancellationToken).ConfigureAwait(true);
        }

        if (context.MediaKind == DownloadMediaKind.Durl)
        {
            return await DownloadDurlsAsync(
                context,
                playUrl!.Durl,
                cancellationToken).ConfigureAwait(true);
        }

        return DownloadStageResult.Failure(
            "download.media.missing",
            "Playback data does not contain a supported media stream.");
    }

    internal static PlayUrlDashVideo? CreateDurlDownloadDescriptor(
        IEnumerable<PlayUrlDurl> durls)
    {
        ArgumentNullException.ThrowIfNull(durls);
        var durl = durls.OrderBy(item => item.Order).FirstOrDefault();
        return durl == null
            ? null
            : new PlayUrlDashVideo
            {
                BackupUrl = durl.BackupUrl,
                BaseAddress = durl.SourceAddress,
                Codecs = "durl",
                Id = durl.Order,
                ExpectedSize = durl.Size
            };
    }

    private async Task<OperationResult<DownloadStageResult>> DownloadDashAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (context.Input.AdaptiveWorkerLimit > 1 && context.NeedsPendingAudio && context.NeedsPendingVideo &&
            SelectAudio(context) is { } pendingAudio && SelectVideo(context) is { } pendingVideo)
        {
            return await DownloadDashPairAsync(context, pendingAudio, pendingVideo, cancellationToken)
                .ConfigureAwait(true);
        }

        if (context.NeedsPendingAudio)
        {
            var audio = SelectAudio(context);
            var result = await DownloadMediaFileAsync(
                context,
                audio,
                isAudio: true,
                playUrl => SelectAudio(context, playUrl),
                cancellationToken).ConfigureAwait(true);
            if (!result.TryGetValue(out var audioTransfer))
            {
                return OperationResult.Failure<DownloadStageResult>(result.Error!);
            }

            context.AudioFile = audioTransfer.FilePath;
            context.AudioTransferKey = audioTransfer.Key;
        }

        context.EnsureActive(cancellationToken);
        if (context.NeedsPendingVideo)
        {
            var result = await DownloadMediaFileAsync(
                context,
                SelectVideo(context),
                isAudio: false,
                playUrl => SelectVideo(context, playUrl),
                cancellationToken).ConfigureAwait(true);
            if (!result.TryGetValue(out var videoTransfer))
            {
                return OperationResult.Failure<DownloadStageResult>(result.Error!);
            }

            context.VideoFile = videoTransfer.FilePath;
            context.VideoTransferKey = videoTransfer.Key;
        }

        context.EnsureActive(cancellationToken);
        return DownloadStageResult.Success(Name);
    }

    private async Task<OperationResult<DownloadStageResult>> DownloadDashPairAsync(
        DownloadExecutionContext context,
        PlayUrlDashVideo audio,
        PlayUrlDashVideo video,
        CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var pair = new DashTransferPair(context.Input.AdaptiveWorkerLimit, audio.ExpectedSize, video.ExpectedSize,
            () => RefreshPlaybackAsync(context, lifetime.Token));
        return await RunDashPairAsync(context, audio, video, pair, lifetime, cancellationToken).ConfigureAwait(true);
    }

    private async Task<OperationResult<DownloadStageResult>> RunDashPairAsync(
        DownloadExecutionContext context,
        PlayUrlDashVideo audio,
        PlayUrlDashVideo video,
        DashTransferPair pair,
        CancellationTokenSource lifetime,
        CancellationToken cancellationToken)
    {
        _presenter.ShowTransferActivity(context, TransferKey(context, audio), isAudio: true, TransferKey(context, video));
        var audioTask = DownloadMediaFileAsync(context, audio, true,
            playUrl => SelectAudio(context, playUrl), lifetime.Token, pair);
        var videoTask = DownloadMediaFileAsync(context, video, false,
            playUrl => SelectVideo(context, playUrl), lifetime.Token, pair);
        var first = await Task.WhenAny(audioTask, videoTask).ConfigureAwait(true);
        if (!first.IsCompletedSuccessfully || !(await first.ConfigureAwait(true)).IsSuccess)
        {
            var stopped = Task.WhenAll(audioTask, videoTask, lifetime.CancelAsync());
            try
            {
                await stopped.ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (stopped.IsCanceled && !cancellationToken.IsCancellationRequested)
            {
                await pair.PersistAsync(cancellationToken).ConfigureAwait(true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var failed = await first.ConfigureAwait(true);
            return OperationResult.Failure<DownloadStageResult>(failed.Error!);
        }

        var results = await Task.WhenAll(audioTask, videoTask).ConfigureAwait(true);
        context.EnsureActive(cancellationToken);
        if (!results[0].TryGetValue(out var audioTransfer) || !results[1].TryGetValue(out var videoTransfer))
        {
            return OperationResult.Failure<DownloadStageResult>(results[0].Error ?? results[1].Error!);
        }

        context.AudioFile = audioTransfer.FilePath;
        context.AudioTransferKey = audioTransfer.Key;
        context.VideoFile = videoTransfer.FilePath;
        context.VideoTransferKey = videoTransfer.Key;
        return DownloadStageResult.Success(Name);
    }

    private async Task<OperationResult<DownloadStageResult>> DownloadDurlsAsync(
        DownloadExecutionContext context,
        IEnumerable<PlayUrlDurl> source,
        CancellationToken cancellationToken)
    {
        if (!TryValidateAndOrderDurls(source, out var orderedDurls))
        {
            return DownloadStageResult.Failure(
                "download.media.durl-manifest",
                "The segmented media manifest is invalid.");
        }

        var downloads = new List<DurlDownloadResult>(orderedDurls.Length);
        for (var index = 0; index < orderedDurls.Length; index++)
        {
            var result = await DownloadMediaFileAsync(
                context,
                CreateDurlDownloadDescriptor([orderedDurls[index]]),
                isAudio: false,
                playUrl =>
                {
                    if (!TryValidateAndOrderDurls(playUrl.Durl, out var refreshed) ||
                        !refreshed.Select(durl => durl.Order).SequenceEqual(orderedDurls.Select(durl => durl.Order)))
                    {
                        return null;
                    }

                    orderedDurls = refreshed;
                    return CreateDurlDownloadDescriptor([refreshed[index]]);
                },
                cancellationToken).ConfigureAwait(true);
            if (!result.TryGetValue(out var transfer))
            {
                return OperationResult.Failure<DownloadStageResult>(result.Error!);
            }

            downloads.Add(new DurlDownloadResult(orderedDurls[index], transfer.FilePath, transfer.Key));
        }

        context.DurlDownloads = downloads;
        context.EnsureActive(cancellationToken);
        return DownloadStageResult.Success(Name);
    }

    private async Task<OperationResult<DownloadedMediaTransfer>> DownloadMediaFileAsync(
        DownloadExecutionContext context,
        PlayUrlDashVideo? media,
        bool isAudio,
        Func<PlayUrl, PlayUrlDashVideo?> selectRefreshedMedia,
        CancellationToken cancellationToken,
        DashTransferPair? pair = null)
    {
        if (media == null)
        {
            return OperationResult.Failure<DownloadedMediaTransfer>(OperationError.Unexpected(
                "download.media.descriptor",
                "The selected media stream is unavailable."));
        }

        context.EnsureActive(cancellationToken);
        var urls = CreateAddresses(media);
        if (urls.Count == 0)
        {
            return OperationResult.Failure<DownloadedMediaTransfer>(OperationError.Unexpected(
                "download.media.url",
                "The selected media stream has no usable address."));
        }

        var path = context.DownloadDirectory;
        if (string.IsNullOrWhiteSpace(path))
        {
            return OperationResult.Failure<DownloadedMediaTransfer>(OperationError.Unexpected(
                "download.media.directory",
                "The download directory is unavailable."));
        }

        var fileName = Guid.NewGuid().ToString("N");
        var key = TransferKey(context, media);
        var snapshot = _projectionStore.GetRequiredSnapshot(context.TaskId);
        if (snapshot.Plan.TransferFiles.TryGetValue(key, out var existingFileName))
        {
            if (existingFileName != Path.GetFileName(existingFileName))
            {
                await _stateWriter.RecordTransferFileAsync(
                    context.TaskId, key, fileName, cancellationToken).ConfigureAwait(true);
            }
            else
            {
                fileName = existingFileName;
            }

            if (snapshot.Transfer.CompletedFileKeys.Contains(key, StringComparer.Ordinal))
            {
                var cachedFile = Path.Combine(path, fileName);
                if (IsDownloadedMediaFileUsable(cachedFile, media.ExpectedSize))
                {
                    return OperationResult.Success(new DownloadedMediaTransfer(key, cachedFile));
                }

                var invalidation = await _artifactInvalidator.InvalidateAsync(
                    context.TaskId,
                    context.StagingDirectory,
                    [new DownloadTransferArtifact(key, cachedFile)],
                    cancellationToken).ConfigureAwait(true);
                if (invalidation == DownloadTransferArtifactInvalidationOutcome.CleanupFailed)
                {
                    return CleanupFailure();
                }
            }
        }
        else
        {
            await _stateWriter.RecordTransferFileAsync(
                context.TaskId,
                key,
                fileName,
                cancellationToken).ConfigureAwait(true);
        }

        if (pair == null) _presenter.ShowTransferActivity(context, key, isAudio);
        var targetFile = Path.Combine(path, fileName);
        var transferRequest = DownloadTransferRequestFactory.Create(
                context.TaskId,
                urls,
                path,
                context.StagingDirectory,
                fileName,
                media.ExpectedSize,
                _projectionStore,
                _stateWriter,
                () => context.EnsureActive(cancellationToken),
                cancellationToken);
        if (pair != null)
        {
            transferRequest = pair.Bind(transferRequest, isAudio);
        }
        else if (context.Input.AdaptiveWorkerLimit > 0)
        {
            transferRequest = transferRequest with
            {
                AdaptiveSession = new AdaptiveDownloadSession(context.Input.AdaptiveWorkerLimit, TimeProvider.System)
            };
        }

        var result = await _transferCoordinator.TransferAsync(transferRequest, cancellationToken, canRefreshPlayback: true)
            .ConfigureAwait(true);
        if (result.RefreshPlayback)
        {
            var playback = await (pair?.RefreshAsync() ?? RefreshPlaybackAsync(context, cancellationToken))
                .ConfigureAwait(true);
            var refresh = SelectRefreshedMedia(playback, selectRefreshedMedia);
            if (!refresh.TryGetValue(out var refreshedMedia))
            {
                var error = refresh.Error!;
                if (result.Detail is { } cause)
                {
                    var detail = DownloadActivityPresenter.FormatRefreshFailure(cause, error.UserDetail ?? error.Code);
                    error = error with
                    {
                        Message = error.UserDetail == null ? $"{detail} {error.Message}" : detail,
                        UserDetail = detail
                    };
                }
                return OperationResult.Failure<DownloadedMediaTransfer>(error);
            }

            var cleanup = await DownloadTransferFileCleanup.DeleteInvalidArtifactsAsync(
                targetFile, context.StagingDirectory, _logger, TimeProvider.System, cancellationToken).ConfigureAwait(true);
            if (!cleanup.Succeeded)
            {
                return CleanupFailure();
            }

            transferRequest = transferRequest with
            {
                Urls = CreateAddresses(refreshedMedia),
                ExpectedBytes = refreshedMedia.ExpectedSize
            };
            result = await _transferCoordinator.TransferAsync(transferRequest, cancellationToken).ConfigureAwait(true);
        }

        if (result.Outcome == DownloadTransferOutcome.Succeeded)
        {
            var integrity = DownloadFileIntegrity.Check(targetFile, transferRequest.ExpectedBytes);
            if (!integrity.IsUsable)
            {
                if (!DownloadTransferFileCleanup.DeleteInvalidArtifacts(
                        targetFile, context.StagingDirectory, _logger).Succeeded)
                {
                    return CleanupFailure();
                }

                return OperationResult.Failure<DownloadedMediaTransfer>(
                    new OperationError("download.transfer.invalid-media", integrity.Reason!) { UserDetail = integrity.Reason });
            }

            await _stateWriter.CompleteTransferFileAsync(
                context.TaskId,
                key,
                cancellationToken).ConfigureAwait(true);
            return OperationResult.Success(new DownloadedMediaTransfer(key, targetFile));
        }

        if (result.Outcome == DownloadTransferOutcome.Paused)
        {
            throw new DownloadPausedException();
        }

        return OperationResult.Failure<DownloadedMediaTransfer>(result.ToOperationError());
    }

    private static OperationResult<DownloadedMediaTransfer> CleanupFailure()
    {
        return OperationResult.Failure<DownloadedMediaTransfer>(OperationError.Unexpected(
            "download.transfer.cleanup",
            "Invalid transfer artifacts could not be removed safely."));
    }

    internal static PlayUrlDashVideo? SelectAudio(DownloadExecutionContext context) =>
        DownloadMediaContract.SelectAudio(context, context.PlayUrl);

    private static PlayUrlDashVideo? SelectAudio(
        DownloadExecutionContext context,
        PlayUrl? playUrl) =>
        DownloadMediaContract.SelectAudio(context, playUrl);

    internal static PlayUrlDashVideo? SelectVideo(DownloadExecutionContext context) =>
        DownloadMediaContract.SelectVideo(context, context.PlayUrl);

    private static PlayUrlDashVideo? SelectVideo(
        DownloadExecutionContext context,
        PlayUrl? playUrl)
        => DownloadMediaContract.SelectVideo(context, playUrl);

    private static string TransferKey(DownloadExecutionContext context, PlayUrlDashVideo media) =>
        context.TransferKeyPrefix + DownloadTransferKey.Create(media.Id, media.Codecs);

    private async Task<OperationResult<PlayUrl>> RefreshPlaybackAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        _logger.LogInformationMessage(
            $"event=download.playback.refresh; task={DownloadDiagnosticLogger.ShortId(context.TaskId.Value)}; " +
            $"attempt={DownloadDiagnosticLogger.ShortId(context.Input.StagingToken)}");
        var playback = await _playbackResolver.ResolveAsync(context, cancellationToken).ConfigureAwait(true);
        if (playback.TryGetValue(out var refreshed)) context.PlayUrl = refreshed;
        return playback;
    }

    private static OperationResult<PlayUrlDashVideo> SelectRefreshedMedia(
        OperationResult<PlayUrl> playback,
        Func<PlayUrl, PlayUrlDashVideo?> selectRefreshedMedia)
    {
        if (!playback.TryGetValue(out var playUrl))
        {
            return OperationResult.Failure<PlayUrlDashVideo>(playback.Error!);
        }

        var media = selectRefreshedMedia(playUrl);
        if (media == null)
        {
            return OperationResult.Failure<PlayUrlDashVideo>(
                DownloadMediaContract.SelectionUnavailable(
                    "The refreshed media stream does not match the finalized selection."));
        }

        return OperationResult.Success(media);
    }

    private static bool TryValidateAndOrderDurls(
        IEnumerable<PlayUrlDurl> source,
        out PlayUrlDurl[] orderedDurls)
    {
        var durls = source.ToArray();
        if (durls.GroupBy(durl => durl.Order).Any(group => group.Count() > 1) ||
            durls.Any(durl =>
                string.IsNullOrWhiteSpace(durl.SourceAddress) &&
                !(durl.BackupUrl?.Any(address => !string.IsNullOrWhiteSpace(address)) ?? false)))
        {
            orderedDurls = [];
            return false;
        }

        orderedDurls = durls.OrderBy(durl => durl.Order).ToArray();
        return true;
    }

    private static List<string> CreateAddresses(PlayUrlDashVideo media)
    {
        var addresses = new List<string>();
        if (!string.IsNullOrWhiteSpace(media.BaseAddress))
        {
            addresses.Add(media.BaseAddress);
        }

        addresses.AddRange(media.BackupUrl.Where(url => !string.IsNullOrWhiteSpace(url)));
        RequireSecureTransferSchemes(addresses);
        return addresses;
    }

    private bool IsDownloadedMediaFileUsable(
        string? file,
        long expectedBytes = 0)
    {
        var result = DownloadFileIntegrity.Check(file, expectedBytes);
        if (!result.IsUsable)
        {
            _logger.LogInformationMessage(
                result.Reason ?? "Downloaded media file is not usable.");
        }

        return result.IsUsable;
    }

    private static void RequireSecureTransferSchemes(List<string> urls)
    {
        for (var index = 0; index < urls.Count; index++)
        {
            var url = urls[index];
            if (url.StartsWith("http://", StringComparison.Ordinal))
            {
                urls[index] = "https://" + url["http://".Length..];
            }
        }
    }

    private sealed record DownloadedMediaTransfer(string Key, string FilePath);
}
