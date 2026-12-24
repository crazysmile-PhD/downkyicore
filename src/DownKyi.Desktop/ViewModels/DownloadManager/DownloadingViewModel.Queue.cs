using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Commands;
using DownKyi.Services;
using DownKyi.Utils;

namespace DownKyi.ViewModels.DownloadManager;

internal partial class DownloadingViewModel
{
    private readonly ObservableCollection<object> _queueRows = [];
    private readonly Dictionary<string, DownloadQueueGroup> _groups = new(StringComparer.Ordinal);
    private readonly HashSet<DownloadingItem> _observedItems = [];
    private readonly DownloadQueueViewState _queueView;
    private bool _updatingSelection;
    private DownloadingItem? _selectionAnchor;

    public ReadOnlyObservableCollection<object> QueueRows { get; private set; } = null!;
    public int SelectedCount { get; private set; }
    public bool HasSelection => SelectedCount > 0;
    public bool HasFilter => FailedOnly || !string.IsNullOrWhiteSpace(SearchText);
    public bool CanOperateQueue => HasSelection || !HasFilter;
    public bool HasNoMatches => DownloadingList.Count > 0 && QueueRows.Count == 0;
    public bool HasVisibleTasks => _queueRows.Any(row => row is DownloadingItem);
    public bool HasVisibleGroups => _queueRows.Any(row => row is DownloadQueueGroup);
    public bool? VisibleSelectionState => DownloadQueueGroup.GetSelectionState(_queueRows.OfType<DownloadingItem>());

    public string SearchText
    {
        get => _queueView.SearchText;
        set => SetFilters(value ?? string.Empty, FailedOnly);
    }

    public bool FailedOnly
    {
        get => _queueView.FailedOnly;
        set => SetFilters(SearchText, value);
    }

    public string SelectionSummary => DictionaryResource.Format(
        "DownloadSelectedCount", "{0} selected", SelectedCount);
    public string DeleteScopeText => DictionaryResource.GetString(
        HasSelection ? "DownloadRemoveSelected" : "DeleteAllDownloading");

    public RelayCommand<DownloadQueueGroup> ToggleGroupCommand { get; private set; } = null!;
    public RelayCommand<DownloadQueueGroup> SelectGroupCommand { get; private set; } = null!;
    public RelayCommand ExpandGroupsCommand { get; private set; } = null!;
    public RelayCommand CollapseGroupsCommand { get; private set; } = null!;
    public RelayCommand SelectVisibleCommand { get; private set; } = null!;
    public RelayCommand ClearSelectionCommand { get; private set; } = null!;
    public RelayCommand ClearFiltersCommand { get; private set; } = null!;
    public DownKyiAsyncDelegateCommand DeleteScopeCommand { get; private set; } = null!;

    private void InitializeQueue()
    {
        QueueRows = new ReadOnlyObservableCollection<object>(_queueRows);
        ToggleGroupCommand = new RelayCommand<DownloadQueueGroup>(group =>
        {
            if (group == null) return;
            group.IsExpanded = !group.IsExpanded;
            RefreshRows();
        });
        SelectGroupCommand = new RelayCommand<DownloadQueueGroup>(group =>
        {
            if (group == null) return;
            var select = group.SelectionState != true;
            if (!group.IsExpanded)
            {
                group.IsExpanded = true;
                RefreshRows();
            }
            SetSelection(group.Matches, select);
        });
        ExpandGroupsCommand = new RelayCommand(() => SetGroupsExpanded(true));
        CollapseGroupsCommand = new RelayCommand(() => SetGroupsExpanded(false));
        SelectVisibleCommand = new RelayCommand(() =>
            SetSelection(_queueRows.OfType<DownloadingItem>(), VisibleSelectionState != true));
        ClearSelectionCommand = new RelayCommand(() => { _selectionAnchor = null; SetSelection(DownloadingList, false); });
        ClearFiltersCommand = new RelayCommand(() => SetFilters(string.Empty, false));
        DeleteScopeCommand = new DownKyiAsyncDelegateCommand(DeleteScopeAsync, _logger);
        ((INotifyCollectionChanged)DownloadingList).CollectionChanged += OnQueueChanged;
        SynchronizeQueue();
    }

    private void OnQueueChanged(object? sender, NotifyCollectionChangedEventArgs e) => SynchronizeQueue();

    private void SetFilters(string text, bool failedOnly)
    {
        var textChanged = SearchText != text;
        var failedChanged = FailedOnly != failedOnly;
        if (!textChanged && !failedChanged) return;
        _queueView.SearchText = text;
        _queueView.FailedOnly = failedOnly;
        if (textChanged) OnPropertyChanged(nameof(SearchText));
        if (failedChanged) OnPropertyChanged(nameof(FailedOnly));
        _queueView.ResetFilterExpansion();
        RebuildGroups();
    }

    private void SynchronizeQueue()
    {
        var current = DownloadingList.ToHashSet();
        foreach (var removed in _observedItems.Where(item => !current.Contains(item)).ToArray())
        {
            removed.PropertyChanged -= OnQueueItemChanged;
            removed.IsSelected = false;
            removed.IsGrouped = false;
            _observedItems.Remove(removed);
        }
        foreach (var item in current)
        {
            if (_observedItems.Add(item)) item.PropertyChanged += OnQueueItemChanged;
        }

        RebuildGroups();
    }

    private void RebuildGroups()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var query = SearchText.Trim();
        var filtering = HasFilter;
        foreach (var source in DownloadingList.GroupBy(SourceKey, StringComparer.Ordinal))
        {
            keys.Add(source.Key);
            if (!_groups.TryGetValue(source.Key, out var group))
            {
                group = new DownloadQueueGroup(_queueView.GetSource(source.Key));
                _groups.Add(source.Key, group);
            }
            var items = source.ToArray();
            var matches = filtering ? items.Where(item => MatchesFilter(item, query)).ToArray() : items;
            group.Update(items, matches, filtering);
            foreach (var item in items) item.IsGrouped = group.HasHeader;
        }
        foreach (var stale in _groups.Keys.Where(key => !keys.Contains(key)).ToArray()) _groups.Remove(stale);
        _queueView.RetainSources(keys);
        RefreshRows();
    }

    private void RefreshRows()
    {
        var desired = new List<object>(DownloadingList.Count);
        foreach (var group in _groups.Values.OrderBy(group => group.SortOrder))
        {
            if (group.Matches.Count == 0) continue;
            if (group.HasHeader) desired.Add(group);
            if (!group.HasHeader || group.IsExpanded) desired.AddRange(group.Matches);
        }

        var desiredSet = desired.ToHashSet();
        if (_selectionAnchor != null && !desiredSet.Contains(_selectionAnchor)) _selectionAnchor = null;
        for (var index = _queueRows.Count - 1; index >= 0; index--)
        {
            if (!desiredSet.Contains(_queueRows[index])) _queueRows.RemoveAt(index);
        }
        for (var index = 0; index < desired.Count; index++)
        {
            if (index == _queueRows.Count)
            {
                _queueRows.Add(desired[index]);
                continue;
            }
            if (ReferenceEquals(_queueRows[index], desired[index])) continue;
            var previous = _queueRows.IndexOf(desired[index]);
            if (previous >= 0) _queueRows.Move(previous, index);
            else _queueRows.Insert(index, desired[index]);
        }
        SetSelection(DownloadingList.Where(item => !desiredSet.Contains(item)), false);
        OnPropertyChanged(nameof(HasVisibleTasks));
        OnPropertyChanged(nameof(HasVisibleGroups));
        OnPropertyChanged(nameof(HasNoMatches));
        OnPropertyChanged(nameof(HasFilter));
    }

    private bool MatchesFilter(DownloadingItem item, string query)
    {
        if (FailedOnly && !DownloadQueueGroup.IsFailed(item)) return false;
        return query.Length == 0
            || item.MainTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || item.DownloadBase.Bvid.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static string SourceKey(DownloadingItem item)
    {
        var metadata = item.DownloadBase;
        return !string.IsNullOrWhiteSpace(metadata.Bvid) ? $"bv:{metadata.Bvid}"
            : metadata.Avid > 0 ? $"av:{metadata.Avid.ToString(CultureInfo.InvariantCulture)}"
            : $"task:{metadata.Id}";
    }

    private void OnQueueItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadingItem.IsSelected))
        {
            if (!_updatingSelection) RefreshSelection();
        }
        else if (e.PropertyName == nameof(DownloadingItem.Downloading) && !FailedOnly
                 && sender is DownloadingItem item && _groups.TryGetValue(SourceKey(item), out var group))
        {
            group.RefreshStatus();
        }
        else if (e.PropertyName is nameof(DownloadingItem.Downloading) or nameof(DownloadingItem.DownloadBase))
        {
            RebuildGroups();
        }
    }

    private void SetGroupsExpanded(bool expanded)
    {
        foreach (var group in _groups.Values) group.IsExpanded = expanded;
        RefreshRows();
    }

    private void SetSelection(IEnumerable<DownloadingItem> items, bool selected, bool clearOthers = false)
    {
        _updatingSelection = true;
        try
        {
            if (clearOthers)
                foreach (var item in DownloadingList) item.IsSelected = false;
            foreach (var item in items) item.IsSelected = selected;
        }
        finally { _updatingSelection = false; }
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        SelectedCount = DownloadingList.Count(item => item.IsSelected);
        foreach (var group in _groups.Values)
            if (group.HasHeader) group.RefreshSelection();
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(VisibleSelectionState));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(DeleteScopeText));
        OnPropertyChanged(nameof(CanOperateQueue));
    }

    internal void SelectVisibleItems() => SetSelection(_queueRows.OfType<DownloadingItem>(), true);

    internal void SelectTask(DownloadingItem item, bool toggle, bool extend)
    {
        var target = _queueRows.IndexOf(item);
        if (target < 0) return;
        var anchor = extend && _selectionAnchor != null ? _queueRows.IndexOf(_selectionAnchor) : -1;
        if (anchor >= 0)
        {
            var range = _queueRows.Skip(Math.Min(anchor, target)).Take(Math.Abs(anchor - target) + 1);
            SetSelection(range.OfType<DownloadingItem>(), true, clearOthers: !toggle);
        }
        else
        {
            if (toggle) item.IsSelected = !item.IsSelected;
            else SetSelection([item], true, clearOthers: true);
            _selectionAnchor = item;
        }
    }

    private async Task DeleteScopeAsync()
    {
        if (!CanOperateQueue) return;
        var targets = HasSelection ? DownloadingList.Where(item => item.IsSelected).ToArray() : DownloadingList.ToArray();
        if (targets.Length == 0) return;
        var message = DictionaryResource.Format("DownloadConfirmRemoveCount",
            "Remove {0} download tasks?", targets.Length);
        var result = await new AlertService(AppDialogs).ShowWarning(message, 2).ConfigureAwait(true);
        if (result != AppDialogOutcome.Accepted) return;
        var remaining = targets.Intersect(DownloadingList).ToArray();
        await _downloadManagerCoordinator.DeleteAllAsync(remaining).ConfigureAwait(true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ((INotifyCollectionChanged)DownloadingList).CollectionChanged -= OnQueueChanged;
            foreach (var item in _observedItems) item.PropertyChanged -= OnQueueItemChanged;
            _observedItems.Clear();
        }
        base.Dispose(disposing);
    }
}
