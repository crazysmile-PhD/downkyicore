using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;

namespace DownKyi.Infrastructure.Downloads;

internal sealed class SqliteDownloadDuplicateIndex
{
    private readonly Dictionary<DownloadTaskId, DownloadDuplicateKey> _activeIds = new();
    private readonly Dictionary<DownloadDuplicateKey, int> _active = new();
    private HistorySnapshot? _history;
    private List<(DownloadDuplicateKey Key, bool Added)>? _changes;

    public bool ActiveLoaded { get; private set; }
    public int? HistoryCount => _history?.Count;

    public void RestoreActive(IReadOnlyList<DownloadTask> tasks)
    {
        _activeIds.Clear();
        _active.Clear();
        foreach (var task in tasks) SetActive(task);
        ActiveLoaded = true;
    }

    public bool TryFind(DownloadDuplicateKey key, out DownloadDuplicateKind kind)
    {
        kind = DownloadDuplicateKind.None;
        if (!ActiveLoaded || _history == null) return false;
        if (_active.ContainsKey(key)) kind = DownloadDuplicateKind.Active;
        else if (_history.Contains(key)) kind = DownloadDuplicateKind.Completed;
        return true;
    }

    public void SetActive(DownloadTask task)
    {
        if (task.Phase == DownloadPhase.Deleted)
        {
            RemoveActive(task.Id);
            return;
        }

        var key = DownloadDuplicateKey.From(task.Metadata.Media.Cid, task.Plan.RequestedContent);
        if (_activeIds.TryGetValue(task.Id, out var previous))
        {
            if (key == previous) return;
            Decrement(_active, previous);
        }

        _activeIds[task.Id] = key;
        _active[key] = _active.GetValueOrDefault(key) + 1;
    }

    public void RemoveActive(DownloadTaskId id)
    {
        if (_activeIds.Remove(id, out var key)) Decrement(_active, key);
    }

    public void BeginHistoryScan() => _changes = [];

    public void EndHistoryScan(HistorySnapshot? snapshot)
    {
        var changes = _changes;
        _changes = null;
        if (snapshot == null || changes == null) return;

        // The reader sees the state at BeginHistoryScan. Replay later commits before making it visible.
        foreach (var (key, added) in changes)
        {
            if (added) snapshot.Add(key);
            else snapshot.Remove(key);
        }
        _history = snapshot;
    }

    public void AddHistory(DownloadHistoryRecord record)
    {
        var key = DownloadDuplicateKey.From(record.Cid, record.EffectiveRequestedContent);
        _changes?.Add((key, true));
        _history?.Add(key);
    }

    public void RemoveHistory(DownloadDuplicateKey key)
    {
        _changes?.Add((key, false));
        _history?.Remove(key);
    }

    public void ClearHistory()
    {
        _changes = null;
        _history = new HistorySnapshot();
    }

    public void InvalidateHistory() => _history = null;

    internal sealed class HistorySnapshot
    {
        private readonly Dictionary<DownloadDuplicateKey, int> _counts = new();

        public int Count { get; private set; }
        public bool Contains(DownloadDuplicateKey key) => _counts.ContainsKey(key);

        public void Add(DownloadDuplicateKey key)
        {
            _counts[key] = _counts.GetValueOrDefault(key) + 1;
            Count++;
        }

        public void Remove(DownloadDuplicateKey key)
        {
            if (Decrement(_counts, key)) Count--;
        }
    }

    private static bool Decrement(Dictionary<DownloadDuplicateKey, int> counts, DownloadDuplicateKey key)
    {
        if (!counts.TryGetValue(key, out var count)) return false;
        if (count == 1) counts.Remove(key);
        else counts[key] = count - 1;
        return true;
    }
}
