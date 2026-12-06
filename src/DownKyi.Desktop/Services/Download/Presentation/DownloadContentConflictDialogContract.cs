using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;
using DownKyi.Domain.Downloads;

namespace DownKyi.Services.Download;

internal enum DownloadContentConflictPromptMode
{
    SingleConflict,
    QualitySubstitutionBatch
}

internal sealed record DownloadContentConflictPromptItem(
    string PageName,
    DownloadContentConflict Conflict);

internal sealed record DownloadQualityPreference(int VideoQuality, int AudioQuality);

internal sealed record DownloadQualityPreviewItem(string PageName, string VideoQuality, string AudioQuality);

internal sealed record DownloadQualityPreview(
    DownloadQualityPreference Preference,
    IReadOnlyList<DownloadQualityPreviewItem> Items,
    IReadOnlyList<PreparedDownload> PreparedDownloads);

internal sealed record DownloadContentConflictPrompt
{
    public DownloadContentConflictPrompt(
        string pageName,
        DownloadContentConflict conflict)
    {
        ArgumentNullException.ThrowIfNull(pageName);
        ArgumentNullException.ThrowIfNull(conflict);
        Mode = DownloadContentConflictPromptMode.SingleConflict;
        Items = Array.AsReadOnly(
            [new DownloadContentConflictPromptItem(pageName, conflict)]);
    }

    private DownloadContentConflictPrompt(
        DownloadContentConflictPromptMode mode,
        IReadOnlyList<DownloadContentConflictPromptItem> items,
        IReadOnlyList<PreparedDownload>? preparedDownloads = null,
        bool isAll = false,
        DownloadContentSelection? requestedContent = null)
    {
        Mode = mode;
        Items = Array.AsReadOnly(items.ToArray());
        _preparedDownloads = preparedDownloads;
        _isAll = isAll;
        _requestedContent = requestedContent ?? items[0].Conflict.RequestedContent;
        QualityPreference = preparedDownloads?.SelectMany(download => download.Sections)
            .SelectMany(section => section.Pages)
            .Where(page => isAll || page.Page.IsSelected)
            .Select(page => page.PreferredQuality)
            .FirstOrDefault(preference => preference != null);
    }

    private readonly IReadOnlyList<PreparedDownload>? _preparedDownloads;
    private readonly bool _isAll;
    private readonly DownloadContentSelection? _requestedContent;

    public DownloadQualityPreference? QualityPreference { get; }

    public async Task<DownloadQualityPreview> PreviewQualityAsync(
        DownloadQualityPreference preference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preference);
        if (_preparedDownloads == null)
            throw new InvalidOperationException("Quality preview is unavailable for this prompt.");

        var downloads = new List<PreparedDownload>(_preparedDownloads.Count);
        var items = new List<DownloadQualityPreviewItem>();
        foreach (var download in _preparedDownloads)
        {
            var sections = new List<PreparedDownloadSection>(download.Sections.Count);
            foreach (var section in download.Sections)
            {
                var pages = new List<PreparedDownloadPage>(section.Pages.Count);
                foreach (var page in section.Pages)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var selectedPage = page;
                    if ((_isAll || page.Page.IsSelected) && page.RefreshQualityAsync is { } refresh)
                    {
                        selectedPage = await refresh(preference, cancellationToken).ConfigureAwait(false);
                    }
                    if ((_isAll || page.Page.IsSelected) && _requestedContent != null &&
                        selectedPage.AvailableMedia.TryGetCompatibleContent(_requestedContent, out var compatible) &&
                        (compatible.Video || compatible.Audio))
                    {
                        items.Add(new DownloadQualityPreviewItem(
                            page.Page.Name,
                            compatible.Video ? selectedPage.VideoQuality?.QualityFormat ?? string.Empty : string.Empty,
                            compatible.Audio ? selectedPage.AudioQualityFormat : string.Empty));
                    }
                    pages.Add(selectedPage);
                }
                sections.Add(new PreparedDownloadSection(section.Section, pages));
            }
            downloads.Add(new PreparedDownload(sections, download.CollectionTitle));
        }
        return new DownloadQualityPreview(preference, items, downloads);
    }

    public DownloadContentConflictPromptMode Mode { get; }

    public IReadOnlyList<DownloadContentConflictPromptItem> Items { get; }

    public string PageName => GetSingleItem().PageName;

    public DownloadContentConflict Conflict => GetSingleItem().Conflict;

    public static DownloadContentConflictPrompt QualitySubstitutionBatch(
        IReadOnlyList<DownloadContentConflictPromptItem> items,
        IReadOnlyList<PreparedDownload>? preparedDownloads = null,
        bool isAll = false,
        DownloadContentSelection? requestedContent = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException(
                "A quality substitution batch requires at least one item.",
                nameof(items));
        }

        if (items.Any(item => item == null || !item.Conflict.QualitySubstitutions.HasAny))
        {
            throw new ArgumentException(
                "A quality substitution batch can contain only pure quality substitutions.",
                nameof(items));
        }

        return new DownloadContentConflictPrompt(
            DownloadContentConflictPromptMode.QualitySubstitutionBatch,
            items, preparedDownloads, isAll, requestedContent);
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
