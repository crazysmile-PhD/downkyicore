using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;

namespace DownKyi.Infrastructure.Downloads;

internal sealed class SqliteDownloadDuplicateIndex
{
    private readonly Dictionary<DownloadTaskId, DownloadDuplicateKey> _activeIds = new();
    private readonly Dictionary<DownloadDuplicateKey, int> _active = new();
    private readonly Dictionary<DownloadDuplicateKey, int> _completed = new();

    public int HistoryCount { get; private set; }

    public DownloadDuplicateKind Find(DownloadDuplicateKey key)
    {
        if (_active.ContainsKey(key)) return DownloadDuplicateKind.Active;
        return _completed.ContainsKey(key) ? DownloadDuplicateKind.Completed : DownloadDuplicateKind.None;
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

    public void AddHistory(DownloadHistoryRecord record) =>
        AddHistory(DownloadDuplicateKey.From(record.Cid, record.EffectiveRequestedContent));

    public void AddHistory(DownloadDuplicateKey key)
    {
        _completed[key] = _completed.GetValueOrDefault(key) + 1;
        HistoryCount++;
    }

    public void RemoveHistory(DownloadDuplicateKey key)
    {
        if (Decrement(_completed, key)) HistoryCount--;
    }

    public void ClearHistory()
    {
        _completed.Clear();
        _completed.TrimExcess();
        HistoryCount = 0;
    }

    private static bool Decrement(Dictionary<DownloadDuplicateKey, int> counts, DownloadDuplicateKey key)
    {
        if (!counts.TryGetValue(key, out var count)) return false;
        if (count == 1) counts.Remove(key);
        else counts[key] = count - 1;
        return true;
    }
}
