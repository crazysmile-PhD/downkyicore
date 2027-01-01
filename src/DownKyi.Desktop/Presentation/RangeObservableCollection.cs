using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

namespace DownKyi.Presentation;

internal sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public RangeObservableCollection()
    {
    }

    public RangeObservableCollection(IEnumerable<T> items) : base(items)
    {
    }

    public void AddRange(IEnumerable<T> items)
    {
        var added = items as ICollection<T> ?? items.ToList();
        if (added.Count == 0) return;

        CheckReentrancy();
        foreach (var item in added)
        {
            Items.Add(item);
        }

        RaiseReset();
    }

    public void InsertRange(int start, T[] items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Length == 0) return;

        CheckReentrancy();
        if (Items is List<T> list)
        {
            list.InsertRange(start, items);
        }
        else
        {
            for (var i = 0; i < items.Length; i++) Items.Insert(start + i, items[i]);
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, items, start));
    }

    public void ReplaceRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        RaiseReset();
    }

    private void RaiseReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
