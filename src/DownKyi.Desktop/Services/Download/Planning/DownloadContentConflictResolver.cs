using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;
using DownKyi.Domain.Downloads;

namespace DownKyi.Services.Download;

internal enum DownloadContentConflictAction
{
    UseAvailableContent,
    SkipPage
}

internal sealed record DownloadContentConflict(
    DownloadContentSelection RequestedContent,
    DownloadMediaCapabilities AvailableMedia,
    DownloadContentSelection AvailableContent,
    DownloadQualitySubstitutions QualitySubstitutions)
{
    public bool HasAvailableContent => AvailableContent.HasAnyRequestedAction;

    public bool IsQualitySubstitutionOnly =>
        QualitySubstitutions.HasAny
        && AvailableMedia.Supports(RequestedContent);

    public static DownloadContentConflict? Find(
        DownloadContentSelection requestedContent,
        DownloadMediaCapabilities availableMedia,
        DownloadQualitySubstitutions qualitySubstitutions)
    {
        ArgumentNullException.ThrowIfNull(requestedContent);
        ArgumentNullException.ThrowIfNull(availableMedia);
        ArgumentNullException.ThrowIfNull(qualitySubstitutions);

        var requestedMediaAvailable = availableMedia.Supports(requestedContent);
        _ = availableMedia.TryGetCompatibleContent(requestedContent, out var availableContent);
        var relevantSubstitutions = qualitySubstitutions.For(availableContent);
        return (requestedMediaAvailable, relevantSubstitutions.HasAny) switch
        {
            (true, false) => null,
            _ => new DownloadContentConflict(
                requestedContent,
                availableMedia,
                availableContent,
                relevantSubstitutions)
        };
    }
}

internal sealed record DownloadContentConflictDecision(
    DownloadContentConflictAction Action,
    bool ApplyToAll,
    IReadOnlyList<DownloadQualityChoice>? QualityChoices = null);

internal sealed class DownloadContentConflictChoices
{
    private readonly Dictionary<DownloadContentConflictKey, DownloadContentConflictAction> _choices = [];

    public bool TryGet(
        DownloadContentConflict conflict,
        out DownloadContentConflictAction action) =>
        _choices.TryGetValue(DownloadContentConflictKey.From(conflict), out action);

    public DownloadContentConflictAction Remember(
        DownloadContentConflict conflict,
        DownloadContentConflictAction action) =>
        (conflict.QualitySubstitutions.HasAny, action) switch
        {
            (true, DownloadContentConflictAction.SkipPage) => action,
            _ => Store(DownloadContentConflictKey.From(conflict), action)
        };

    private DownloadContentConflictAction Store(
        DownloadContentConflictKey key,
        DownloadContentConflictAction action)
    {
        _choices[key] = action;
        return action;
    }

    private abstract record DownloadContentConflictKey
    {
        public static DownloadContentConflictKey From(DownloadContentConflict conflict)
        {
            ArgumentNullException.ThrowIfNull(conflict);
            return conflict.QualitySubstitutions.HasAny switch
            {
                true => new QualitySubstitutionConflictKey(
                    conflict.RequestedContent,
                    conflict.AvailableContent),
                false => new MediaAvailabilityConflictKey(
                    conflict.RequestedContent,
                    conflict.AvailableContent,
                    conflict.AvailableMedia.SupportedModes,
                    conflict.AvailableMedia.VideoSelectionRequired)
            };
        }

        private sealed record QualitySubstitutionConflictKey(
            DownloadContentSelection RequestedContent,
            DownloadContentSelection AvailableContent) : DownloadContentConflictKey;

        private sealed record MediaAvailabilityConflictKey(
            DownloadContentSelection RequestedContent,
            DownloadContentSelection AvailableContent,
            DownloadMediaOutputModes SupportedModes,
            bool VideoSelectionRequired) : DownloadContentConflictKey;
    }
}

internal sealed class DownloadContentConflictResolver
{
    private readonly IAppDialogService _dialogService;

    public DownloadContentConflictResolver(IAppDialogService dialogService)
    {
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
    }

    public async Task<DownloadPageResolution> ResolveAsync(
        string pageName,
        DownloadContentSelection requestedContent,
        PreparedDownloadPage preparedPage,
        DownloadContentConflictChoices choices,
        int preferredCodec = 7,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestedContent);
        ArgumentNullException.ThrowIfNull(preparedPage);
        ArgumentNullException.ThrowIfNull(choices);
        cancellationToken.ThrowIfCancellationRequested();

        var conflict = DownloadContentConflict.Find(
            requestedContent,
            preparedPage.AvailableMedia,
            preparedPage.QualitySubstitutions);
        if (conflict == null)
        {
            return DownloadPageResolution.Finalized(requestedContent);
        }

        if (!conflict.HasAvailableContent)
        {
            return DownloadPageResolution.NoAvailableContent();
        }

        var item = DownloadQualityChoices.CreatePrompt(pageName, conflict, preparedPage, preferredCodec);
        var decision = await ResolveActionAsync(
            item,
            choices,
            cancellationToken).ConfigureAwait(true);
        var selected = decision.Action == DownloadContentConflictAction.UseAvailableContent
            ? decision.QualityChoices?.SingleOrDefault() : null;
        if (selected is { ItemIndex: not 0 })
            throw new InvalidOperationException("A single-page quality choice must refer to the displayed page.");
        return decision.Action == DownloadContentConflictAction.UseAvailableContent
            ? DownloadPageResolution.Finalized(conflict.AvailableContent, selected)
            : DownloadPageResolution.SkippedByUser();
    }

    public async Task<DownloadContentConflictDecision> ResolveQualitySubstitutionBatchAsync(
        IReadOnlyList<DownloadContentConflictPromptItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();
        if (items.Count == 0)
        {
            throw new ArgumentException(
                "A quality substitution batch requires at least one item.",
                nameof(items));
        }

        if (items.Any(item => !item.Conflict.IsQualitySubstitutionOnly))
        {
            throw new ArgumentException(
                "A quality substitution batch can contain only pure quality substitutions.",
                nameof(items));
        }

        var decision = await DownloadContentConflictDialogContract.ShowAsync(
            _dialogService,
            DownloadContentConflictPrompt.QualitySubstitutionBatch(items),
            cancellationToken).ConfigureAwait(true);
        if (!decision.ApplyToAll)
        {
            throw new InvalidOperationException(
                "A quality substitution batch decision must apply to the whole displayed batch.");
        }

        return decision;
    }

    private async Task<DownloadContentConflictDecision> ResolveActionAsync(
        DownloadContentConflictPromptItem item,
        DownloadContentConflictChoices choices,
        CancellationToken cancellationToken)
    {
        var conflict = item.Conflict;
        if (!conflict.QualitySubstitutions.HasAny && choices.TryGet(conflict, out var rememberedAction))
        {
            return new DownloadContentConflictDecision(rememberedAction, false);
        }

        var decision = await DownloadContentConflictDialogContract.ShowAsync(
            _dialogService,
            new DownloadContentConflictPrompt(item),
            cancellationToken).ConfigureAwait(true);
        if (decision.ApplyToAll && !conflict.QualitySubstitutions.HasAny)
        {
            choices.Remember(conflict, decision.Action);
        }
        return decision;
    }
}

internal sealed record DownloadPageResolution(
    DownloadContentSelection? FinalizedContent,
    DownloadPlanningStopReason? StopReason,
    DownloadQualityChoice? QualityChoice = null)
{
    public static DownloadPageResolution Finalized(DownloadContentSelection content, DownloadQualityChoice? qualityChoice = null) =>
        new(content, null, qualityChoice);

    public static DownloadPageResolution NoAvailableContent() =>
        new(null, DownloadPlanningStopReason.NoAvailableContent);

    public static DownloadPageResolution SkippedByUser() =>
        new(null, DownloadPlanningStopReason.SkippedByUser);
}
