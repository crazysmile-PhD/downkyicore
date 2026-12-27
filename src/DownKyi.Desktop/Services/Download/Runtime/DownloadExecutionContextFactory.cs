using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Settings;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Services.Download;

internal sealed class DownloadExecutionContextFactory
{
    private readonly DownloadTaskProjectionStore _projectionStore;
    private readonly ISettingsStore _settingsStore;
    private readonly DownloadTaskStaging? _staging;

    public DownloadExecutionContextFactory(
        DownloadTaskProjectionStore projectionStore,
        ISettingsStore settingsStore,
        DownloadTaskStaging? staging = null)
    {
        _projectionStore = projectionStore
            ?? throw new ArgumentNullException(nameof(projectionStore));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _staging = staging;
    }

    public async Task<OperationResult<DownloadExecutionContext>> CreateAsync(
        DownloadTaskId taskId,
        DownloadTaskFileService fileService,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ArgumentNullException.ThrowIfNull(fileService);
        cancellationToken.ThrowIfCancellationRequested();
        var task = _projectionStore.GetRequiredSnapshot(taskId);
        DownloadPublishingArtifact? verifiedPending = null;
        if (task.Output.PublishingArtifact != null)
        {
            var (reconciled, canRun) = await fileService.ReconcilePublishingAsync(task, cancellationToken)
                .ConfigureAwait(false);
            if (!canRun)
            {
                return OperationResult.Failure<DownloadExecutionContext>(new OperationError(
                    "download.publish.reconcile",
                    "Pending publication could not be safely reconciled.",
                    OperationErrorKind.Conflict));
            }

            verifiedPending = reconciled.Output.PublishingArtifact;
        }

        // Reconciliation publishes a committed snapshot. Freeze only that state.
        return TryCreate(taskId, verifiedPending, cancellationToken);
    }

    public DownloadExecutionContext Create(DownloadTaskId taskId) =>
        TryCreate(taskId, null, CancellationToken.None).RequireValue();

    private OperationResult<DownloadExecutionContext> TryCreate(
        DownloadTaskId taskId,
        DownloadPublishingArtifact? verifiedPending,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        var task = _projectionStore.GetRequiredSnapshot(taskId);
        var settings = _settingsStore.Current;
        var context = new DownloadExecutionContext(
            taskId,
            CreateInput(task, settings),
            EnsureActive)
        {
            VerifiedPendingArtifact = verifiedPending
        };
        if (_staging != null)
        {
            context.StagingDirectory = _staging.GetDirectory(
                taskId, task.Output.BasePath, task.Output.StagingToken);
        }

        foreach (var artifact in task.Output.PublishedArtifacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var restored = context.RestorePublishedArtifact(artifact.Key, artifact.Value, cancellationToken);
            if (!restored.IsSuccess)
            {
                return OperationResult.Failure<DownloadExecutionContext>(restored.Error!);
            }
        }

        return OperationResult.Success(context);
    }

    internal static DownloadExecutionInput CreateInput(
        DownloadTask task,
        ApplicationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(settings);
        var danmakuSettings = settings.Danmaku with
        {
            OutputFormat = ResolveDanmakuOutputFormat(
                task.Plan.RequestedContent,
                task.Plan.TransferFiles,
                task.Output.PublishedArtifacts,
                settings.Danmaku.OutputFormat)
        };
        return new DownloadExecutionInput(
            task.Metadata,
            task.Plan.RequestedContent,
            task.Plan.TransferFiles,
            task.Transfer.CompletedFileKeys,
            task.Output.BasePath,
            task.Output.StagingToken,
            (Core.BiliApi.VideoStream.PlayStreamType)task.Plan.StreamType,
            task.Plan.NfoRequest,
            settings.Video,
            danmakuSettings,
            settings.Network.HighSpeedDownloadMode == AllowStatus.Yes ? settings.Network.Split : 0);
    }

    private static DanmakuOutputFormat ResolveDanmakuOutputFormat(
        DownloadContentSelection requestedContent,
        ImmutableDictionary<string, string> transferFiles,
        ImmutableDictionary<string, string> publishedArtifacts,
        DanmakuOutputFormat currentFormat)
    {
        if (requestedContent.DanmakuOutputFormat is { } plannedFormat)
        {
            return plannedFormat switch
            {
                DownloadDanmakuOutputFormat.Ass => DanmakuOutputFormat.Ass,
                DownloadDanmakuOutputFormat.Xml => DanmakuOutputFormat.Xml,
                DownloadDanmakuOutputFormat.Ass | DownloadDanmakuOutputFormat.Xml =>
                    DanmakuOutputFormat.AssAndXml,
                _ => throw new InvalidOperationException(
                    "The planned danmaku output format is invalid.")
            };
        }

        var hasAss = transferFiles.ContainsKey(DownloadArtifactIdentity.DanmakuAssTransferKey);
        var hasXml = transferFiles.ContainsKey(DownloadArtifactIdentity.DanmakuXmlTransferKey);
        if (!hasAss && !hasXml && currentFormat == DanmakuOutputFormat.AssAndXml)
        {
            return currentFormat;
        }

        hasAss |= publishedArtifacts.ContainsKey(DownloadArtifactIdentity.DanmakuAssTransferKey);
        hasXml |= publishedArtifacts.ContainsKey(DownloadArtifactIdentity.DanmakuXmlTransferKey);
        return (hasAss, hasXml) switch
        {
            (true, true) => DanmakuOutputFormat.AssAndXml,
            (true, false) => DanmakuOutputFormat.Ass,
            (false, true) => DanmakuOutputFormat.Xml,
            _ => currentFormat
        };
    }

    private void EnsureActive(
        DownloadTaskId taskId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (_projectionStore.GetRequiredSnapshot(taskId).Phase)
        {
            case DownloadPhase.Downloading:
                return;
            // A resume can return this task to the queue before the previous worker exits.
            case DownloadPhase.Pausing or DownloadPhase.Paused or DownloadPhase.Queued:
                throw new DownloadPausedException();
            default:
                throw new OperationCanceledException("Task is no longer active.");
        }
    }
}
