using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Domain.Downloads;

namespace DownKyi.Services.Download;

internal enum DownloadPlanningStopReason
{
    NoContentRequested,
    NoPagesSelected,
    NoAvailableContent,
    SkippedByUser
}

internal sealed class DownloadActionPlanner
{
    private readonly DownloadContentConflictResolver _conflictResolver;
    private readonly ISettingsStore? _settingsStore;

    public DownloadActionPlanner(DownloadContentConflictResolver conflictResolver, ISettingsStore? settingsStore = null)
    {
        _conflictResolver = conflictResolver
            ?? throw new ArgumentNullException(nameof(conflictResolver));
        _settingsStore = settingsStore;
    }

    public async Task<FinalizedDownload> PlanAsync(
        DownloadContentSelection requestedContent,
        PreparedDownload preparedDownload,
        bool isAll,
        DownloadContentConflictChoices choices,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preparedDownload);
        var finalized = await PlanBatchAsync(
            requestedContent,
            [preparedDownload],
            isAll,
            choices,
            cancellationToken).ConfigureAwait(true);
        return finalized[0];
    }

    public async Task<IReadOnlyList<FinalizedDownload>> PlanBatchAsync(
        DownloadContentSelection requestedContent,
        IReadOnlyList<PreparedDownload> preparedDownloads,
        bool isAll,
        DownloadContentConflictChoices choices,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestedContent);
        ArgumentNullException.ThrowIfNull(preparedDownloads);
        ArgumentNullException.ThrowIfNull(choices);
        cancellationToken.ThrowIfCancellationRequested();
        var preparedDownloadSnapshot = preparedDownloads.ToArray();

        var actionableContent = requestedContent.SubtitleTrackSelection ==
                                DownloadSubtitleTrackSelection.NoTracksSelected
            ? requestedContent with
            {
                Subtitle = false,
                SelectedSubtitleTrackIds = null,
                DefaultSubtitleTrackId = null
            }
            : requestedContent;
        if (!actionableContent.HasAnyRequestedAction)
        {
            return preparedDownloadSnapshot.Select(preparedDownload => EmptyPlan(
                    preparedDownload,
                    DownloadPlanningStopReason.NoContentRequested,
                    candidateCount: 0,
                    skippedCount: 0))
                .ToArray();
        }

        var qualityItems = CollectQualitySubstitutionItems(
            actionableContent,
            preparedDownloadSnapshot,
            isAll,
            _settingsStore?.Current.Video.VideoCodecs ?? 7);
        DownloadContentConflictAction? qualityAction = null;
        var selectedQualities = new Dictionary<PreparedDownloadPage, (DownloadContentConflictPromptItem Item, DownloadQualityChoice Choice)>(ReferenceEqualityComparer.Instance);
        if (qualityItems.Count > 0)
        {
            var decision = await _conflictResolver
                .ResolveQualitySubstitutionBatchAsync(qualityItems.Select(entry => entry.Item).ToArray(), cancellationToken)
                .ConfigureAwait(true);
            qualityAction = decision.Action;
            if (decision.Action == DownloadContentConflictAction.UseAvailableContent && decision.QualityChoices != null)
            {
                foreach (var choice in decision.QualityChoices)
                {
                    if (choice.ItemIndex < 0 || choice.ItemIndex >= qualityItems.Count)
                        throw new InvalidOperationException("A quality choice referenced an unknown page.");
                    var entry = qualityItems[choice.ItemIndex];
                    if (!selectedQualities.TryAdd(entry.Page, (entry.Item, choice)))
                        throw new InvalidOperationException("A quality choice was supplied more than once for a page.");
                }
            }
        }

        var results = new List<FinalizedDownload>(preparedDownloadSnapshot.Length);
        var acceptedChoices = new List<DownloadQualityChoice>();
        foreach (var preparedDownload in preparedDownloadSnapshot)
        {
            results.Add(await PlanPreparedDownloadAsync(
                requestedContent,
                actionableContent,
                preparedDownload,
                isAll,
                choices,
                qualityAction,
                selectedQualities,
                acceptedChoices,
                cancellationToken).ConfigureAwait(true));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var lastVideo = acceptedChoices.LastOrDefault(choice => choice.VideoChanged && choice.Video != null)?.Video?.Quality;
        var lastAudio = acceptedChoices.LastOrDefault(choice => choice.AudioChanged && choice.AudioId != null)?.AudioId;
        var audioPreference = lastAudio is { } audioId ? PlaybackQualityCatalog.GetAudioPreferenceId(audioId) : null;
        if (_settingsStore != null && (lastVideo != null || audioPreference != null))
        {
            _settingsStore.Update(settings => settings with
            {
                Video = settings.Video with
                {
                    Quality = lastVideo ?? settings.Video.Quality,
                    AudioQuality = audioPreference ?? settings.Video.AudioQuality
                }
            });
        }

        return results;
    }

    private async Task<FinalizedDownload> PlanPreparedDownloadAsync(
        DownloadContentSelection requestedContent,
        DownloadContentSelection actionableContent,
        PreparedDownload preparedDownload,
        bool isAll,
        DownloadContentConflictChoices choices,
        DownloadContentConflictAction? qualityAction,
        Dictionary<PreparedDownloadPage, (DownloadContentConflictPromptItem Item, DownloadQualityChoice Choice)> selectedQualities,
        List<DownloadQualityChoice> acceptedChoices,
        CancellationToken cancellationToken)
    {
        var candidateCount = 0;
        var unavailableCount = 0;
        var skippedCount = 0;
        var sections = new List<FinalizedDownloadSection>(preparedDownload.Sections.Count);
        foreach (var preparedSection in preparedDownload.Sections)
        {
            var pages = new List<FinalizedDownloadPage>(preparedSection.Pages.Count);
            foreach (var preparedPage in preparedSection.Pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = preparedPage.Page;
                if (!isAll && !page.IsSelected)
                {
                    continue;
                }

                candidateCount++;
                var conflict = DownloadContentConflict.Find(
                    actionableContent,
                    preparedPage.AvailableMedia,
                    preparedPage.QualitySubstitutions);
                DownloadPageResolution resolution;
                if (conflict == null)
                {
                    resolution = DownloadPageResolution.Finalized(actionableContent);
                }
                else if (!conflict.HasAvailableContent)
                {
                    resolution = DownloadPageResolution.NoAvailableContent();
                }
                else if (conflict.IsQualitySubstitutionOnly)
                {
                    resolution = qualityAction switch
                    {
                        DownloadContentConflictAction.UseAvailableContent =>
                            DownloadPageResolution.Finalized(conflict.AvailableContent),
                        DownloadContentConflictAction.SkipPage =>
                            DownloadPageResolution.SkippedByUser(),
                        _ => throw new InvalidOperationException(
                            "A collected quality substitution requires one batch decision.")
                    };
                }
                else
                {
                    resolution = await _conflictResolver.ResolveAsync(
                        page.Name,
                        actionableContent,
                        preparedPage,
                        choices,
                        _settingsStore?.Current.Video.VideoCodecs ?? 7,
                        cancellationToken)
                    .ConfigureAwait(true);
                }

                if (resolution.FinalizedContent is { } finalizedContent)
                {
                    var effectivePage = preparedPage;
                    if (selectedQualities.TryGetValue(preparedPage, out var selected))
                    {
                        effectivePage = DownloadQualityChoices.Apply(preparedPage, selected.Item, selected.Choice);
                        if (!effectivePage.AvailableMedia.Supports(finalizedContent))
                            throw new InvalidOperationException("The selected quality cannot provide the requested media.");
                        acceptedChoices.Add(ForFinalizedContent(selected.Choice, effectivePage, finalizedContent));
                    }
                    else if (resolution.QualityChoice is { } individualChoice && conflict != null)
                    {
                        var item = DownloadQualityChoices.CreatePrompt(page.Name, conflict, preparedPage,
                            _settingsStore?.Current.Video.VideoCodecs ?? 7);
                        effectivePage = DownloadQualityChoices.Apply(preparedPage, item, individualChoice);
                        if (!effectivePage.AvailableMedia.Supports(finalizedContent))
                            throw new InvalidOperationException("The selected quality cannot provide the requested media.");
                        acceptedChoices.Add(ForFinalizedContent(individualChoice, effectivePage, finalizedContent));
                    }
                    pages.Add(new FinalizedDownloadPage(
                        page,
                        preparedPage.Video,
                        effectivePage.VideoQuality,
                        effectivePage.AudioQualityFormat,
                        effectivePage.AvailableMedia,
                        requestedContent,
                        finalizedContent));
                }
                else
                {
                    switch (resolution.StopReason)
                    {
                        case DownloadPlanningStopReason.NoAvailableContent:
                            unavailableCount++;
                            break;
                        case DownloadPlanningStopReason.SkippedByUser:
                            skippedCount++;
                            break;
                        default:
                            throw new InvalidOperationException(
                                "A page resolution must contain finalized content or a stop reason.");
                    }
                }
            }

            sections.Add(new FinalizedDownloadSection(preparedSection.Section, pages));
        }

        var finalizedCount = candidateCount - unavailableCount - skippedCount;
        var stopReason = finalizedCount > 0
            ? (DownloadPlanningStopReason?)null
            : candidateCount == 0
                ? DownloadPlanningStopReason.NoPagesSelected
                : skippedCount > 0
                    ? DownloadPlanningStopReason.SkippedByUser
                    : DownloadPlanningStopReason.NoAvailableContent;
        return new FinalizedDownload(
            sections,
            stopReason,
            candidateCount,
            skippedCount + unavailableCount,
            preparedDownload.CollectionTitle);
    }

    private static List<QualityPromptEntry> CollectQualitySubstitutionItems(
        DownloadContentSelection actionableContent,
        IReadOnlyList<PreparedDownload> preparedDownloads,
        bool isAll,
        int preferredCodec)
    {
        var items = new List<QualityPromptEntry>();
        foreach (var preparedDownload in preparedDownloads)
        {
            foreach (var preparedPage in preparedDownload.Sections.SelectMany(section => section.Pages))
            {
                var page = preparedPage.Page;
                if (!isAll && !page.IsSelected)
                {
                    continue;
                }

                var conflict = DownloadContentConflict.Find(
                    actionableContent,
                    preparedPage.AvailableMedia,
                    preparedPage.QualitySubstitutions);
                if (conflict is not { IsQualitySubstitutionOnly: true, HasAvailableContent: true })
                {
                    continue;
                }

                items.Add(new QualityPromptEntry(preparedPage, DownloadQualityChoices.CreatePrompt(
                    CreatePageDisplayName(preparedPage.Video.Title, page.Name), conflict, preparedPage, preferredCodec)));
            }
        }

        return items;
    }

    private sealed record QualityPromptEntry(PreparedDownloadPage Page, DownloadContentConflictPromptItem Item);

    private static DownloadQualityChoice ForFinalizedContent(
        DownloadQualityChoice choice, PreparedDownloadPage page, DownloadContentSelection content) => choice with
        {
            VideoChanged = choice.VideoChanged && content.Video && choice.Video != null,
            AudioChanged = choice.AudioChanged && content.Audio && choice.AudioId != null
            && !(content.Video && page.VideoQuality?.IsDurl == true)
        };

    private static string CreatePageDisplayName(string videoTitle, string pageName)
    {
        var title = videoTitle.Trim();
        var page = pageName.Trim();
        if (title.Length == 0)
        {
            return page;
        }

        if (page.Length == 0 || string.Equals(title, page, StringComparison.Ordinal))
        {
            return title;
        }

        return $"{title} · {page}";
    }

    private static FinalizedDownload EmptyPlan(
        PreparedDownload preparedDownload,
        DownloadPlanningStopReason stopReason,
        int candidateCount,
        int skippedCount) =>
        new(
            preparedDownload.Sections
                .Select(static section =>
                    new FinalizedDownloadSection(section.Section, []))
                .ToArray(),
            stopReason,
            candidateCount,
            skippedCount);
}
