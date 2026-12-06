using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Downloads;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.Video;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Services.Download;
using DownKyi.Services.Video;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Media;

internal sealed record ContentDownloadItem(
    BilibiliMediaInput Input,
    bool IsSelected,
    string? DisplayName = null,
    string? CollectionTitle = null)
{
    public static ContentDownloadItem? TryCreate(
        string? source,
        bool isSelected,
        string? displayName = null,
        string? collectionTitle = null)
    {
        return BilibiliInputParser.Parse(source) is BilibiliMediaInput input
            ? new ContentDownloadItem(input, isSelected, displayName, collectionTitle)
            : null;
    }
}

internal readonly record struct ContentDownloadBatchResult(
    int AddedCount,
    int SkippedCount,
    int DuplicateCount = 0,
    int FailedCount = 0,
    bool Submitted = false,
    string? Summary = null,
    bool NeedsAttention = false)
{
    public static ContentDownloadBatchResult FromDownloadAddResult(DownloadAddResult result, int additionalSkipped = 0)
    {
        var skipped = result.SkippedCount + additionalSkipped;
        var summary = result.Outcome is DownloadAddOutcome.Rejected or DownloadAddOutcome.Canceled or DownloadAddOutcome.Failed
            ? DownloadAddNotificationFormatter.Create(result).Message
            : null;
        if (summary != null && additionalSkipped > 0)
        {
            summary += " (" + DownloadAddNotificationFormatter.FormatCounts(
                result.AddedCount, result.DuplicateCount, result.FailedCount, skipped) + ")";
        }

        return new ContentDownloadBatchResult(
            result.AddedCount, skipped, result.DuplicateCount, result.FailedCount,
            Summary: summary,
            NeedsAttention: result.Outcome is DownloadAddOutcome.Failed or DownloadAddOutcome.Rejected
                && result.StopReason != DownloadAddStopReason.SkippedByUser);
    }
}

internal readonly record struct ContentDownloadBatchProgress(
    int ProcessedCount,
    int TotalCount);

internal sealed record ContentDownloadBatchRequest(
    IAddToDownloadSession Session,
    IReadOnlyList<ContentDownloadItem> Items,
    DownloadAddSelection Selection);

internal interface IContentInfoServiceFactory
{
    Task<IInfoService> CreateAsync(ContentDownloadItem item, CancellationToken cancellationToken);
}

internal sealed class ContentInfoServiceFactory : IContentInfoServiceFactory
{
    private readonly ISettingsStore _settingsStore;
    private readonly IVideoTagProvider _tagProvider;
    private readonly IWbiKeyProvider _wbiKeyProvider;
    private readonly IBilibiliApiClient _client;

    public ContentInfoServiceFactory(
        ISettingsStore settingsStore,
        IVideoTagProvider tagProvider,
        IWbiKeyProvider wbiKeyProvider,
        IBilibiliApiClient client)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _tagProvider = tagProvider ?? throw new ArgumentNullException(nameof(tagProvider));
        _wbiKeyProvider = wbiKeyProvider ?? throw new ArgumentNullException(nameof(wbiKeyProvider));
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<IInfoService> CreateAsync(
        ContentDownloadItem item,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (item.Input is BilibiliBvidInput or BilibiliAvidInput)
        {
            return await VideoInfoService.CreateAsync(
                item.Input,
                _settingsStore,
                _tagProvider,
                _wbiKeyProvider,
                _client,
                cancellationToken).ConfigureAwait(false);
        }

        return item.Input switch
        {
            BilibiliBangumiSeasonInput or BilibiliBangumiEpisodeInput or BilibiliBangumiMediaInput
                => await BangumiInfoService.CreateAsync(
                item.Input,
                _settingsStore,
                _client,
                cancellationToken).ConfigureAwait(false),
            BilibiliCheeseSeasonInput or BilibiliCheeseEpisodeInput
                => await CheeseInfoService.CreateAsync(
                item.Input,
                _settingsStore,
                _client,
                cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(item))
        };
    }
}

internal interface IContentDownloadCoordinator
{
    Task<ContentDownloadBatchResult?> AddAsync(
        IReadOnlyList<ContentDownloadItem> items,
        bool onlySelected,
        CancellationToken cancellationToken,
        IProgress<ContentDownloadBatchProgress>? progress = null);
}

internal interface IContentDownloadBatchProcessor
{
    Task<ContentDownloadBatchRequest?> SelectBatchAsync(
        IReadOnlyList<ContentDownloadItem> selectedItems,
        CancellationToken cancellationToken);

    Task<ContentDownloadBatchResult?> ExecuteBatchAsync(
        ContentDownloadBatchRequest request,
        IProgress<ContentDownloadBatchProgress>? progress,
        CancellationToken cancellationToken);
}

internal sealed class ContentDownloadCoordinator : IContentDownloadCoordinator, IContentDownloadBatchProcessor
{
    private readonly IAddToDownloadServiceFactory _serviceFactory;
    private readonly IContentInfoServiceFactory _infoServiceFactory;
    private readonly DownloadActionPlanner _actionPlanner;
    private readonly IAppDialogService _dialogService;
    private readonly ILogger<ContentDownloadCoordinator> _logger;

    public ContentDownloadCoordinator(
        IAddToDownloadServiceFactory serviceFactory,
        IContentInfoServiceFactory infoServiceFactory,
        DownloadActionPlanner actionPlanner,
        IAppDialogService dialogService,
        ILogger<ContentDownloadCoordinator> logger)
    {
        _serviceFactory = serviceFactory ?? throw new ArgumentNullException(nameof(serviceFactory));
        _infoServiceFactory = infoServiceFactory ?? throw new ArgumentNullException(nameof(infoServiceFactory));
        _actionPlanner = actionPlanner ?? throw new ArgumentNullException(nameof(actionPlanner));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ContentDownloadBatchResult?> AddAsync(
        IReadOnlyList<ContentDownloadItem> items,
        bool onlySelected,
        CancellationToken cancellationToken,
        IProgress<ContentDownloadBatchProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();

        var selectedItems = onlySelected
            ? items.Where(item => item.IsSelected).ToArray()
            : items.ToArray();
        if (selectedItems.Length == 0)
        {
            return new ContentDownloadBatchResult(AddedCount: 0, SkippedCount: 0);
        }

        progress?.Report(new ContentDownloadBatchProgress(
            ProcessedCount: 0,
            TotalCount: selectedItems.Length));
        var request = await SelectBatchAsync(selectedItems, cancellationToken).ConfigureAwait(true);
        return request == null
            ? null
            : await ExecuteBatchAsync(request, progress, cancellationToken).ConfigureAwait(true);
    }

    public async Task<ContentDownloadBatchRequest?> SelectBatchAsync(
        IReadOnlyList<ContentDownloadItem> selectedItems,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selectedItems);
        cancellationToken.ThrowIfCancellationRequested();
        if (selectedItems.Count == 0)
        {
            throw new ArgumentException("A download batch requires at least one item.", nameof(selectedItems));
        }

        var session = _serviceFactory.Create(ToPlayStreamType(selectedItems[0].Input));
        var selection = await session.SelectDownloadAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        return selection is { Outcome: DownloadSelectionOutcome.Accepted, Selection: { } accepted }
            ? new ContentDownloadBatchRequest(session, selectedItems.ToArray(), accepted)
            : null;
    }

    public async Task<ContentDownloadBatchResult?> ExecuteBatchAsync(
        ContentDownloadBatchRequest request,
        IProgress<ContentDownloadBatchProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var execution = await AddItemsAsync(
            request.Session,
            request.Items.ToArray(),
            request.Selection,
            progress,
            cancellationToken).ConfigureAwait(false);
        return execution.Canceled ? null : execution.BatchResult;
    }

    private Task<ContentDownloadExecutionResult> AddItemsAsync(
        IAddToDownloadSession addToDownloadSession,
        ContentDownloadItem[] items,
        DownloadAddSelection selection,
        IProgress<ContentDownloadBatchProgress>? progress,
        CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            var processedCount = 0;
            var skippedCount = 0;
            var preparedDownloads = new List<PreparedDownload>(items.Length);
            var unavailableItems = new List<DownloadUnavailableBatchPromptItem>();
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PreparedDownload? preparedDownload;
                try
                {
                    var infoService = await _infoServiceFactory
                        .CreateAsync(item, cancellationToken)
                        .ConfigureAwait(false);
                    preparedDownload = await addToDownloadSession
                        .PrepareAsync(item.Input, infoService, selection.RequestedContent, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    ContentDownloadPreparationFailureClassifier.TryClassify(
                        exception,
                        cancellationToken,
                        out var failure))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    unavailableItems.Add(CreateUnavailableItem(item, failure));
                    processedCount++;
                    ReportProgress();
                    _logger.LogWarningMessage(
                        $"A content download item could not be prepared; " +
                        $"input={DescribeInput(item.Input)}; " +
                        $"reason={failure.Reason:G}.",
                        exception);
                    continue;
                }

                if (preparedDownload == null)
                {
                    unavailableItems.Add(CreateUnavailableItem(
                        item,
                        new ContentDownloadPreparationFailure(
                            DownloadUnavailableReason.NoDownloadData)));
                }
                else
                {
                    preparedDownloads.Add(string.IsNullOrWhiteSpace(item.CollectionTitle)
                        ? preparedDownload
                        : preparedDownload with { CollectionTitle = item.CollectionTitle });
                }

                processedCount++;
                ReportProgress();
            }

            if (unavailableItems.Count > 0)
            {
                var action = await DownloadUnavailableBatchDialogContract.ShowAsync(
                    _dialogService,
                    new DownloadUnavailableBatchPrompt(unavailableItems),
                    cancellationToken).ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                if (action == DownloadUnavailableBatchAction.CancelBatch)
                {
                    return ContentDownloadExecutionResult.CanceledByUser;
                }

                skippedCount += unavailableItems.Count;
            }

            if (preparedDownloads.Count == 0)
            {
                return ContentDownloadExecutionResult.Completed(
                    new ContentDownloadBatchResult(
                        AddedCount: 0,
                        SkippedCount: skippedCount));
            }

            var finalizedDownloads = await _actionPlanner
                .PlanBatchAsync(
                    selection.RequestedContent,
                    preparedDownloads,
                    isAll: false,
                    new DownloadContentConflictChoices(),
                    cancellationToken)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (finalizedDownloads.Any(download => download.StopReason == DownloadPlanningStopReason.ReturnToSettings))
            {
                return ContentDownloadExecutionResult.CanceledByUser;
            }

            var addResult = await addToDownloadSession
                .AddToDownloadBatch(selection, finalizedDownloads, cancellationToken)
                .ConfigureAwait(false);
            return ContentDownloadExecutionResult.Completed(
                ContentDownloadBatchResult.FromDownloadAddResult(addResult, skippedCount));

            void ReportProgress()
            {
                progress?.Report(new ContentDownloadBatchProgress(
                    processedCount,
                    items.Length));
            }
        }, cancellationToken);
    }

    private static DownloadUnavailableBatchPromptItem CreateUnavailableItem(
        ContentDownloadItem item,
        ContentDownloadPreparationFailure failure)
    {
        var source = DescribeInput(item.Input);
        return new DownloadUnavailableBatchPromptItem(
            string.IsNullOrWhiteSpace(item.DisplayName) ? source : item.DisplayName.Trim(),
            source,
            failure.Reason,
            failure.ApiCode);
    }

    private static string DescribeInput(BilibiliMediaInput input) =>
        input switch
        {
            BilibiliBvidInput bvid => bvid.Bvid,
            BilibiliAvidInput avid => $"av{avid.Avid}",
            BilibiliBangumiSeasonInput season => $"ss{season.SeasonId}",
            BilibiliBangumiEpisodeInput episode => $"ep{episode.EpisodeId}",
            BilibiliBangumiMediaInput media => $"md{media.MediaId}",
            BilibiliCheeseSeasonInput season => $"cheese/ss{season.SeasonId}",
            BilibiliCheeseEpisodeInput episode => $"cheese/ep{episode.EpisodeId}",
            _ => input.CanonicalUri.AbsoluteUri
        };

    private static PlayStreamType ToPlayStreamType(BilibiliMediaInput input)
    {
        return input switch
        {
            BilibiliBvidInput or BilibiliAvidInput => PlayStreamType.Video,
            BilibiliBangumiSeasonInput or BilibiliBangumiEpisodeInput or BilibiliBangumiMediaInput
                => PlayStreamType.Bangumi,
            BilibiliCheeseSeasonInput or BilibiliCheeseEpisodeInput => PlayStreamType.Cheese,
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };
    }

    private readonly record struct ContentDownloadExecutionResult(
        bool Canceled,
        ContentDownloadBatchResult BatchResult)
    {
        public static ContentDownloadExecutionResult CanceledByUser { get; } =
            new(Canceled: true, default);

        public static ContentDownloadExecutionResult Completed(
            ContentDownloadBatchResult result) =>
            new(Canceled: false, result);
    }
}
