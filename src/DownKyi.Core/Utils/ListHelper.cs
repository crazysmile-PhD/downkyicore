using System.Collections.ObjectModel;

namespace DownKyi.Core.Utils;

public static class ListHelper
{
    public static void AddUnique<T>(IList<T> list, T item)
    {
        ArgumentNullException.ThrowIfNull(list);

        if (!list.Contains(item))
        {
            list.Add(item);
        }
    }

    public static void InsertUnique<T>(Collection<T> list, T item, int index)
    {
        ArgumentNullException.ThrowIfNull(list);

        list.Remove(item);
        list.Insert(index, item);
    }
}
