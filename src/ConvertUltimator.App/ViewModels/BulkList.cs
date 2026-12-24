using System.Collections.Specialized;
using System.ComponentModel;

namespace ConvertUltimator.App.ViewModels;

/// <summary>A list that tells the window once about any number of changes. Adding 10,000 rows one by one would freeze it.</summary>
public sealed class BulkList<T> : List<T>, INotifyCollectionChanged, INotifyPropertyChanged
{
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void ReplaceAll(IEnumerable<T> items)
    {
        var fresh = items as IReadOnlyList<T> ?? [.. items];
        if (fresh.Count == Count && fresh.SequenceEqual(this))
        {
            return;
        }

        Clear();
        AddRange(fresh);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
