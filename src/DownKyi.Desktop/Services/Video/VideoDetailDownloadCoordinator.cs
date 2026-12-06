using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Downloads;
using DownKyi.Application.Media;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Presentation;
using DownKyi.Services.Download;
using DownKyi.Services.Media;

namespace DownKyi.Services.Video;

internal interface IVideoDetailDownloadCoordinator
{
    Task<DownloadAddResult> AddAsync(
        BilibiliMediaInput input,
        VideoInfoView videoInfoView,
        IList<VideoSection> videoSections,
        bool isAll,
        CancellationToken cancellationToken);
}

internal sealed class VideoDetailDownloadCoordinator : IVideoDetailDownloadCoordinator
{
    private readonly IAddToDownloadServiceFactory _serviceFactory;
    private readonly DownloadActionPlanner _actionPlanner;
    private readonly IDownloadBatchSubmitter _batchSubmitter;

    public VideoDetailDownloadCoordinator(
        IAddToDownloadServiceFactory serviceFactory,
        DownloadActionPlanner actionPlanner,
        IDownloadBatchSubmitter batchSubmitter)
    {
        _serviceFactory = serviceFactory ?? throw new ArgumentNullException(nameof(serviceFactory));
        _actionPlanner = actionPlanner ?? throw new ArgumentNullException(nameof(actionPlanner));
        _batchSubmitter = batchSubmitter ?? throw new ArgumentNullException(nameof(batchSubmitter));
    }

    public async Task<DownloadAddResult> AddAsync(
        BilibiliMediaInput input,
        VideoInfoView videoInfoView,
        IList<VideoSection> videoSections,
        bool isAll,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(videoInfoView);
        ArgumentNullException.ThrowIfNull(videoSections);
        cancellationToken.ThrowIfCancellationRequested();

        var streamType = input switch
        {
            BilibiliBvidInput or BilibiliAvidInput => PlayStreamType.Video,
            BilibiliBangumiSeasonInput or BilibiliBangumiEpisodeInput or BilibiliBangumiMediaInput
                => PlayStreamType.Bangumi,
            BilibiliCheeseSeasonInput or BilibiliCheeseEpisodeInput => PlayStreamType.Cheese,
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };

        var addService = _serviceFactory.Create(streamType);
        var selectedPages = videoSections.SelectMany(section => section.VideoPages)
            .Where(page => isAll || page.IsSelected)
            .Take(2)
            .ToArray();
        var snapshot = VideoDownloadSnapshot.Capture(videoInfoView, videoSections);
        var flow = await DownloadAddCoordinator.AddToDownloadIfSelectionAcceptedAsync(
            () => addService.SelectDownloadAsync(
                selectedPages.Length == 1 ? selectedPages[0] : null,
                cancellationToken),
            async selection =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _batchSubmitter.SubmitAsync(
                    string.IsNullOrWhiteSpace(snapshot.Video.Title) ? input.CanonicalUri.ToString() : snapshot.Video.Title,
                    async (progress, batchToken) =>
                    {
                        progress.Report(new ContentDownloadBatchProgress(0, 1));
                        var preparedDownload = await addService
                            .PrepareAsync(snapshot.Video, snapshot.Sections, selection.RequestedContent, isAll, batchToken)
                            .ConfigureAwait(false);
                        progress.Report(new ContentDownloadBatchProgress(1, 1));
                        var finalizedDownload = await _actionPlanner
                            .PlanAsync(selection.RequestedContent, preparedDownload, isAll,
                                new DownloadContentConflictChoices(), batchToken)
                            .ConfigureAwait(false);
                        var result = await addService
                            .AddToDownloadBatch(selection, [finalizedDownload], batchToken)
                            .ConfigureAwait(false);
                        return new ContentDownloadBatchResult(
                            result.AddedCount, result.SkippedCount, result.DuplicateCount, result.FailedCount,
                            Summary: DownloadAddNotificationFormatter.Create(result).Message,
                            NeedsAttention: result.Outcome is DownloadAddOutcome.Failed or DownloadAddOutcome.Rejected
                                && result.StopReason != DownloadAddStopReason.SkippedByUser);
                    },
                    cancellationToken).ConfigureAwait(false);
                return DownloadAddResult.Submitted;
            },
            cancellationToken).ConfigureAwait(true);
        return flow.Outcome switch
        {
            DownloadAddFlowOutcome.Completed => flow.Value
                ?? throw new InvalidOperationException("A completed download operation requires a result."),
            DownloadAddFlowOutcome.SelectionCanceled => DownloadAddResult.Stopped(
                DownloadAddOutcome.Canceled,
                DownloadAddStopReason.SelectionCanceled),
            DownloadAddFlowOutcome.SelectionUnavailable => DownloadAddResult.Stopped(
                DownloadAddOutcome.Failed,
                DownloadAddStopReason.SelectionUnavailable),
            _ => throw new InvalidOperationException(
                $"Unsupported download flow outcome: {flow.Outcome:G}.")
        };
    }
}
