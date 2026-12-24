using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Domain.Results;

namespace DownKyi.Services.Download;

internal sealed class DownloadArtifactsStage : IDownloadPipelineStage
{
    private readonly DownloadArtifactWriter _artifactWriter;
    private readonly DownloadActivityPresenter _presenter;

    public DownloadArtifactsStage(
        DownloadArtifactWriter artifactWriter,
        DownloadActivityPresenter presenter)
    {
        _artifactWriter = artifactWriter ?? throw new ArgumentNullException(nameof(artifactWriter));
        _presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
    }

    public string Name => nameof(DownloadArtifactsStage);

    public async Task<OperationResult<DownloadStageResult>> ExecuteAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var input = context.Input;
        if (input.NfoRequest != null)
        {
            var nfoFile = DownloadOutputLayout.GetNfoPath(context.WorkingBasePath);
            var nfoResult = await ProduceAndStageAsync(
                context, "nfo", nfoFile,
                () => _artifactWriter.GenerateNfoFileAsync(
                    context.TaskId, nfoFile, input.NfoRequest, cancellationToken),
                cancellationToken).ConfigureAwait(true);
            if (!nfoResult.IsSuccess)
            {
                return StageFailure(nfoResult.Error);
            }
        }

        if (context.NeedsDanmaku)
        {
            await _presenter.ShowDownloadingArtifactAsync(
                context,
                "DownloadingDanmaku",
                cancellationToken).ConfigureAwait(true);
            var danmakuOutputs = DownloadOutputLayout.GetDanmakuOutputPaths(
                context.WorkingBasePath,
                input.DanmakuSettings.OutputFormat);
            var missingOutputs = danmakuOutputs
                .Where(output => !context.HasPublished(DownloadArtifactIdentity.GetDanmakuTransferKey(output.Kind))
                                 && (context.IsInteractive || !IsDanmakuOutputUsable(context, output, cancellationToken)))
                .ToArray();
            if (missingOutputs.Length > 0)
            {
                var danmakuResult = await _artifactWriter.DownloadDanmakuAsync(
                    context, missingOutputs, cancellationToken).ConfigureAwait(true);
                if (!danmakuResult.IsSuccess)
                {
                    return StageFailure(danmakuResult.Error);
                }
            }

            foreach (var output in danmakuOutputs)
            {
                context.RecordUnpublishedArtifact(
                    DownloadArtifactIdentity.GetDanmakuTransferKey(output.Kind),
                    output.File);
            }

            context.DanmakuFile = danmakuOutputs
                .Where(output => output.Kind == DownloadDanmakuOutputKind.Ass)
                .Select(output => output.File)
                .SingleOrDefault();
        }

        context.EnsureActive(cancellationToken);
        if (context.NeedsSubtitle)
        {
            await _presenter.ShowDownloadingArtifactAsync(
                context,
                "DownloadingSubtitle",
                cancellationToken).ConfigureAwait(true);
            var subtitleResult = await _artifactWriter.DownloadSubtitleAsync(
                context, GetReusableSubtitles(context), cancellationToken).ConfigureAwait(true);
            if (!subtitleResult.TryGetValue(out var subtitles))
            {
                return StageFailure(subtitleResult.Error);
            }

            foreach (var subtitle in subtitles.TrackFiles)
            {
                context.RecordUnpublishedArtifact(
                    DownloadArtifactIdentity.GetSubtitleArtifactKey(subtitle.Key),
                    subtitle.Value);
            }

            if (subtitles.DefaultFile != null)
            {
                context.RecordUnpublishedArtifact(
                    DownloadArtifactIdentity.DefaultSubtitleArtifactKey,
                    subtitles.DefaultFile);
            }

            context.SubtitleFiles = subtitles.Files;
            context.SubtitleTrackFiles = subtitles.TrackFiles;
            context.DefaultSubtitleFile = subtitles.DefaultFile;
        }

        context.EnsureActive(cancellationToken);
        if (context.NeedsCover)
        {
            var coverResult = await DownloadSelectedCoverAsync(context, cancellationToken)
                .ConfigureAwait(true);
            if (!coverResult.IsSuccess)
            {
                return coverResult;
            }
        }

        context.EnsureActive(cancellationToken);
        return DownloadStageResult.Success(Name);
    }

    private async Task<OperationResult<DownloadStageResult>> DownloadSelectedCoverAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        await _presenter.ShowDownloadingArtifactAsync(
            context,
            "DownloadingCover",
            cancellationToken).ConfigureAwait(true);
        var metadata = context.Input.Metadata;
        var pageCover = new CoverCandidate(
            DownloadArtifactIdentity.PageCoverTransferKey,
            metadata.PageCoverAddress,
            DownloadOutputLayout.GetPageCoverPath(
                context.WorkingBasePath, metadata.PageCoverAddress));
        var mainCover = new CoverCandidate(
            DownloadArtifactIdentity.MainCoverTransferKey,
            metadata.CoverAddress,
            DownloadOutputLayout.GetMainCoverPath(
                context.WorkingBasePath, metadata.CoverAddress));
        if (context.Input.StreamType == PlayStreamType.Bangumi)
        {
            return await DownloadCoverCandidatesAsync(
                context,
                [pageCover, mainCover],
                stopAfterFirstCreated: false,
                cancellationToken).ConfigureAwait(true);
        }

        var candidates = context.Input.StreamType == PlayStreamType.Cheese
            ? new[] { pageCover, mainCover }
            : new[] { mainCover, pageCover };

        var existing = candidates.Where(candidate =>
            context.HasPublished(candidate.Key)
            || context.MissingPublishedArtifacts.ContainsKey(candidate.Key)
            || context.StagingDirectory != null
            && DownloadFileIntegrity.Check(candidate.File).IsUsable).ToArray();
        return await DownloadCoverCandidatesAsync(
            context,
            existing.Length == 0 ? candidates : existing,
            stopAfterFirstCreated: existing.Length == 0,
            cancellationToken).ConfigureAwait(true);
    }

    private async Task<OperationResult<DownloadStageResult>> DownloadCoverCandidatesAsync(
        DownloadExecutionContext context,
        IReadOnlyList<CoverCandidate> candidates,
        bool stopAfterFirstCreated,
        CancellationToken cancellationToken)
    {
        foreach (var candidate in candidates)
        {
            var result = await ProduceAndStageAsync(
                context, candidate.Key, candidate.File,
                () => _artifactWriter.DownloadCoverAsync(
                    context.TaskId, candidate.Address, candidate.File,
                    candidate.Key, cancellationToken),
                cancellationToken).ConfigureAwait(true);
            if (!result.TryGetValue(out var cover))
            {
                return StageFailure(result.Error);
            }

            var file = cover.Files.SingleOrDefault();
            if (file == null
                && context.PublishedArtifacts.TryGetValue(candidate.Key, out var publishedFile)
                && context.CheckPublishedFile(publishedFile).IsUsable)
            {
                file = publishedFile;
            }

            if (candidate.Key == DownloadArtifactIdentity.MainCoverTransferKey)
            {
                context.CoverFile = file;
            }
            else
            {
                context.PageCoverFile = file;
            }

            if (stopAfterFirstCreated && (file != null || context.HasPublished(candidate.Key)))
            {
                break;
            }
        }

        return DownloadStageResult.Success(Name);
    }

    private sealed record CoverCandidate(string Key, string Address, string File);

    private static async Task<OperationResult<DownloadArtifactWriteResult>> ProduceAndStageAsync(
        DownloadExecutionContext context,
        string key,
        string stagedFile,
        Func<Task<OperationResult<DownloadArtifactWriteResult>>> produce,
        CancellationToken cancellationToken)
    {
        if (context.HasPublished(key))
        {
            return OperationResult.Success(DownloadArtifactWriteResult.NotAvailable());
        }

        var result = context.StagingDirectory != null && DownloadFileIntegrity.Check(stagedFile).IsUsable
            ? OperationResult.Success(DownloadArtifactWriteResult.Created(stagedFile))
            : await produce().ConfigureAwait(true);
        if (!result.TryGetValue(out var artifact))
        {
            return result;
        }

        foreach (var file in artifact.Files)
        {
            context.RecordUnpublishedArtifact(key, file);
        }

        return result;
    }

    private static DownloadSubtitleWriteResult GetReusableSubtitles(DownloadExecutionContext context)
    {
        if (context.StagingDirectory == null && context.PublishedArtifacts.Count == 0)
        {
            return DownloadSubtitleWriteResult.NotAvailable();
        }

        var trackFiles = new Dictionary<long, string>();
        if (context.SubtitleTrackFiles != null)
        {
            foreach (var trackFile in context.SubtitleTrackFiles)
            {
                if (DownloadFileIntegrity.Check(trackFile.Value).IsUsable)
                {
                    trackFiles[trackFile.Key] = trackFile.Value;
                }
            }
        }

        foreach (var transferFile in context.Input.TransferFiles)
        {
            if (DownloadArtifactIdentity.TryGetSubtitleTrackIdFromTransferKey(
                    transferFile.Key,
                    out var trackId, context.TransferKeyPrefix)
                && CanReuseStagedText(context, transferFile.Key,
                    DownloadArtifactIdentity.GetSubtitleArtifactKey(trackId), transferFile.Value))
            {
                trackFiles[trackId] = transferFile.Value;
            }
        }

        foreach (var artifact in context.PublishedArtifacts)
        {
            if (DownloadArtifactIdentity.TryGetSubtitleTrackIdFromArtifactKey(
                    artifact.Key,
                    out var trackId)
                && context.CheckPublishedFile(artifact.Value).IsUsable)
            {
                trackFiles[trackId] = artifact.Value;
            }
        }

        var defaultFile = DownloadFileIntegrity.Check(context.DefaultSubtitleFile).IsUsable
            ? context.DefaultSubtitleFile
            : null;
        var defaultKey = context.TransferKeyPrefix + DownloadArtifactIdentity.DefaultSubtitleTransferKey;
        if (context.PublishedArtifacts.TryGetValue(
                DownloadArtifactIdentity.DefaultSubtitleArtifactKey,
                out var publishedDefault)
            && context.CheckPublishedFile(publishedDefault).IsUsable)
        {
            defaultFile = publishedDefault;
        }
        else if (context.Input.TransferFiles.TryGetValue(
                     defaultKey, out var stagedDefault)
                 && CanReuseStagedText(context, defaultKey,
                     DownloadArtifactIdentity.DefaultSubtitleArtifactKey, stagedDefault))
        {
            defaultFile = stagedDefault;
        }

        return DownloadSubtitleWriteResult.Created(trackFiles, defaultFile);
    }

    private static OperationResult<DownloadStageResult> StageFailure(OperationError? error)
    {
        return OperationResult.Failure<DownloadStageResult>(
            error ?? OperationError.Unexpected(
                "download.artifact.unknown",
                "A requested download artifact could not be created."));
    }

    private static bool IsDanmakuOutputUsable(
        DownloadExecutionContext context,
        DownloadDanmakuOutputPath output,
        CancellationToken cancellationToken)
    {
        return output.Kind == DownloadDanmakuOutputKind.Xml
            ? context.CheckDanmakuXml(output.File, cancellationToken).IsUsable
            : CanReuseStagedText(context, DownloadArtifactIdentity.DanmakuAssTransferKey,
                DownloadArtifactIdentity.DanmakuAssTransferKey, output.File);
    }

    private static bool CanReuseStagedText(
        DownloadExecutionContext context,
        string transferKey,
        string artifactKey,
        string file)
    {
        var confirmed = context.VerifiedPendingArtifact is { } pending && pending.Key == artifactKey
            ? context.StagingDirectory != null && Path.Combine(context.StagingDirectory, pending.FileName) == file
            : context.Input.CompletedTransferKeys.Contains(transferKey, StringComparer.Ordinal)
              && context.Input.TransferFiles.GetValueOrDefault(transferKey) == file;
        return confirmed && DownloadFileIntegrity.Check(file).IsUsable;
    }
}
