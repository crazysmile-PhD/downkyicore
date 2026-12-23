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

        var hasPublishedMedia = context.PublishedMediaPath != null;
        if (context.NeedsMedia && (!context.MediaSucceeded ||
                                   !hasPublishedMedia && !DownloadFileIntegrity.Check(context.OutputMedia).IsUsable))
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

        var artifacts = context.UnpublishedArtifacts
            .Select(pair => new ValidatedDownloadArtifact(pair.Key, pair.Value, AlreadyPublished: false))
            .ToImmutableArray();
        if (context.NeedsMedia && !hasPublishedMedia)
        {
            artifacts = artifacts.Add(new("media", context.OutputMedia!, AlreadyPublished: false));
        }

        if (context.VerifiedPendingArtifact is { } publishing && !context.HasPublished(publishing.Key))
        {
            var inFlight = artifacts.FirstOrDefault(artifact => artifact.Key == publishing.Key
                && Path.GetFileName(artifact.Path) == publishing.FileName);
            if (inFlight == null)
            {
                return Task.FromResult(DownloadStageResult.Failure(
                    "download.publish.reconcile",
                    "The pending download artifact could not be safely resumed.",
                    OperationErrorKind.Conflict));
            }

            artifacts = artifacts.Remove(inFlight).Insert(0, inFlight);
        }

        artifacts = artifacts.AddRange(context.PublishedArtifacts.Select(pair =>
            new ValidatedDownloadArtifact(pair.Key, pair.Value, AlreadyPublished: true)));
        var results = ImmutableDictionary.CreateBuilder<DownloadActionKind, DownloadActionResultStatus>();
        RecordResult(DownloadActionKind.Media, context.NeedsMedia);
        RecordResult(DownloadActionKind.Danmaku, context.NeedsDanmaku);
        RecordResult(DownloadActionKind.Subtitle, context.NeedsSubtitle);
        RecordResult(DownloadActionKind.Cover, context.NeedsCover);
        if (!results.ContainsValue(DownloadActionResultStatus.Succeeded))
        {
            return Task.FromResult(DownloadStageResult.Failure(
                "download.validate.no-resource",
                "None of the requested download actions produced an output.",
                OperationErrorKind.NotFound));
        }

        context.ValidatedOutput = new DownloadActionExecutionSummary(results.ToImmutable(), artifacts);
        return Task.FromResult<OperationResult<DownloadStageResult>>(
            DownloadStageResult.Success(Name));

        void RecordResult(DownloadActionKind kind, bool requested)
        {
            if (requested)
            {
                results.Add(kind, artifacts.Any(artifact => artifact.Action == kind)
                    ? DownloadActionResultStatus.Succeeded
                    : DownloadActionResultStatus.NoResource);
            }
        }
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

        if (!context.UnpublishedArtifacts.TryGetValue(key, out var staged) || staged != output.File)
        {
            return false;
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

        if ((context.DefaultSubtitleFile != null || context.Input.RequestedContent.DefaultSubtitleTrackId != null)
            && !HasSubtitleArtifact(context, DownloadArtifactIdentity.DefaultSubtitleArtifactKey, context.DefaultSubtitleFile))
        {
            return false;
        }

        IEnumerable<long> trackIds =
            context.Input.RequestedContent.SelectedSubtitleTrackIds is { } selectedTrackIds
                ? selectedTrackIds
                : context.SubtitleTrackFiles.Keys;
        return trackIds.All(trackId =>
            context.SubtitleTrackFiles.TryGetValue(trackId, out var stagedFile)
            && HasSubtitleArtifact(context, DownloadArtifactIdentity.GetSubtitleArtifactKey(trackId), stagedFile));
    }

    private static bool HasSubtitleArtifact(
        DownloadExecutionContext context,
        string key,
        string? stagedFile) =>
        context.PublishedArtifacts.ContainsKey(key) ||
        context.UnpublishedArtifacts.TryGetValue(key, out var recordedFile) && recordedFile == stagedFile;
}
