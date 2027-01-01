using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DownKyi.Application.Settings;
using DownKyi.Presentation;
using DownKyi.ViewModels.DownloadManager;

namespace DownKyi.Services.Download;

internal sealed class DownloadListState : ObservableObject
{
    private readonly RangeObservableCollection<DownloadingItem> _downloading = new();
    private readonly RangeObservableCollection<DownloadedItem> _downloaded = new();
    private readonly HashSet<string> _removedDownloadedIds = new(StringComparer.Ordinal);
    private HashSet<string> _downloadedIds = new(StringComparer.Ordinal);
    private DownloadFinishedSort _finishedSort;
    private Comparison<DownloadedItem> _finishedComparison;
    internal const int HistoryPageSize = 100;
    private int? _previewCount;
    private long _unloadedCompletions;
    private bool _hasMoreDownloadedHistory;

    public DownloadListState() : this(DownloadFinishedSort.DownloadAsc)
    {
    }

    public DownloadListState(DownloadFinishedSort finishedSort)
    {
        _finishedSort = finishedSort;
        _finishedComparison = GetFinishedComparison(finishedSort);
        Downloading = new ReadOnlyObservableCollection<DownloadingItem>(_downloading);
        Downloaded = new ReadOnlyObservableCollection<DownloadedItem>(_downloaded);
        _downloaded.CollectionChanged += (_, _) => OnPropertyChanged(nameof(DownloadedCountDisplay));
    }

    public ReadOnlyObservableCollection<DownloadingItem> Downloading { get; }

    public ReadOnlyObservableCollection<DownloadedItem> Downloaded { get; }

    public DownloadQueueViewState QueueView { get; } = new();

    public bool IsDownloadedHistoryLoaded { get; private set; }

    public DownloadFinishedSort FinishedSort => _finishedSort;

    public bool HasMoreDownloadedHistory
    {
        get => _hasMoreDownloadedHistory;
        set
        {
            if (SetProperty(ref _hasMoreDownloadedHistory, value))
                OnPropertyChanged(nameof(DownloadedCountDisplay));
        }
    }

    internal bool NeedsHistoryPreview => !IsDownloadedHistoryLoaded && _previewCount == null;

    internal long UnloadedCompletions => Interlocked.Read(ref _unloadedCompletions);

    internal bool TryCountUnloadedCompletion()
    {
        if (IsDownloadedHistoryLoaded) return false;
        var preceding = _previewCount ?? UnloadedCompletions;
        Interlocked.Increment(ref _unloadedCompletions);
        if (preceding <= HistoryPageSize)
        {
            if (_previewCount.HasValue) _previewCount++;
            OnPropertyChanged(nameof(DownloadedCountDisplay));
        }
        return true;
    }

    internal void SetHistoryPreview(int count)
    {
        if (IsDownloadedHistoryLoaded) return;
        _previewCount = count;
        OnPropertyChanged(nameof(DownloadedCountDisplay));
    }

    public string DownloadedCountDisplay
    {
        get
        {
            if (!IsDownloadedHistoryLoaded)
            {
                var count = _previewCount ?? UnloadedCompletions;
                return Math.Min(count, HistoryPageSize).ToString(CultureInfo.CurrentCulture)
                    + (count > HistoryPageSize ? "+" : string.Empty);
            }

            return _downloaded.Count.ToString(CultureInfo.CurrentCulture) + (HasMoreDownloadedHistory ? "+" : string.Empty);
        }
    }

    public IReadOnlySet<string> CaptureDownloadedIds() => new HashSet<string>(_downloadedIds, StringComparer.Ordinal);

    public void AddDownloading(DownloadingItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _downloading.Add(item);
    }

    public void AddDownloadingRange(IEnumerable<DownloadingItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        _downloading.AddRange(items);
    }

    public bool RemoveDownloading(DownloadingItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return _downloading.Remove(item);
    }

    public void AddDownloaded(DownloadedItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var taskId = GetTaskId(item);
        if (_removedDownloadedIds.Contains(taskId)
            || !_downloadedIds.Add(taskId))
        {
            return;
        }

        _downloaded.Insert(FindInsertionIndex(item), item);
    }

    private int FindInsertionIndex(DownloadedItem item)
    {
        if (_downloaded.Count == 0 || _finishedComparison(_downloaded[^1], item) <= 0) return _downloaded.Count;
        var low = 0;
        var high = _downloaded.Count;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (_finishedComparison(_downloaded[middle], item) <= 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    public bool RemoveDownloaded(DownloadedItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var taskId = GetTaskId(item);
        _removedDownloadedIds.Add(taskId);
        _downloadedIds.Remove(taskId);
        var loadedItem = _downloaded.FirstOrDefault(candidate => GetTaskId(candidate) == taskId);
        if (loadedItem == null) return false;
        return _downloaded.Remove(loadedItem);
    }

    public void ClearDownloaded()
    {
        _removedDownloadedIds.UnionWith(_downloadedIds);
        _downloadedIds.Clear();
        _previewCount = null;
        _finishedComparison = GetFinishedComparison(_finishedSort);
        IsDownloadedHistoryLoaded = true;
        _downloaded.Clear();
        HasMoreDownloadedHistory = false;
    }

    public void AppendDownloadedHistoryPage(DownloadedItem[] items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Length == 0) return;
        var index = FindInsertionIndex(items[0]);
        if (index < _downloaded.Count && _finishedComparison(items[^1], _downloaded[index]) >= 0)
        {
            foreach (var item in items) AddDownloaded(item);
            return;
        }

        DownloadedItem? previous = null;
        foreach (var item in items)
        {
            var id = GetTaskId(item);
            if (_removedDownloadedIds.Contains(id) || _downloadedIds.Contains(id) ||
                (previous != null && _finishedComparison(previous, item) >= 0))
            {
                foreach (var candidate in items) AddDownloaded(candidate);
                return;
            }
            previous = item;
        }

        foreach (var item in items) _downloadedIds.Add(GetTaskId(item));
        _downloaded.InsertRange(index, items);
    }

    public void ReplaceDownloadedHistoryPage(IEnumerable<DownloadedItem> items, IReadOnlySet<string> precedingIds)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(precedingIds);

        var capacity = items.TryGetNonEnumeratedCount(out var count) ? count : 0;
        var comparison = GetFinishedComparison(_finishedSort);
        var needsSort = false;
        var loadedItems = new List<DownloadedItem>(capacity);
        var loadedIds = new HashSet<string>(capacity, StringComparer.Ordinal);
        foreach (var item in items.Concat(_downloaded.Where(item => !precedingIds.Contains(GetTaskId(item)))))
        {
            var taskId = GetTaskId(item);
            if (!_removedDownloadedIds.Contains(taskId) && loadedIds.Add(taskId))
            {
                if (loadedItems.Count > 0 && comparison(loadedItems[^1], item) > 0)
                    needsSort = true;
                loadedItems.Add(item);
            }
        }

        if (needsSort) loadedItems.Sort(comparison);
        _finishedComparison = comparison;
        _previewCount = null;
        _downloadedIds = loadedIds;
        IsDownloadedHistoryLoaded = true;
        _downloaded.ReplaceRange(loadedItems);
    }

    public void RequestDownloadedSort(DownloadFinishedSort finishedSort) => _finishedSort = finishedSort;

    private static Comparison<DownloadedItem> GetFinishedComparison(DownloadFinishedSort finishedSort) =>
        finishedSort switch
        {
            DownloadFinishedSort.DownloadAsc => CompareFinishedAscending,
            DownloadFinishedSort.DownloadDesc => CompareFinishedDescending,
            DownloadFinishedSort.Number => CompareTitleAndOrder,
            _ => static (_, _) => 0
        };

    private static int CompareFinishedAscending(DownloadedItem left, DownloadedItem right)
    {
        var comparison = left.Downloaded.FinishedTimestamp.CompareTo(right.Downloaded.FinishedTimestamp);
        return comparison != 0 ? comparison : string.CompareOrdinal(GetTaskId(left), GetTaskId(right));
    }

    private static string GetTaskId(DownloadedItem item)
    {
        return item.HistoryRecord?.Id.Value ?? item.DownloadBase.Id;
    }

    private static int CompareFinishedDescending(DownloadedItem left, DownloadedItem right)
    {
        return CompareFinishedAscending(right, left);
    }

    private static int CompareTitleAndOrder(DownloadedItem left, DownloadedItem right)
    {
        var titleComparison = string.Compare(left.MainTitle, right.MainTitle, StringComparison.Ordinal);
        if (titleComparison != 0) return titleComparison;
        var orderComparison = left.Order.CompareTo(right.Order);
        return orderComparison != 0 ? orderComparison : string.CompareOrdinal(GetTaskId(left), GetTaskId(right));
    }
}
