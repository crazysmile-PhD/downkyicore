using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Services.Download;

internal sealed class ValidateStage : IDownloadPipelineStage
{
    public string Name => nameof(ValidateStage);

    public Task<OperationResult<DownloadStageResult>> ExecuteAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidatedOutput = null;
        context.EnsureActive(cancellationToken);
        if (context.PublishedArtifacts.Values.Any(path => !context.CheckPublishedFile(path).IsUsable)
            || context.MissingPublishedArtifacts.Keys.Any(key => key == "media"
                ? !context.NeedsMedia
                : !context.UnpublishedArtifacts.ContainsKey(key)))
        {
            return Task.FromResult(DownloadStageResult.Failure(
                "download.validate.published-missing",
                "A previously published file is missing or could not be restored.",
                OperationErrorKind.Conflict));
        }

        var actions = DownloadActionResultEvaluator.Evaluate(context);
        var hasPublishedMedia = context.PublishedMediaPath != null;
        if (context.NeedsMedia && (!context.MediaSucceeded || !hasPublishedMedia && !File.Exists(context.OutputMedia)))
        {
            return Task.FromResult(DownloadStageResult.Failure(
                "download.validate.media",
                "The finalized media file is missing or invalid.",
                OperationErrorKind.Validation));
        }

        if (context.NeedsDanmaku &&
            DownloadOutputLayout.GetDanmakuOutputPaths(
                    context.WorkingBasePath,
                    context.Input.DanmakuSettings.OutputFormat)
                .Any(output => !HasUsableDanmakuOutput(context, output, cancellationToken)))
        {
            return Task.FromResult(DownloadStageResult.Failure(
                "download.validate.danmaku",
                "The requested danmaku file was not created or is invalid.",
                OperationErrorKind.Validation));
        }

        if (context.NeedsSubtitle && !HasCompleteSubtitleOutput(context))
        {
            return Task.FromResult(DownloadStageResult.Failure(
                "download.validate.subtitle",
                "One or more requested subtitle files were not created.",
                OperationErrorKind.Validation));
        }

        if (context.UnpublishedArtifacts.Values.Any(path =>
                !DownloadFileIntegrity.Check(path).IsUsable))
        {
            return Task.FromResult(DownloadStageResult.Failure(
                "download.validate.unpublished-invalid",
                "An unpublished download artifact is missing or invalid.",
                OperationErrorKind.Validation));
        }

        if (!actions.ContainsValue(DownloadActionResultStatus.Succeeded))
        {
            return Task.FromResult(DownloadStageResult.Failure(
                "download.validate.no-resource",
                "None of the requested download actions produced an output.",
                OperationErrorKind.NotFound));
        }

        var pending = context.UnpublishedArtifacts.ToImmutableArray();
        if (context.NeedsMedia && !hasPublishedMedia)
        {
            pending = pending.Add(new("media", context.OutputMedia!));
        }

        if (context.VerifiedPendingArtifact is { } publishing && !context.HasPublished(publishing.Key))
        {
            var inFlight = pending.FirstOrDefault(artifact => artifact.Key == publishing.Key
                && Path.GetFileName(artifact.Value) == publishing.FileName);
            if (inFlight.Key == null)
            {
                return Task.FromResult(DownloadStageResult.Failure(
                    "download.publish.reconcile",
                    "The pending download artifact could not be safely resumed.",
                    OperationErrorKind.Conflict));
            }

            pending = pending.Remove(inFlight).Insert(0, inFlight);
        }

        context.ValidatedOutput = new DownloadActionExecutionSummary(actions, pending);
        return Task.FromResult<OperationResult<DownloadStageResult>>(
            DownloadStageResult.Success(Name));
    }

    private static bool HasUsableDanmakuOutput(
        DownloadExecutionContext context,
        DownloadDanmakuOutputPath output,
        CancellationToken cancellationToken)
    {
        var key = DownloadArtifactIdentity.GetDanmakuTransferKey(output.Kind);
        if (context.PublishedArtifacts.TryGetValue(key, out var published))
        {
            return context.CheckPublishedFile(published).IsUsable;
        }

        return output.Kind == DownloadDanmakuOutputKind.Xml
            ? context.CheckDanmakuXml(output.File, cancellationToken).IsUsable
            : DownloadFileIntegrity.Check(output.File).IsUsable;
    }

    private static bool HasCompleteSubtitleOutput(DownloadExecutionContext context)
    {
        if (context.SubtitleTrackFiles == null)
        {
            return context.SubtitleFiles == null
                   || context.SubtitleFiles.All(subtitle =>
                       context.HasPublished("subtitle:" + Path.GetFileName(subtitle))
                       || File.Exists(subtitle));
        }

        if (context.DefaultSubtitleFile != null
            && !context.HasPublished(DownloadArtifactIdentity.DefaultSubtitleArtifactKey)
            && !DownloadFileIntegrity.Check(context.DefaultSubtitleFile).IsUsable)
        {
            return false;
        }

        if (context.Input.RequestedContent.DefaultSubtitleTrackId != null
            && context.DefaultSubtitleFile == null
            && !context.HasPublished(DownloadArtifactIdentity.DefaultSubtitleArtifactKey))
        {
            return false;
        }

        IEnumerable<long> trackIds =
            context.Input.RequestedContent.SelectedSubtitleTrackIds is { } selectedTrackIds
                ? selectedTrackIds
                : context.SubtitleTrackFiles.Keys;
        return trackIds.All(trackId =>
            context.SubtitleTrackFiles.TryGetValue(trackId, out var stagedFile)
            && HasUsableSubtitleTrack(context, trackId, stagedFile));
    }

    private static bool HasUsableSubtitleTrack(
        DownloadExecutionContext context,
        long trackId,
        string stagedFile)
    {
        var artifactKey = DownloadArtifactIdentity.GetSubtitleArtifactKey(trackId);
        return context.PublishedArtifacts.TryGetValue(artifactKey, out var publishedFile)
            ? context.CheckPublishedFile(publishedFile).IsUsable
            : DownloadFileIntegrity.Check(stagedFile).IsUsable;
    }
}
