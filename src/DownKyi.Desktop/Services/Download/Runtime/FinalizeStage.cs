using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Core.Utils;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class FinalizeStage : IDownloadPipelineStage
{
    private readonly DownloadTaskProjectionStore _projectionStore;
    private readonly DownloadTaskStateWriter _stateWriter;
    private readonly DownloadCompletionProjector _completionProjector;
    private readonly DownloadTaskFileService _fileService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FinalizeStage> _logger;

    public FinalizeStage(
        DownloadTaskProjectionStore projectionStore,
        DownloadTaskStateWriter stateWriter,
        DownloadCompletionProjector completionProjector,
        DownloadTaskFileService fileService,
        TimeProvider timeProvider,
        ILogger<FinalizeStage> logger)
    {
        _projectionStore = projectionStore
            ?? throw new ArgumentNullException(nameof(projectionStore));
        _stateWriter = stateWriter ?? throw new ArgumentNullException(nameof(stateWriter));
        _completionProjector = completionProjector
            ?? throw new ArgumentNullException(nameof(completionProjector));
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => nameof(FinalizeStage);

    public async Task<OperationResult<DownloadStageResult>> ExecuteAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.EnsureActive(cancellationToken);
        if (context.ValidatedOutput is not { } validated)
        {
            return DownloadStageResult.Failure(
                "download.finalize.unvalidated",
                "Download artifacts cannot be published before validation succeeds.",
                OperationErrorKind.Validation);
        }

        if (!validated.HasUsableOutput(context))
        {
            var destinations = DownloadTaskFileService.CheckPublishedDestinations(context, validated);
            if (!destinations.IsSuccess)
            {
                return OperationResult.Failure<DownloadStageResult>(destinations.Error!);
            }

            return DownloadStageResult.Failure(
                "download.finalize.no-output",
                "A download cannot complete without a successful requested action.",
                OperationErrorKind.NotFound);
        }

        var published = await _fileService.PublishAsync(context, cancellationToken).ConfigureAwait(true);
        if (!published.IsSuccess)
        {
            return OperationResult.Failure<DownloadStageResult>(published.Error!);
        }

        var snapshot = _projectionStore.GetRequiredSnapshot(context.TaskId);
        var completion = CreateCompletionSummary(snapshot.Transfer.MaximumBytesPerSecond, _timeProvider);
        if (snapshot.Output.FileSizeText == null && context.PublishedMediaLength is { } length)
        {
            // Older tasks may have published the media before recording its size.
            completion = completion with { RecoveredFileSizeText = Format.FormatFileSize(length) };
        }

        DownloadTask? completedTask = null;
        try
        {
            await _projectionStore.ApplyHistoryMutationAsync(async () =>
            {
                completedTask = await _stateWriter.CompleteAsync(
                    context.TaskId, completion, cancellationToken).ConfigureAwait(true);
                _logger.LogInformationMessage(
                    $"event=download.task.completed; task={DownloadDiagnosticLogger.ShortId(completedTask.Id.Value)}; " +
                    $"attempt={DownloadDiagnosticLogger.ShortId(completedTask.Output.StagingToken)}");
                await _completionProjector.ProjectAsync(context, completedTask).ConfigureAwait(true);
            }, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            if (completedTask != null)
            {
                await _fileService.CleanupStagingAsync(completedTask).ConfigureAwait(true);
            }
        }

        return DownloadStageResult.Success(Name);
    }

    internal static DownloadCompletion CreateCompletionSummary(
        long maximumBytesPerSecond,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var finishedTimestamp = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var epoch = TimeZoneInfo.ConvertTimeFromUtc(
            new DateTime(1970, 1, 1),
            TimeZoneInfo.Local);
        var finishedTime = epoch.AddSeconds(finishedTimestamp)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return new DownloadCompletion(
            finishedTimestamp,
            finishedTime,
            Format.FormatSpeedWithBandwidth(maximumBytesPerSecond));
    }
}
