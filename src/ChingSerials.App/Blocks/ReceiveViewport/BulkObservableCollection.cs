using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    // WinRT's IObservableVector adapter only supports single-item Add/Remove notifications;
    // below this threshold emit incremental single-item changes to keep ItemsRepeater layout
    // and scroll position rock-solid; above it fall back to a single batched Reset.
    private const int IncrementalEventThreshold = 48;

    /// <summary>
    /// Appends <paramref name="items"/> while enforcing <paramref name="maxItems"/>.
    /// Returns <c>true</c> when head items were evicted or a collection Reset was emitted
    /// (meaning the host ScrollView may adjust <c>VerticalOffset</c> via layout anchoring).
    /// </summary>
    public bool AddRange(IReadOnlyList<T> items, int maxItems)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return false;
        }

        CheckReentrancy();

        var projectedCount = Items.Count + items.Count;
        var excess = maxItems > 0 && projectedCount > maxItems ? projectedCount - maxItems : 0;

        if (items.Count <= IncrementalEventThreshold && excess <= IncrementalEventThreshold)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var insertIndex = Items.Count;
                Items.Add(item);
                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, item, insertIndex));
            }

            for (var i = 0; i < excess; i++)
            {
                var removed = Items[0];
                Items.RemoveAt(0);
                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, 0));
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            return excess > 0;
        }

        for (var i = 0; i < items.Count; i++)
        {
            Items.Add(items[i]);
        }

        if (excess > 0)
        {
            if (Items is List<T> list)
            {
                list.RemoveRange(0, excess);
            }
            else
            {
                for (var i = 0; i < excess; i++)
                {
                    Items.RemoveAt(0);
                }
            }
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        return true;
    }

    public void ReplaceAll(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();

        Items.Clear();
        for (var i = 0; i < items.Count; i++)
        {
            Items.Add(items[i]);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
