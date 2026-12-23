using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadPipeline : IDownloadTaskExecutor
{
    private readonly DownloadExecutionContextFactory _contextFactory;
    private readonly IReadOnlyList<IDownloadPipelineStage> _stages;
    private readonly DownloadTaskStateWriter _stateWriter;
    private readonly DownloadTaskFileService _fileService;
    private readonly DownloadTaskShutdownRecovery _shutdownRecovery;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<IDownloadPipelineStage> _interactiveStages;

    public DownloadPipeline(
        DownloadExecutionContextFactory contextFactory,
        IReadOnlyList<IDownloadPipelineStage> stages,
        IReadOnlyList<IDownloadPipelineStage> interactiveStages,
        DownloadTaskStateWriter stateWriter,
        DownloadTaskFileService fileService,
        DownloadTaskShutdownRecovery shutdownRecovery,
        ILogger logger)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _stages = stages ?? throw new ArgumentNullException(nameof(stages));
        _stateWriter = stateWriter ?? throw new ArgumentNullException(nameof(stateWriter));
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _shutdownRecovery = shutdownRecovery
            ?? throw new ArgumentNullException(nameof(shutdownRecovery));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _interactiveStages = interactiveStages ?? throw new ArgumentNullException(nameof(interactiveStages));
    }

    public async Task ExecuteAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        try
        {
            var initialization = await _contextFactory.CreateAsync(taskId, _fileService, cancellationToken)
                .ConfigureAwait(true);
            if (!initialization.TryGetValue(out var context))
            {
                LogTaskFailure(taskId, "initialize", initialization.Error);
                await _stateWriter.FailAsync(taskId,
                    DownloadActivityPresenter.CreateFailure(initialization.Error), cancellationToken)
                    .ConfigureAwait(true);
                return;
            }

            using var attempt = _logger.BeginOperationScope(DownloadDiagnosticLogger.ShortId(context.Input.StagingToken),
                DownloadDiagnosticLogger.ShortId(taskId.Value));
            var stages = context.IsInteractive ? _interactiveStages : _stages;
            var (stageResult, failedStage) = await ExecuteStagesAsync(stages, context, cancellationToken)
                .ConfigureAwait(true);
            if (stageResult.IsSuccess)
            {
                return;
            }

            LogTaskFailure(taskId, failedStage, stageResult.Error);
            var failure = DownloadActivityPresenter.CreateFailure(stageResult.Error);
            if (context.IsInteractive || stageResult.Error?.Kind == OperationErrorKind.Validation)
            {
                var cleanup = await _fileService.DeleteUnpublishedArtifactsAsync(
                    context,
                    cancellationToken).ConfigureAwait(true);
                if (cleanup.Succeeded)
                {
                    await _stateWriter.DiscardUnpublishedArtifactsAndFailAsync(
                        taskId,
                        failure,
                        cancellationToken).ConfigureAwait(true);
                    return;
                }

                _logger.LogWarningMessage(
                    "Invalid unpublished download artifacts could not be removed; delivery remains blocked.");
            }

            await _stateWriter.FailAsync(taskId, failure, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformationMessage(
                $"event=download.task.interrupted; task={DownloadDiagnosticLogger.ShortId(taskId.Value)}; reason=token");
        }
    }

    private void LogTaskFailure(DownloadTaskId taskId, string? stage, OperationError? error)
    {
        _logger.LogWarningMessage(
            $"event=download.task.failed; task={DownloadDiagnosticLogger.ShortId(taskId.Value)}; " +
            $"stage={stage ?? "unknown"}; code={error?.Code ?? "unknown"}; reason={error?.Message ?? "unknown"}");
    }

    public Task MarkFailedAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        return _stateWriter.FailIfRunnableAsync(
            taskId,
            DownloadActivityPresenter.CreateRetryableFailure(),
            cancellationToken);
    }

    public Task PersistShutdownStateAsync()
    {
        return _shutdownRecovery.PersistAsync();
    }

    internal static async Task<DownloadStageRunResult> ExecuteStagesAsync(
        IReadOnlyList<IDownloadPipelineStage> stages,
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stages);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var stage in stages)
        {
            var result = await stage.ExecuteAsync(context, cancellationToken)
                .ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                return new DownloadStageRunResult(result, stage.Name);
            }
        }

        return new DownloadStageRunResult(
            DownloadStageResult.Success(nameof(DownloadPipeline)),
            FailedStage: null);
    }

}
