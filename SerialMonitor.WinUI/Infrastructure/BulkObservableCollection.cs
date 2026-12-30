using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SerialMonitor.WinUI.Infrastructure;

public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }
        NotifyReset();
    }

    internal void RemoveFirstAndAppend(int count, IEnumerable<T> tail)
    {
        ArgumentNullException.ThrowIfNull(tail);
        CheckReentrancy();
        // ObservableCollection uses a List<T>. Shift the surviving rows once.
        if (Items is List<T> list) list.RemoveRange(0, count);
        else for (int i = 0; i < count; i++) Items.RemoveAt(0);
        foreach (var item in tail) Items.Add(item);
        NotifyReset();
    }

    private void NotifyReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
