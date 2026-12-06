using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Presentation;

namespace DownKyi.Services.Download;

internal enum DownloadContentConflictPromptMode
{
    SingleConflict,
    QualitySubstitutionBatch
}

internal sealed record DownloadContentConflictPromptItem(
    string PageName,
    DownloadContentConflict Conflict,
    IReadOnlyList<VideoQuality>? VideoOptions = null,
    IReadOnlyList<Quality>? AudioOptions = null,
    VideoQuality? SelectedVideo = null,
    int? SelectedAudioId = null);

internal sealed record DownloadQualityChoice(
    int ItemIndex,
    VideoQuality? Video,
    int? AudioId,
    bool VideoChanged = false,
    bool AudioChanged = false);

internal sealed record DownloadContentConflictPrompt
{
    public DownloadContentConflictPrompt(
        string pageName,
        DownloadContentConflict conflict)
        : this(new DownloadContentConflictPromptItem(pageName, conflict))
    {
    }

    public DownloadContentConflictPrompt(DownloadContentConflictPromptItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(item.PageName);
        ArgumentNullException.ThrowIfNull(item.Conflict);
        Mode = DownloadContentConflictPromptMode.SingleConflict;
        Items = Array.AsReadOnly([item]);
    }

    private DownloadContentConflictPrompt(
        DownloadContentConflictPromptMode mode,
        IReadOnlyList<DownloadContentConflictPromptItem> items)
    {
        Mode = mode;
        Items = Array.AsReadOnly(items.ToArray());
    }

    public DownloadContentConflictPromptMode Mode { get; }

    public IReadOnlyList<DownloadContentConflictPromptItem> Items { get; }

    public string PageName => GetSingleItem().PageName;

    public DownloadContentConflict Conflict => GetSingleItem().Conflict;

    public static DownloadContentConflictPrompt QualitySubstitutionBatch(
        IReadOnlyList<DownloadContentConflictPromptItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException(
                "A quality substitution batch requires at least one item.",
                nameof(items));
        }

        if (items.Any(item => item == null || !item.Conflict.IsQualitySubstitutionOnly))
        {
            throw new ArgumentException(
                "A quality substitution batch can contain only pure quality substitutions.",
                nameof(items));
        }

        return new DownloadContentConflictPrompt(
            DownloadContentConflictPromptMode.QualitySubstitutionBatch,
            items);
    }

    private DownloadContentConflictPromptItem GetSingleItem()
    {
        if (Items.Count != 1)
        {
            throw new InvalidOperationException("A batch conflict prompt does not have one page.");
        }

        return Items[0];
    }
}

internal static class DownloadContentConflictDialogContract
{
    internal const string PromptParameter = "prompt";
    internal const string DecisionParameter = "decision";

    public static AppDialogRequest CreateRequest(DownloadContentConflictPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (prompt.Items.Count == 0)
        {
            throw new ArgumentException("A download conflict prompt requires at least one item.", nameof(prompt));
        }

        if (prompt.Mode == DownloadContentConflictPromptMode.SingleConflict
            && prompt.Items.Count != 1)
        {
            throw new ArgumentException(
                "A single download conflict prompt requires exactly one item.",
                nameof(prompt));
        }

        return new AppDialogRequest(
            AppDialog.DownloadContentConflict,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [PromptParameter] = prompt
            });
    }

    public static IReadOnlyDictionary<string, object?> Encode(
        DownloadContentConflictDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [DecisionParameter] = decision
        };
    }

    public static async Task<DownloadContentConflictDecision> ShowAsync(
        IAppDialogService dialogService,
        DownloadContentConflictPrompt prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var result = await dialogService
            .ShowAsync(CreateRequest(prompt), cancellationToken)
            .ConfigureAwait(true);
        if (result.Outcome != AppDialogOutcome.Accepted)
        {
            throw new InvalidOperationException(
                "Download content conflict dialog requires an explicit decision.");
        }

        if (!result.Parameters.TryGetValue(DecisionParameter, out var value)
            || value is not DownloadContentConflictDecision decision)
        {
            throw new InvalidOperationException(
                "Accepted download content conflict result is missing a valid decision.");
        }

        return decision;
    }
}
