using System;
using System.Collections.Generic;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using DownKyi.Models;
using DownKyi.Utils;

namespace DownKyi.ViewModels.DownloadManager;

internal sealed class DownloadQueueGroup(DownloadQueueSourceViewState viewState) : ObservableObject
{
    private bool _filtering;
    public IReadOnlyList<DownloadingItem> Items { get; private set; } = [];
    public IReadOnlyList<DownloadingItem> Matches { get; private set; } = [];
    public string Title => Items.Count == 0 ? string.Empty
        : string.IsNullOrWhiteSpace(Items[0].MainTitle) ? SourceLabel : Items[0].MainTitle;
    public string SourceLabel => Items.Count == 0 ? string.Empty
        : !string.IsNullOrWhiteSpace(Items[0].DownloadBase.Bvid) ? Items[0].DownloadBase.Bvid
        : $"av{Items[0].DownloadBase.Avid.ToString(CultureInfo.InvariantCulture)}";
    public long SortOrder => viewState.Order;
    public bool HasHeader => viewState.HasHeader;
    public bool IsExpanded
    {
        get => _filtering ? viewState.FilterExpanded : viewState.Expanded;
        set
        {
            if (IsExpanded == value) return;
            if (_filtering) viewState.FilterExpanded = value;
            else viewState.Expanded = value;
            OnPropertyChanged(nameof(Chevron));
            OnPropertyChanged(nameof(ExpansionHint));
        }
    }
    public string Chevron => IsExpanded ? "M 3,5 L 8,10 L 13,5" : "M 5,3 L 10,8 L 5,13";
    public string ExpansionHint => DictionaryResource.GetString(
        IsExpanded ? "DownloadCollapseGroup" : "DownloadExpandGroup");
    public bool HasFailures => Counts.Failed > 0;
    public bool? SelectionState => GetSelectionState(Matches);

    internal static bool? GetSelectionState(IEnumerable<DownloadingItem> items)
    {
        using var iterator = items.GetEnumerator();
        if (!iterator.MoveNext()) return false;

        var selected = iterator.Current.IsSelected;
        while (iterator.MoveNext())
        {
            if (iterator.Current.IsSelected != selected) return null;
        }

        return selected;
    }

    private (int Active, int Paused, int Failed)? _counts;
    private (int Active, int Paused, int Failed) Counts
    {
        get
        {
            if (_counts is { } counts) return counts;
            var active = 0;
            var paused = 0;
            var failed = 0;
            foreach (var item in Matches)
            {
                switch (item.Downloading?.DownloadStatus)
                {
                    case DownloadStatus.Downloading:
                        active++;
                        break;
                    case DownloadStatus.Pause or DownloadStatus.PauseStarted:
                        paused++;
                        break;
                    case DownloadStatus.DownloadFailed:
                        failed++;
                        break;
                }
            }
            _counts = (active, paused, failed);
            return _counts.Value;
        }
    }

    public string Summary
    {
        get
        {
            var (active, paused, failed) = Counts;
            return Matches.Count == Items.Count
                ? DictionaryResource.Format("DownloadGroupSummary", "{0} tasks · Active {1} · Paused {2} · Failed {3}",
                    Items.Count, active, paused, failed)
                : DictionaryResource.Format("DownloadGroupFilteredSummary", "{0}/{1} match · Active {2} · Paused {3} · Failed {4}",
                    Matches.Count, Items.Count, active, paused, failed);
        }
    }

    public void Update(IReadOnlyList<DownloadingItem> items, IReadOnlyList<DownloadingItem> matches, bool filtering)
    {
        _filtering = filtering;
        Items = items ?? throw new ArgumentNullException(nameof(items));
        Matches = matches ?? throw new ArgumentNullException(nameof(matches));
        viewState.HasHeader |= items.Count > 1;
        RefreshStatus();
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(Chevron));
        OnPropertyChanged(nameof(ExpansionHint));
    }

    public void RefreshStatus()
    {
        _counts = null;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasFailures));
    }

    public void RefreshSelection() => OnPropertyChanged(nameof(SelectionState));

    internal static bool IsFailed(DownloadingItem item) =>
        item.Downloading?.DownloadStatus == DownloadStatus.DownloadFailed;
}
