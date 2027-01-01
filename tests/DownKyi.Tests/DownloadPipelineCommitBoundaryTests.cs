using System.Collections.Specialized;
using DownKyi.Application.Downloads;
using DownKyi.Application.Settings;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Infrastructure.Logging;
using DownKyi.Infrastructure.Settings;
using DownKyi.Infrastructure.Time;
using DownKyi.Models;
using DownKyi.Services.Download;
using DownKyi.ViewModels.DownloadManager;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ImmediateUiDispatcher = DownKyi.Tests.DownloadPipelineTestSupport.ImmediateUiDispatcher;

namespace DownKyi.Tests;

public sealed class DownloadPipelineCommitBoundaryTests
{
    [Fact]
    public async Task ResumeVerifiedPendingDurlDoesNotRequirePlayback()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(
            requestedContent: DownloadContentSelection.None with { Video = true, MediaKind = DownloadMediaKind.Durl },
            useVideoStream: true).ConfigureAwait(true);
        var oldSegment = Path.Combine(Path.GetDirectoryName(harness.PublishedOutput)!, "segment.flv");
        var transferKey = DownloadTransferKey.Create(1, "durl");
        await harness.StateWriter.RecordTransferFileAsync(
            harness.Context.TaskId, transferKey, Path.GetFileName(oldSegment), token);
        await harness.StateWriter.CompleteTransferFileAsync(harness.Context.TaskId, transferKey, token);
        await File.WriteAllBytesAsync(oldSegment, [4, 5, 6], token);
        using var locked = File.Open(oldSegment, FileMode.Open, FileAccess.Read, FileShare.None);
        await File.WriteAllBytesAsync(harness.PublishedOutput, [91], token).ConfigureAwait(true);
        var initial = await harness.FinalizeStage.ExecuteAsync(harness.Context, token).ConfigureAwait(true);
        Assert.Equal("download.publish.collision", initial.Error?.Code);
        File.Delete(harness.PublishedOutput);
        var resumed = await harness.RestoreContextAsync(token).ConfigureAwait(true);
        Assert.Equal("media", resumed.VerifiedPendingArtifact?.Key);
        Assert.True(File.Exists(harness.Output));

        Assert.Null(DownloadMediaContract.Validate(resumed, resumed.PlayUrl));
        await harness.RunRecoveryWithoutMediaSourceAsync();

        Assert.True(File.Exists(oldSegment));
        Assert.Null(harness.Store.Current);
        Assert.Equal(harness.PublishedOutput, harness.Store.History?.PublishedArtifacts["media"]);
        Assert.Equal(new byte[] { 7, 8, 9 }, await File.ReadAllBytesAsync(harness.PublishedOutput, token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingMediaIsVerifiedAtExecutionAndBeforeMoveEvenIfSizeAndTimestampMatch(bool changeAfterRestore)
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        await File.WriteAllBytesAsync(harness.PublishedOutput, [91], token).ConfigureAwait(true);
        var initial = await harness.FinalizeStage.ExecuteAsync(harness.Context, token).ConfigureAwait(true);
        Assert.Equal("download.publish.collision", initial.Error?.Code);
        File.Delete(harness.PublishedOutput);
        var pending = harness.Store.Current!;
        var originalTime = File.GetLastWriteTimeUtc(harness.Output);

        if (changeAfterRestore)
        {
            var resumed = await harness.RestoreContextAsync(token).ConfigureAwait(true);
            Assert.True(resumed.TryReuseStagedMedia());
            Assert.True((await new ValidateStage().ExecuteAsync(resumed, token)).IsSuccess);
            await ReplaceFileAsync().ConfigureAwait(true);
            var result = await harness.FinalizeStage.ExecuteAsync(resumed, token).ConfigureAwait(true);
            Assert.Equal("download.publish.reconcile", result.Error?.Code);
        }
        else
        {
            await ReplaceFileAsync().ConfigureAwait(true);
            var startup = await harness.FileService.ReconcileAtStartupAsync(pending, token).ConfigureAwait(true);
            Assert.True(startup.CanRun);
            Assert.Equal(pending.Output.PublishingArtifact, startup.Task.Output.PublishingArtifact);
            var pipeline = harness.CreatePipeline(
                NullLogger.Instance, new ReuseStagedMediaStage(), new ValidateStage(), harness.FinalizeStage);
            await pipeline.ExecuteAsync(harness.Context.TaskId, token).ConfigureAwait(true);
            Assert.Equal("download.publish.reconcile", harness.Store.Current?.Failure?.Code);
        }

        Assert.False(File.Exists(harness.PublishedOutput));
        Assert.True(File.Exists(harness.Output));
        Assert.Null(harness.Store.History);
        Assert.Equal(pending.Output.PublishingArtifact, harness.Store.Current?.Output.PublishingArtifact);

        async Task ReplaceFileAsync()
        {
            await File.WriteAllBytesAsync(harness.Output, [8, 7, 9], token).ConfigureAwait(true);
            File.SetLastWriteTimeUtc(harness.Output, originalTime);
        }
    }

    [Fact]
    public async Task UnrelatedDestinationSidecarRemainsUnrelatedAfterCompletionFailure()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(rejectCompletion: true).ConfigureAwait(true);
        var sidecar = harness.PublishedOutput + ".download";
        await File.WriteAllTextAsync(sidecar, "unrelated", token).ConfigureAwait(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.FinalizeStage.ExecuteAsync(harness.Context, token)).ConfigureAwait(true);
        Assert.Equal(harness.PublishedOutput, harness.Store.Current?.Output.PublishedArtifacts["media"]);
        var restored = await harness.RestoreContextAsync(token).ConfigureAwait(true);
        var result = await new ValidateStage().ExecuteAsync(restored, token).ConfigureAwait(true);
        Assert.True(result.IsSuccess, result.Error?.Code);
        Assert.Equal("unrelated", await File.ReadAllTextAsync(sidecar, token).ConfigureAwait(true));
    }

    [Fact]
    public async Task TruncationAfterMovePreventsSuccessfulHistory()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        harness.Store.OnMediaPublished = path => File.WriteAllBytes(path, [7]);

        var result = await harness.FinalizeStage.ExecuteAsync(harness.Context, token).ConfigureAwait(true);

        Assert.False(result.IsSuccess, $"History committed = {harness.Store.History != null}");
        Assert.Null(harness.Store.History);
        harness.AssertSourcesAndSidecarsExist();
    }

    [Theory]
    [InlineData("artifact")]
    [InlineData("mux")]
    [InlineData("validation")]
    public async Task PreCommitFailurePreservesSourcesAndRetryCheckpoint(string failedStage)
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);

        var run = await DownloadPipeline.ExecuteStagesAsync(
            [new FailureStage(failedStage), harness.FinalizeStage],
            harness.Context,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(run.Result.IsSuccess);
        Assert.Equal(failedStage, run.FailedStage);
        harness.AssertSourcesAndSidecarsExist();
        Assert.Equal(DownloadPhase.Downloading, harness.Store.Current?.Phase);
    }

    [Fact]
    public async Task ValidationFailureDeletesUnpublishedArtifactsAndFailsWithoutCompletion()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        await harness.StateWriter.ClaimTransferFileAsync(
            harness.Context.TaskId,
            "video-source",
            Path.GetFileName(harness.Video),
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        await harness.StateWriter.CompleteTransferFileAsync(
            harness.Context.TaskId,
            "video-source",
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        var provider = new ApplicationLogProvider(new ApplicationLogOptions(
            Path.Combine(Path.GetDirectoryName(harness.PublishedOutput)!, "logs")));
        await using var providerLifetime = provider.ConfigureAwait(true);
        var pipeline = harness.CreatePipeline(provider.CreateLogger(nameof(DownloadPipeline)), new ValidationFailureStage());

        await pipeline.ExecuteAsync(
            harness.Context.TaskId,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(File.Exists(harness.Output));
        Assert.False(File.Exists(harness.PublishedOutput));
        harness.AssertSourcesAndSidecarsDeleted();
        Assert.Equal(DownloadPhase.Failed, harness.Store.Current?.Phase);
        Assert.Empty(harness.Store.Current!.Plan.TransferFiles);
        Assert.Empty(harness.Store.Current.Transfer.CompletedFileKeys);
        Assert.Null(harness.Store.History);
        var failure = Assert.Single(provider.GetRecentEvents(), entry => entry.Message.Contains("event=download.task.failed", StringComparison.Ordinal));
        Assert.Contains("stage=validation; code=download.validate.synthetic-corruption; reason=Synthetic corrupt staged product.",
            failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableCompletionFailurePreservesSourcesAndRetryCheckpoint()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync(
            rejectCompletion: true).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.FinalizeStage.ExecuteAsync(
                harness.Context,
                TestContext.Current.CancellationToken)).ConfigureAwait(true);

        harness.AssertSourcesAndSidecarsExist();
        Assert.Equal(DownloadPhase.Downloading, harness.Store.Current?.Phase);
    }

    [Fact]
    public async Task FinalizeRejectsUnvalidatedArtifactsWithoutPublishing()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync(
            validateArtifacts: false).ConfigureAwait(true);

        var result = await harness.FinalizeStage.ExecuteAsync(
            harness.Context,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.finalize.unvalidated", result.Error?.Code);
        Assert.Equal(OperationErrorKind.Validation, result.Error?.Kind);
        Assert.True(File.Exists(harness.Output));
        Assert.False(File.Exists(harness.PublishedOutput));
        Assert.Equal(DownloadPhase.Downloading, harness.Store.Current?.Phase);
    }

    [Fact]
    public async Task FinalizeDoesNotPublishNfoWhenTheOnlyRequestedOutputDisappears()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(validateArtifacts: false).ConfigureAwait(true);
        var stagedNfo = harness.Context.WorkingBasePath + ".nfo";
        await File.WriteAllTextAsync(stagedNfo, "<movie/>", token).ConfigureAwait(true);
        harness.Context.RecordUnpublishedArtifact("nfo", stagedNfo);
        var validation = await new ValidateStage().ExecuteAsync(harness.Context, token).ConfigureAwait(true);
        Assert.True(validation.IsSuccess, validation.Error?.Message);
        File.Delete(harness.Output);

        var result = await harness.FinalizeStage.ExecuteAsync(harness.Context, token).ConfigureAwait(true);

        Assert.Equal("download.finalize.no-output", result.Error?.Code);
        Assert.Equal(OperationErrorKind.NotFound, result.Error?.Kind);
        Assert.True(File.Exists(stagedNfo));
        Assert.Empty(harness.Store.Current!.Output.PublishedArtifacts);
        Assert.Null(harness.Store.History);
        harness.AssertSourcesAndSidecarsExist();
    }

    [Fact]
    public async Task ReplacingMediaRequiresValidationBeforePublication()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        harness.Context.OutputMedia = harness.Context.WorkingBasePath + ".mkv";

        var result = await harness.FileService.PublishAsync(
            harness.Context, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal("download.publish.unvalidated", result.Error?.Code);
        Assert.True(File.Exists(harness.Output));
        Assert.False(File.Exists(harness.PublishedOutput));
    }

    [Fact]
    public async Task FailedRevalidationRevokesThePreviousPublicationPlan()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        File.Delete(harness.Output);
        var validation = await new ValidateStage().ExecuteAsync(harness.Context, token).ConfigureAwait(true);
        Assert.Equal("download.validate.media", validation.Error?.Code);

        var result = await harness.FinalizeStage.ExecuteAsync(harness.Context, token).ConfigureAwait(true);

        Assert.Equal("download.finalize.unvalidated", result.Error?.Code);
        Assert.Null(harness.Store.History);
    }

    [Fact]
    public async Task PublishRejectsArtifactThatBecameInvalidAfterValidation()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        await File.WriteAllBytesAsync(
            harness.Output,
            [],
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        var result = await harness.FileService.PublishAsync(
            harness.Context,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.publish.invalid", result.Error?.Code);
        Assert.Equal(OperationErrorKind.Validation, result.Error?.Kind);
        Assert.True(File.Exists(harness.Output));
        Assert.False(File.Exists(harness.PublishedOutput));
        Assert.Equal(DownloadPhase.Downloading, harness.Store.Current?.Phase);
    }

    [Fact]
    public async Task PublishingStateFailureNeverMovesCompletedStaging()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync(
            rejectPublishingStart: true).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.FinalizeStage.ExecuteAsync(
                harness.Context, TestContext.Current.CancellationToken)).ConfigureAwait(true);

        Assert.True(File.Exists(harness.Output));
        Assert.False(File.Exists(harness.PublishedOutput));
        Assert.Null(harness.Store.Current?.Output.PublishingArtifact);
        harness.AssertSourcesAndSidecarsExist();
    }

    [Fact]
    public async Task CommittedCompletionCleansOnlyTransferInputsAndSidecars()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        harness.Lists.RequestDownloadedSort(DownloadFinishedSort.DownloadDesc);
        harness.Lists.ReplaceDownloadedHistoryPage([], harness.Lists.CaptureDownloadedIds());
        var resets = 0;
        ((INotifyCollectionChanged)harness.Lists.Downloaded).CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) resets++;
        };

        var result = await harness.FinalizeStage.ExecuteAsync(
            harness.Context,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        harness.AssertSourcesAndSidecarsDeleted();
        Assert.True(File.Exists(harness.PublishedOutput));
        Assert.Null(harness.Store.Current);
        Assert.NotNull(harness.Store.History);
        Assert.Equal(harness.PublishedOutput,
            harness.Store.History.PublishedArtifacts["media"]);
        Assert.Empty(harness.Lists.Downloading);
        Assert.Single(harness.Lists.Downloaded);
        Assert.Equal(0, resets);
        Assert.Throws<InvalidOperationException>(() =>
            harness.Projections.GetRequiredDownloadingProjection(harness.Context.TaskId));
    }

    [Fact]
    public async Task FinalizePublishesValidatedAuxiliaryArtifactsOnlyAtCommitBoundary()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        var stagedNfo = Path.Combine(harness.Context.StagingDirectory!, "output.nfo");
        var publishedNfo = Path.Combine(Path.GetDirectoryName(harness.PublishedOutput)!, "output.nfo");
        await File.WriteAllTextAsync(
            stagedNfo,
            "<movie><title>validated</title></movie>",
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        harness.Context.RecordUnpublishedArtifact("nfo", stagedNfo);
        Assert.Null(harness.Context.ValidatedOutput);
        var validation = await new ValidateStage().ExecuteAsync(
            harness.Context, TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(validation.IsSuccess, validation.Error?.Message);
        Assert.False(File.Exists(publishedNfo));

        var result = await harness.FinalizeStage.ExecuteAsync(
            harness.Context,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(File.Exists(publishedNfo));
        Assert.Equal(publishedNfo, harness.Store.History?.PublishedArtifacts["nfo"]);
    }

    [Fact]
    public async Task ValidatedCoverRemainsPublishedWhenMediaCollidesAndIsRetried()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(
            validateArtifacts: false,
            requestedContent: DownloadContentSelection.None with { Audio = true, Video = true, Cover = true }).ConfigureAwait(true);
        var cover = await harness.StageCoverAsync(token).ConfigureAwait(true);
        await File.WriteAllBytesAsync(harness.PublishedOutput, [91], token).ConfigureAwait(true);

        var run = await DownloadPipeline.ExecuteStagesAsync(
            [new ValidateStage(), harness.FinalizeStage], harness.Context, token).ConfigureAwait(true);

        Assert.Equal("download.publish.collision", run.Result.Error?.Code);
        Assert.True(File.Exists(cover));
        Assert.Equal(cover, harness.Store.Current?.Output.PublishedArtifacts["cover"]);
        Assert.Equal("media", harness.Store.Current?.Output.PublishingArtifact?.Key);
        Assert.Null(harness.Store.History);
        harness.AssertSourcesAndSidecarsExist();

        File.Delete(harness.PublishedOutput);
        var retry = await harness.FinalizeStage.ExecuteAsync(harness.Context, token).ConfigureAwait(true);

        Assert.True(retry.IsSuccess, retry.Error?.Message);
        Assert.Equal(cover, harness.Store.History?.PublishedArtifacts["cover"]);
        Assert.Equal(harness.PublishedOutput, harness.Store.History?.PublishedArtifacts["media"]);
        harness.AssertSourcesAndSidecarsDeleted();
    }

    [Fact]
    public async Task ResumeFinishesThePendingMoveBeforeRepublishingADeletedCover()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(
            validateArtifacts: false,
            requestedContent: DownloadContentSelection.None with { Video = true, Cover = true }).ConfigureAwait(true);
        var cover = await harness.StageCoverAsync(token).ConfigureAwait(true);
        await File.WriteAllBytesAsync(harness.PublishedOutput, [91], token).ConfigureAwait(true);
        var run = await DownloadPipeline.ExecuteStagesAsync(
            [new ValidateStage(), harness.FinalizeStage], harness.Context, token).ConfigureAwait(true);
        Assert.Equal("download.publish.collision", run.Result.Error?.Code);
        Assert.Equal("media", harness.Store.Current?.Output.PublishingArtifact?.Key);
        File.Delete(harness.PublishedOutput);
        File.Delete(cover);

        var resumed = await harness.RestoreContextAsync(token).ConfigureAwait(true);
        Assert.Equal(cover, resumed.MissingPublishedArtifacts["cover"]);
        Assert.True(resumed.TryReuseStagedMedia());
        var replacement = resumed.WorkingBasePath + ".jpg";
        await File.WriteAllBytesAsync(replacement, [8, 9], token).ConfigureAwait(true);
        resumed.CoverFile = replacement;
        resumed.RecordUnpublishedArtifact("cover", replacement);
        var retry = await DownloadPipeline.ExecuteStagesAsync(
            [new ValidateStage(), harness.FinalizeStage], resumed, token).ConfigureAwait(true);

        Assert.True(retry.Result.IsSuccess, retry.Result.Error?.Message);
        Assert.Equal(new byte[] { 8, 9 }, await File.ReadAllBytesAsync(cover, token).ConfigureAwait(true));
        Assert.Equal(new byte[] { 7, 8, 9 }, await File.ReadAllBytesAsync(harness.PublishedOutput, token).ConfigureAwait(true));
        Assert.Equal(cover, harness.Store.History?.PublishedArtifacts["cover"]);
        Assert.Equal(harness.PublishedOutput, harness.Store.History?.PublishedArtifacts["media"]);
    }

    [Fact]
    public async Task LockedPublishedMediaIsNeitherReusableNorMissing()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        using var locked = new FileStream(harness.Output, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = harness.Context.RestorePublishedArtifact("media", harness.Output, TestContext.Current.CancellationToken);

        Assert.Equal("download.validate.published-invalid", result.Error?.Code);
        Assert.Empty(harness.Context.PublishedArtifacts);
        Assert.Empty(harness.Context.MissingPublishedArtifacts);
    }

    [Fact]
    public async Task MissingPublishedCoverStopsTheRemainingMediaBeforeCompletion()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(
            validateArtifacts: false,
            requestedContent: DownloadContentSelection.None with { Video = true, Cover = true }).ConfigureAwait(true);
        var cover = await harness.StageCoverAsync(token).ConfigureAwait(true);
        await File.WriteAllBytesAsync(harness.PublishedOutput, [91], token).ConfigureAwait(true);
        var run = await DownloadPipeline.ExecuteStagesAsync(
            [new ValidateStage(), harness.FinalizeStage], harness.Context, token).ConfigureAwait(true);
        Assert.Equal("download.publish.collision", run.Result.Error?.Code);
        Assert.True(File.Exists(cover));
        File.Delete(harness.PublishedOutput);
        var retry = harness.CreatePipeline(
            NullLogger.Instance,
            new ReuseStagedMediaStage(),
            new ValidateStage(),
            new RemovePublishedCoverStage(),
            harness.FinalizeStage);

        await retry.ExecuteAsync(harness.Context.TaskId, token).ConfigureAwait(true);

        Assert.Equal(DownloadPhase.Failed, harness.Store.Current?.Phase);
        Assert.Equal("download.validate.published-missing", harness.Store.Current?.Failure?.Code);
        Assert.Equal("media", harness.Store.Current?.Output.PublishingArtifact?.Key);
        Assert.True(File.Exists(harness.Output));
        Assert.False(File.Exists(harness.PublishedOutput));
        Assert.Null(harness.Store.History);
        harness.AssertSourcesAndSidecarsExist();
    }

    [Fact]
    public async Task DestinationLostAfterPublicationKeepsTransferCheckpointAndPreventsCompletion()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(validateArtifacts: false).ConfigureAwait(true);
        await harness.StateWriter.ClaimTransferFileAsync(
            harness.Context.TaskId, "video-source", Path.GetFileName(harness.Video), token).ConfigureAwait(true);
        await harness.StateWriter.CompleteTransferFileAsync(
            harness.Context.TaskId, "video-source", token).ConfigureAwait(true);
        harness.Store.OnMediaPublished = File.Delete;
        var pipeline = harness.CreatePipeline(
            NullLogger.Instance, new ReuseStagedMediaStage(harness.Output), new ValidateStage(), harness.FinalizeStage);

        await pipeline.ExecuteAsync(harness.Context.TaskId, token).ConfigureAwait(true);

        Assert.Equal(DownloadPhase.Failed, harness.Store.Current?.Phase);
        Assert.Equal("download.validate.published-missing", harness.Store.Current?.Failure?.Code);
        Assert.Equal(harness.PublishedOutput, harness.Store.Current?.Output.PublishedArtifacts["media"]);
        Assert.Contains("video-source", harness.Store.Current!.Transfer.CompletedFileKeys);
        Assert.False(File.Exists(harness.PublishedOutput));
        Assert.Null(harness.Store.History);
        harness.AssertSourcesAndSidecarsExist();
    }

    [Fact]
    public async Task UnrelatedSidecarAtDestinationDoesNotInvalidateTheMovedMedia()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        var sidecar = harness.PublishedOutput + ".download";
        await File.WriteAllTextAsync(sidecar, "unrelated", token).ConfigureAwait(true);

        var result = await harness.FinalizeStage.ExecuteAsync(harness.Context, token).ConfigureAwait(true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(harness.PublishedOutput, harness.Store.History?.PublishedArtifacts["media"]);
        Assert.Equal("unrelated", await File.ReadAllTextAsync(sidecar, token).ConfigureAwait(true));
    }

    [Fact]
    public async Task ClearedCoverHintCannotRevokeAnIntactValidatedDelivery()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(
            validateArtifacts: false,
            requestedContent: DownloadContentSelection.None with { Cover = true }).ConfigureAwait(true);
        var cover = await harness.StageCoverAsync(token).ConfigureAwait(true);
        var validation = await new ValidateStage().ExecuteAsync(harness.Context, token).ConfigureAwait(true);
        Assert.True(validation.IsSuccess, validation.Error?.Message);
        harness.Context.CoverFile = null;

        var result = await harness.FinalizeStage.ExecuteAsync(harness.Context, token).ConfigureAwait(true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(cover, harness.Store.History?.PublishedArtifacts["cover"]);
        Assert.True(File.Exists(cover));
    }

    [Fact]
    public async Task AnUntrackedCoverCannotAuthorizePublishingAnNfo()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(
            validateArtifacts: false,
            requestedContent: DownloadContentSelection.None with { Cover = true }).ConfigureAwait(true);
        var nfo = harness.Context.WorkingBasePath + ".nfo";
        await File.WriteAllTextAsync(nfo, "<movie/>", token).ConfigureAwait(true);
        harness.Context.RecordUnpublishedArtifact("nfo", nfo);
        harness.Context.CoverFile = harness.Context.WorkingBasePath + ".jpg";
        await File.WriteAllBytesAsync(harness.Context.CoverFile, [5], token).ConfigureAwait(true);

        var validation = await new ValidateStage().ExecuteAsync(harness.Context, token).ConfigureAwait(true);
        var publish = await harness.FileService.PublishAsync(harness.Context, token).ConfigureAwait(true);

        Assert.Equal("download.validate.no-resource", validation.Error?.Code);
        Assert.Equal("download.publish.unvalidated", publish.Error?.Code);
        Assert.True(File.Exists(nfo));
        Assert.Empty(harness.Store.Current!.Output.PublishedArtifacts);
        Assert.Null(harness.Store.History);
    }

    [Fact]
    public async Task EmptyRequiredMediaCannotPassValidationWithAValidCover()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(
            validateArtifacts: false,
            requestedContent: DownloadContentSelection.None with { Video = true, Cover = true }).ConfigureAwait(true);
        var cover = await harness.StageCoverAsync(token).ConfigureAwait(true);
        await File.WriteAllBytesAsync(harness.Output, [], token).ConfigureAwait(true);

        var result = await DownloadPipeline.ExecuteStagesAsync(
            [new ValidateStage(), harness.FinalizeStage], harness.Context, token).ConfigureAwait(true);

        Assert.Equal("download.validate.media", result.Result.Error?.Code);
        Assert.False(File.Exists(cover));
        Assert.Empty(harness.Store.Current!.Output.PublishedArtifacts);
        Assert.Null(harness.Store.History);
    }

    [Fact]
    public async Task CoverWithoutAvailableSubtitlesCompletesWithoutMedia()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = await CommitBoundaryHarness.CreateAsync(
            validateArtifacts: false,
            requestedContent: DownloadContentSelection.None with { Subtitle = true, Cover = true }).ConfigureAwait(true);
        var cover = await harness.StageCoverAsync(token).ConfigureAwait(true);

        var run = await DownloadPipeline.ExecuteStagesAsync(
            [new ValidateStage(), harness.FinalizeStage], harness.Context, token).ConfigureAwait(true);

        Assert.True(run.Result.IsSuccess, run.Result.Error?.Message);
        Assert.NotNull(harness.Store.History);
        var published = Assert.Single(harness.Store.History.PublishedArtifacts);
        Assert.Equal("cover", published.Key);
        Assert.Equal(cover, published.Value);
        Assert.True(File.Exists(cover));
        Assert.False(File.Exists(harness.PublishedOutput));
    }

    [Fact]
    public async Task PublishCollisionPreservesForeignDestinationAndCompletedStaging()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        var foreignBytes = new byte[] { 91, 0, 255, 17 };
        await File.WriteAllBytesAsync(harness.PublishedOutput, foreignBytes, TestContext.Current.CancellationToken);

        var result = await harness.FinalizeStage.ExecuteAsync(
            harness.Context, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.publish.collision", result.Error?.Code);
        Assert.Equal(foreignBytes, await File.ReadAllBytesAsync(harness.PublishedOutput, TestContext.Current.CancellationToken));
        Assert.Equal(new byte[] { 7, 8, 9 }, await File.ReadAllBytesAsync(harness.Output, TestContext.Current.CancellationToken));
        Assert.Equal(DownloadPhase.Downloading, harness.Store.Current?.Phase);
        harness.AssertSourcesAndSidecarsExist();
    }

    [Fact]
    public async Task CollisionRetryPublishesExistingStagingWithoutRepeatingEarlierStages()
    {
        using var harness = await CommitBoundaryHarness.CreateAsync().ConfigureAwait(true);
        await File.WriteAllBytesAsync(harness.PublishedOutput, [91, 0, 255, 17], TestContext.Current.CancellationToken);
        var first = await harness.FinalizeStage.ExecuteAsync(
            harness.Context, TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.False(first.IsSuccess);
        File.Delete(harness.PublishedOutput);

        var retry = await harness.FinalizeStage.ExecuteAsync(
            harness.Context, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(retry.IsSuccess);
        Assert.Equal(new byte[] { 7, 8, 9 }, await File.ReadAllBytesAsync(harness.PublishedOutput, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(harness.Output));
        Assert.Null(harness.Store.Current);
        Assert.NotNull(harness.Store.History);
        Assert.Equal(harness.PublishedOutput,
            harness.Store.History.PublishedArtifacts["media"]);
        harness.AssertSourcesAndSidecarsDeleted();
    }

    private sealed class ReuseStagedMediaStage(string? muxedPath = null) : IDownloadPipelineStage
    {
        public string Name => nameof(ReuseStagedMediaStage);

        public Task<OperationResult<DownloadStageResult>> ExecuteAsync(
            DownloadExecutionContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (muxedPath == null)
            {
                Assert.True(context.TryReuseStagedMedia());
            }
            else
            {
                Assert.False(context.TryReuseStagedMedia());
                context.OutputMedia = muxedPath;
                context.MediaSucceeded = true;
            }
            return Task.FromResult(DownloadStageResult.Success(Name));
        }
    }

    private sealed class RemovePublishedCoverStage : IDownloadPipelineStage
    {
        public string Name => nameof(RemovePublishedCoverStage);

        public Task<OperationResult<DownloadStageResult>> ExecuteAsync(
            DownloadExecutionContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Delete(context.PublishedArtifacts["cover"]);
            return Task.FromResult(DownloadStageResult.Success(Name));
        }
    }

    private sealed class FailureStage(string name) : IDownloadPipelineStage
    {
        public string Name { get; } = name;

        public Task<OperationResult<DownloadStageResult>> ExecuteAsync(
            DownloadExecutionContext context,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(DownloadStageResult.Failure(
                "test.pre-commit.failure",
                "Synthetic pre-commit failure."));
        }
    }

    private sealed class ValidationFailureStage : IDownloadPipelineStage
    {
        public string Name => "validation";

        public Task<OperationResult<DownloadStageResult>> ExecuteAsync(
            DownloadExecutionContext context,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(DownloadStageResult.Failure(
                "download.validate.synthetic-corruption",
                "Synthetic corrupt staged product.",
                OperationErrorKind.Validation));
        }
    }

    private sealed class CommitBoundaryHarness : IDisposable
    {
        private readonly string _directory;
        private readonly SettingsStore _settings;
        private readonly DownloadTaskApplicationService _tasks;
        private readonly DownloadTaskProjectionStore _projectionStore;

        private CommitBoundaryHarness(
            string directory,
            SettingsStore settings,
            DownloadTaskApplicationService tasks,
            DownloadTaskProjectionStore projectionStore,
            CommitBoundaryStore store,
            DownloadListState lists,
            DownloadExecutionContext context,
            FinalizeStage finalizeStage,
            DownloadTaskStateWriter stateWriter,
            DownloadTaskFileService fileService,
            string audio,
            string video,
            string output,
            string publishedOutput,
            DownloadTaskStaging staging)
        {
            _directory = directory;
            _settings = settings;
            _tasks = tasks;
            _projectionStore = projectionStore;
            Store = store;
            Lists = lists;
            Context = context;
            FinalizeStage = finalizeStage;
            StateWriter = stateWriter;
            FileService = fileService;
            Audio = audio;
            Video = video;
            Output = output;
            PublishedOutput = publishedOutput;
            Staging = staging;
        }

        public CommitBoundaryStore Store { get; }

        public DownloadListState Lists { get; }

        public DownloadTaskProjectionStore Projections => _projectionStore;

        public DownloadExecutionContext Context { get; }

        public FinalizeStage FinalizeStage { get; }

        public DownloadTaskStateWriter StateWriter { get; }

        public DownloadTaskFileService FileService { get; }

        public string Audio { get; }

        public string Video { get; }

        public string Output { get; }

        public string PublishedOutput { get; }

        public DownloadTaskStaging Staging { get; }

        public static async Task<CommitBoundaryHarness> CreateAsync(
            bool rejectCompletion = false,
            bool rejectPublishingStart = false,
            bool validateArtifacts = true,
            DownloadContentSelection? requestedContent = null,
            bool useVideoStream = false)
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "downkyi-pipeline-commit",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
            var store = new CommitBoundaryStore(rejectCompletion, rejectPublishingStart);
            var clock = new SystemClock();
            var historyService = DownloadHistoryService.CreateForSharedStore(store);
            var tasks = new DownloadTaskApplicationService(store, historyService, clock);
            var projectionStore = new DownloadTaskProjectionStore(
                tasks,
                historyService,
                clock);
            var stateWriter = new DownloadTaskStateWriter(tasks);
            var taskId = new DownloadTaskId(Guid.NewGuid().ToString("N"));
            var downloadBase = new DownloadBase
            {
                Id = taskId.Value,
                FilePath = Path.Combine(directory, "output")
            };
            downloadBase.NeedDownloadContent = requestedContent ?? DownloadContentSelection.None with
            {
                Audio = true,
                Video = true
            };
            var downloading = new DownloadingItem
            {
                DownloadBase = downloadBase,
                Downloading = new Downloading
                {
                    Id = taskId.Value,
                    DownloadBase = downloadBase,
                    DownloadStatus = DownloadStatus.WaitForDownload
                }
            };
            if (useVideoStream)
            {
                downloading.Downloading.PlayStreamType = DownKyi.Core.BiliApi.VideoStream.PlayStreamType.Video;
                downloadBase.Avid = 1;
                downloadBase.Bvid = "BV1test";
                downloadBase.Cid = 2;
                downloadBase.Resolution.Id = 80;
                downloadBase.VideoCodecName = "H.264/AVC";
            }
            await projectionStore.AddDownloadingAsync(
                downloading,
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            await stateWriter.StartAsync(
                taskId,
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            var lists = new DownloadListState();
            lists.AddDownloading(downloading);
            var context = DownloadExecutionContextTestFactory.Create(
                downloading,
                settings.Current);
            var staging = new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance);
            context.StagingDirectory = staging.GetDirectory(
                taskId, downloadBase.FilePath,
                projectionStore.GetRequiredSnapshot(taskId).Output.StagingToken);
            Directory.CreateDirectory(context.StagingDirectory);
            var audio = CreateTransferFile(context.StagingDirectory, "audio.m4s");
            var video = CreateTransferFile(context.StagingDirectory, "video.m4s");
            var output = context.WorkingBasePath + ".mp4";
            var publishedOutput = Path.Combine(directory, "output.mp4");
            if (context.NeedsMedia)
            {
                File.WriteAllBytes(output, [7, 8, 9]);
                context.AudioFile = audio;
                context.VideoFile = video;
                context.OutputMedia = output;
                context.MediaSucceeded = true;
            }
            if (validateArtifacts)
            {
                var validation = await new ValidateStage().ExecuteAsync(
                    context, TestContext.Current.CancellationToken).ConfigureAwait(true);
                Assert.True(validation.IsSuccess, validation.Error?.Message);
            }
            var fileService = new DownloadTaskFileService(
                NullLogger<DownloadTaskFileService>.Instance,
                staging,
                stateWriter);
            var finalizeStage = new FinalizeStage(
                projectionStore,
                stateWriter,
                new DownloadCompletionProjector(
                    lists,
                    projectionStore,
                    new ImmediateUiDispatcher()),
                fileService,
                TimeProvider.System,
                NullLogger<FinalizeStage>.Instance);
            return new CommitBoundaryHarness(
                directory,
                settings,
                tasks,
                projectionStore,
                store,
                lists,
                context,
                finalizeStage,
                stateWriter,
                fileService,
                audio,
                video,
                output,
                publishedOutput,
                staging);
        }

        public async Task<string> StageCoverAsync(CancellationToken token)
        {
            var staged = Context.WorkingBasePath + ".jpg";
            await File.WriteAllBytesAsync(staged, [1, 2, 3], token).ConfigureAwait(true);
            Context.CoverFile = staged;
            Context.RecordUnpublishedArtifact("cover", staged);
            return Path.ChangeExtension(PublishedOutput, ".jpg");
        }

        public async Task<DownloadExecutionContext> RestoreContextAsync(CancellationToken token)
        {
            var factory = new DownloadExecutionContextFactory(_projectionStore, _settings, Staging);
            var restored = await factory.CreateAsync(Context.TaskId, FileService, token).ConfigureAwait(true);
            Assert.True(restored.IsSuccess, restored.Error?.Code);
            return restored.RequireValue();
        }

        public Task RunRecoveryWithoutMediaSourceAsync() =>
            DownloadPipelineTestSupport.RunRecoveryWithoutMediaSourceAsync(
                Context.TaskId, _tasks, Lists, _projectionStore, StateWriter, _settings, Staging, FileService);

        public DownloadPipeline CreatePipeline(ILogger logger, params IDownloadPipelineStage[] stages)
        {
            return new DownloadPipeline(
                new DownloadExecutionContextFactory(_projectionStore, _settings, Staging),
                stages,
                stages,
                StateWriter,
                FileService,
                new DownloadTaskShutdownRecovery(_tasks, StateWriter),
                logger);
        }

        public void AssertSourcesAndSidecarsExist()
        {
            Assert.All(OwnedTransferPaths(), path => Assert.True(File.Exists(path), path));
        }

        public void AssertSourcesAndSidecarsDeleted()
        {
            Assert.All(OwnedTransferPaths(), path => Assert.False(File.Exists(path), path));
        }

        public void Dispose()
        {
            _projectionStore.Dispose();
            _tasks.Dispose();
            _settings.Dispose();
            Staging.CleanupCurrentSession();
            Directory.Delete(_directory, recursive: true);
            GC.SuppressFinalize(this);
        }

        private IEnumerable<string> OwnedTransferPaths()
        {
            foreach (var source in new[] { Audio, Video })
            {
                yield return source;
                yield return $"{source}.download";
            }
        }

        private static string CreateTransferFile(string directory, string name)
        {
            var path = Path.Combine(directory, name);
            File.WriteAllBytes(path, [1, 2, 3]);
            File.WriteAllBytes($"{path}.download", [5]);
            return path;
        }
    }

    private sealed class CommitBoundaryStore(
        bool rejectCompletion,
        bool rejectPublishingStart) :
        IDownloadTaskStore,
        IDownloadHistoryStore,
        IDownloadCompletionStore
    {
        public Action<string>? OnMediaPublished { get; set; }

        public DownloadTask? Current { get; private set; }

        public DownloadHistoryRecord? History { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<OperationResult> AddAsync(
            DownloadTask task,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Current = task;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<OperationResult> AddHistoryAsync(
            DownloadHistoryRecord history,
            CancellationToken cancellationToken)
        {
            History = history;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<OperationResult> UpdateAsync(
            DownloadTask task,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Current == null || Current.Version != expectedVersion)
            {
                return Task.FromResult(OperationResult.Failure(
                    new OperationError(
                        "download.store.conflict",
                        "Version conflict.",
                        OperationErrorKind.Conflict)));
            }

            if (rejectCompletion && task.Phase == DownloadPhase.Completed)
            {
                return Task.FromResult(OperationResult.Failure(
                    OperationError.Unexpected(
                        "download.store.synthetic-completion-failure",
                        "Synthetic completion persistence failure.")));
            }

            if (rejectPublishingStart && task.Output.PublishingArtifact != null &&
                Current.Output.PublishingArtifact == null)
            {
                return Task.FromResult(OperationResult.Failure(
                    OperationError.Unexpected(
                        "download.store.synthetic-publishing-failure",
                        "Synthetic publishing persistence failure.")));
            }

            if (task.Output.PublishedArtifacts.TryGetValue("media", out var media) &&
                !Current.Output.PublishedArtifacts.ContainsKey("media"))
            {
                OnMediaPublished?.Invoke(media);
            }

            Current = task;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<IReadOnlyList<DownloadStagingCleanup>> GetPendingStagingCleanupAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DownloadStagingCleanup>>([]);

        public Task<OperationResult> CompleteStagingCleanupAsync(
            DownloadStagingCleanup cleanup,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> CompleteAsync(
            DownloadTask task,
            DownloadHistoryRecord history,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Current == null || Current.Version != expectedVersion)
            {
                return Task.FromResult(OperationResult.Failure(
                    new OperationError(
                        "download.store.conflict",
                        "Version conflict.",
                        OperationErrorKind.Conflict)));
            }

            if (rejectCompletion)
            {
                return Task.FromResult(OperationResult.Failure(
                    OperationError.Unexpected(
                        "download.store.synthetic-completion-failure",
                        "Synthetic completion persistence failure.")));
            }

            Current = null;
            History = history;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<DownloadTask?> FindAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Current?.Id == taskId ? Current : null);
        }

        public Task<IReadOnlyList<DownloadTask>> GetUnfinishedAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DownloadTask>>(
                Current == null || Current.Phase == DownloadPhase.Completed ? [] : [Current]);

        public Task<bool> IsOutputPathReservedAsync(
            string basePath,
            bool ignoreCase,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(false);
        }

        public Task<IReadOnlyList<string>> GetActiveOutputReservationKeysAsync(
            bool ignoreCase,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<DownloadHistoryPage> GetHistoryPageAsync(
            DownloadHistoryCursor? cursor,
            int pageSize,
            CancellationToken cancellationToken,
            DownloadFinishedSort sort = DownloadFinishedSort.DownloadDesc) =>
            Task.FromResult(new DownloadHistoryPage(
                History == null ? [] : [History],
                null));

        public Task<OperationResult> DeleteAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken) =>
            Task.FromResult(OperationResult.Success());

        public Task<OperationResult> DeleteHistoryAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken)
        {
            History = null;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<OperationResult> ClearHistoryAsync(CancellationToken cancellationToken) =>
            Task.FromResult(OperationResult.Success());

        public Task<IReadOnlyList<QuarantinedDownloadRecord>> GetQuarantinedRecordsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QuarantinedDownloadRecord>>([]);
    }
}
