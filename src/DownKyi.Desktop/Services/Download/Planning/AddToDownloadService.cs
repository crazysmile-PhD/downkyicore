using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Downloads;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Domain.Downloads;
using DownKyi.Presentation;
using DownKyi.Services.Video;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class AddToDownloadService : IAddToDownloadSession
{
    private readonly DownloadTaskAdmissionService _admission;
    private readonly DownloadMovieMetadataBuilder _metadataBuilder;
    private readonly ISettingsStore _settingsStore;
    private readonly IAppDialogService _dialogService;
    private readonly ILogger<AddToDownloadService> _logger;
    private readonly DownloadPreparationService _preparationService;
    public AddToDownloadService(
        PlayStreamType streamType,
        DownloadTaskAdmissionService admission,
        DownloadMovieMetadataBuilder metadataBuilder,
        ISettingsStore settingsStore,
        IVideoTagProvider tagProvider,
        IWbiKeyProvider wbiKeyProvider,
        IBilibiliApiClient client,
        IAppDialogService dialogService,
        ILogger<AddToDownloadService> logger)
    {
        _admission = admission ?? throw new ArgumentNullException(nameof(admission));
        _metadataBuilder = metadataBuilder ?? throw new ArgumentNullException(nameof(metadataBuilder));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(tagProvider);
        ArgumentNullException.ThrowIfNull(wbiKeyProvider);
        ArgumentNullException.ThrowIfNull(client);
        _preparationService = new DownloadPreparationService(
            streamType,
            settingsStore,
            tagProvider,
            wbiKeyProvider,
            client,
            logger);
    }
    public Task<PreparedDownload> PrepareAsync(
        VideoInfoView videoInfoView,
        IList<VideoSection> videoSections,
        DownloadContentSelection requestedContent,
        bool isAll,
        CancellationToken cancellationToken = default)
    {
        return _preparationService.PrepareAsync(
            videoInfoView,
            videoSections,
            requestedContent,
            isAll,
            cancellationToken);
    }
    public Task<PreparedDownload?> PrepareAsync(
        BilibiliMediaInput input,
        IInfoService videoInfoService,
        DownloadContentSelection requestedContent,
        CancellationToken cancellationToken = default)
    {
        return _preparationService.PrepareAsync(
            input,
            videoInfoService,
            requestedContent,
            cancellationToken);
    }
    public async Task<DownloadSelectionResult> SelectDownloadAsync(
        VideoPage? subtitlePage = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var videoSettings = _settingsStore.Current.Video;
        var content = videoSettings.Content;
        string directory;
        DownloadContentSelection requestedContent;
        if (subtitlePage?.IsInteractive == true || videoSettings.ShowDownloadSettings ||
            (content.DownloadSubtitle && content.PreferredSubtitleLanguage == SubtitleLanguagePreference.Unspecified))
        {
            var result = await _dialogService.ShowAsync(
                DownloadSettingsDialog.CreateRequestForPage(subtitlePage is null ? null :
                    new DownloadSettingsDialog.SubtitlePage(subtitlePage.Avid, subtitlePage.Bvid, subtitlePage.Cid, subtitlePage.IsInteractive)),
                cancellationToken).ConfigureAwait(true);
            if (DownloadSettingsDialog.DecodeResult(result) is not { } dialogSelection)
            {
                return DownloadSelectionResult.Canceled;
            }

            directory = dialogSelection.Directory;
            requestedContent = dialogSelection.RequestedContent;
        }
        else
        {
            directory = videoSettings.SaveVideoRootPath;
            requestedContent = new DownloadContentSelection(
                content.DownloadAudio, content.DownloadVideo, content.DownloadDanmaku,
                content.DownloadSubtitle, content.DownloadCover)
            {
                PreferredSubtitleLanguage = content.PreferredSubtitleLanguage,
                PreferredSubtitleType = content.PreferredSubtitleType
            };
        }
        if (string.IsNullOrEmpty(directory))
        {
            return DownloadSelectionResult.Unavailable;
        }
        if (!Directory.Exists(Directory.GetDirectoryRoot(directory)))
        {
            var alert = new AlertService(_dialogService);
            await alert
                .ShowError(DictionaryResource.GetString("DriveNotFound"), cancellationToken)
                .ConfigureAwait(true);
            return DownloadSelectionResult.Unavailable;
        }
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
        return DownloadSelectionResult.Accepted(
            new DownloadAddSelection(directory, requestedContent));
    }

    public async Task<DownloadAddResult> AddToDownloadBatch(
        DownloadAddSelection selection,
        IReadOnlyList<FinalizedDownload> finalizedDownloads,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(finalizedDownloads);
        cancellationToken.ThrowIfCancellationRequested();
        if (finalizedDownloads.Count == 1 && finalizedDownloads[0].StopReason != null)
        {
            return DownloadAddResult.FromPlan(finalizedDownloads[0]);
        }

        var settings = _settingsStore.Current;
        var addedCount = 0;
        var duplicateCount = 0;
        var failedCount = 0;
        var skippedCount = finalizedDownloads.Sum(download => download.SkippedCount);
        var pending = CreatePendingDownloads(finalizedDownloads);
        try
        {
            var decisions = new Dictionary<int, bool>();
            var items = pending.Select(download => download.Key).ToArray();
            DownloadDuplicateReview review;
            while (true)
            {
                review = await _admission.ReviewDuplicatesAsync(items, cancellationToken).ConfigureAwait(true);
                var undecided = review.CompletedDuplicateIndices.Where(id => !decisions.ContainsKey(id)).ToHashSet();
                if (undecided.Count == 0) break;
                var completedNames = pending
                    .Where((_, index) => undecided.Contains(index))
                    .Select(download => GetDisplayName(download.Page))
                    .ToArray();
                var redownloadCompleted = await DownloadDuplicateBatchDialogContract.ShowAsync(
                    _dialogService,
                    new DownloadDuplicateBatchPrompt(
                        completedNames,
                        review.ActiveDuplicateIndices.Count),
                    cancellationToken).ConfigureAwait(true) ==
                    DownloadDuplicateBatchAction.RedownloadCompleted;
                foreach (var id in undecided)
                {
                    decisions[id] = redownloadCompleted;
                }
            }

            Dictionary<DownloadDuplicateKey, DownloadTaskId>? committed =
                review.ActiveDuplicateIndices.Count > 0 ? new() : null;
            for (var id = 0; id < pending.Count; id++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var download = pending[id];
                var completedDuplicate = review.CompletedDuplicateIndices.Contains(id);
                if (completedDuplicate && !decisions.GetValueOrDefault(id))
                {
                    duplicateCount++;
                    continue;
                }

                if (committed != null && review.ActiveDuplicateIndices.Contains(id) &&
                    await _admission.IsBatchDuplicateAsync(download.Key, committed, cancellationToken).ConfigureAwait(true))
                {
                    duplicateCount++;
                    continue;
                }

                try
                {
                    var page = download.Page;
                    var draft = DownloadTaskDraftFactory.Create(
                        selection.Directory, page.Video, download.Section, download.SectionCount, page.Page,
                        page.VideoQuality, page.AudioQualityFormat, page.AvailableMedia, settings,
                        page.FinalizedContent, download.CollectionTitle);
                    if (draft.PlayStreamType == PlayStreamType.Bangumi && !download.OwnsMainCover)
                        draft.DownloadBase.CoverUrl = string.Empty;

                    if (settings.Video.Content.GenerateMovieMetadata && page.FinalizedContent.Video)
                    {
                        draft.NfoRequest = await _metadataBuilder
                            .BuildAsync(page.Video, page.Page, cancellationToken)
                            .ConfigureAwait(true);
                    }
                    var admitted = await _admission
                        .AdmitAsync(draft, cancellationToken, redownloadCompleted: completedDuplicate)
                        .ConfigureAwait(true);
                    if (!admitted)
                    {
                        duplicateCount++;
                        continue;
                    }

                    if (committed != null)
                        committed[download.Key] = new DownloadTaskId(draft.DownloadBase.Id);
                    addedCount++;
                }
                catch (DownloadRuntimeUnavailableException exception)
                {
                    failedCount++;
                    _logger.LogWarningMessage("Download task admission rejected because runtime is unavailable.", exception);
                    var alert = new AlertService(_dialogService);
                    await alert
                        .ShowError(
                            DictionaryResource.GetString("DownloadRuntimeUnavailable"),
                            cancellationToken)
                        .ConfigureAwait(true);
                    return DownloadAddResult.FromCounts(
                        addedCount,
                        duplicateCount,
                        failedCount,
                        skippedCount,
                        DownloadAddStopReason.RuntimeUnavailable);
                }
                catch (IOException exception)
                {
                    failedCount++;
                    _logger.LogWarningMessage("Download task admission failed.", exception);
                    var alert = new AlertService(_dialogService);
                    await alert
                        .ShowError(
                            DownloadActivityPresenter.CreateAdmissionError(exception),
                            cancellationToken)
                    .ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException exception) when (
            cancellationToken.IsCancellationRequested
            && (addedCount > 0 || duplicateCount > 0 || failedCount > 0
                || skippedCount > 0))
        {
            throw new DownloadAddCanceledException(
                DownloadAddResult.CanceledWithProgress(
                    addedCount,
                    duplicateCount,
                    failedCount,
                    skippedCount),
                exception,
                cancellationToken);
        }

        return DownloadAddResult.FromCounts(
            addedCount,
            duplicateCount,
            failedCount,
            skippedCount,
            failedCount > 0 ? DownloadAddStopReason.TaskAdmissionFailed : null);
    }

    private static List<PendingDownload> CreatePendingDownloads(IReadOnlyList<FinalizedDownload> finalizedDownloads)
    {
        var pending = new List<PendingDownload>();
        foreach (var download in finalizedDownloads.Where(download => download.StopReason == null))
        {
            var bangumiMainCoverAssigned = false;
            foreach (var section in download.Sections)
            {
                foreach (var page in section.Pages)
                {
                    var key = DownloadDuplicateKey.From(page.Page.Cid, page.FinalizedContent);
                    var ownsMainCover = key.Cover && !bangumiMainCoverAssigned
                        && !string.IsNullOrWhiteSpace(page.Video.CoverUrl)
                        && DownloadTaskDraftFactory.GetStreamType(page.Video) == PlayStreamType.Bangumi;
                    bangumiMainCoverAssigned |= ownsMainCover;
                    pending.Add(new PendingDownload(
                        key, page, section.Section, download.Sections.Count, download.CollectionTitle, ownsMainCover));
                }
            }
        }

        return pending;
    }

    private static string GetDisplayName(FinalizedDownloadPage page) =>
        string.Equals(page.Video.Title, page.Page.Name, StringComparison.Ordinal)
            ? page.Page.Name
            : $"{page.Video.Title} - {page.Page.Name}";

    private sealed record PendingDownload(
        DownloadDuplicateKey Key,
        FinalizedDownloadPage Page,
        VideoSection Section,
        int SectionCount,
        string? CollectionTitle,
        bool OwnsMainCover);
}
