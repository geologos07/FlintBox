// SPDX-License-Identifier: MPL-2.0
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace FlintBox;

// The item is stable for the lifetime of a logical row. Templates and sort
// paths bind through Value, so a new sample does not recreate the row.
internal sealed class LiveRow<T>(T value) : INotifyPropertyChanged
{
    public T Value { get; private set; } = value;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(T next)
    {
        if (EqualityComparer<T>.Default.Equals(Value, next)) return;
        Value = next;
        PropertyChanged?.Invoke(this, new(nameof(Value)));
    }
}

internal static class LiveRows
{
    internal static T? Selected<T>(Selector control) where T : class =>
        (control.SelectedItem as LiveRow<T>)?.Value;

    internal static void Select<T>(Selector control, Predicate<T> matches)
    {
        var row = control.Items.OfType<LiveRow<T>>().FirstOrDefault(r => matches(r.Value));
        if (!ReferenceEquals(control.SelectedItem, row)) control.SelectedItem = row;
    }

    internal static void Sync<T, TKey>(ItemsControl control, IEnumerable<T> snapshot, Func<T, TKey> key)
        where TKey : notnull
    {
        if (control.ItemsSource is not ObservableCollection<LiveRow<T>> items)
        {
            items = new(snapshot.Select(value => new LiveRow<T>(value)));
            control.ItemsSource = items;
            if (control is DataGrid { CanUserSortColumns: true } &&
                control.Items is ICollectionViewLiveShaping { CanChangeLiveSorting: true } view)
                view.IsLiveSorting = true;
            return;
        }

        // Most polls only change counters. Avoid allocating a queue per row on that path.
        var next = snapshot as IReadOnlyList<T> ?? snapshot.ToArray();
        if (next.Count == items.Count)
        {
            int i = 0;
            while (i < next.Count && EqualityComparer<TKey>.Default.Equals(key(items[i].Value), key(next[i]))) i++;
            if (i == next.Count)
            {
                for (i = 0; i < next.Count; i++) items[i].Update(next[i]);
                return;
            }
        }

        // Match repeated keys by occurrence. Historical events can have
        // identical timestamps and fields. Never collapse them into one row.
        var existing = new Dictionary<TKey, Queue<LiveRow<T>>>();
        foreach (var item in items)
        {
            var id = key(item.Value);
            if (!existing.TryGetValue(id, out var matches)) existing[id] = matches = new();
            matches.Enqueue(item);
        }

        var desired = new List<LiveRow<T>>(next.Count);
        foreach (var value in next)
        {
            if (existing.TryGetValue(key(value), out var matches) && matches.TryDequeue(out var row))
            {
                row.Update(value);
                desired.Add(row);
            }
            else desired.Add(new(value));
        }
        var missing = existing.Values.SelectMany(queue => queue).ToHashSet();
        if (missing.Count != 0)
            for (int i = items.Count - 1; i >= 0; i--)
                if (missing.Contains(items[i])) items.RemoveAt(i);

        for (int i = 0; i < desired.Count; i++)
        {
            var row = desired[i];
            if (i < items.Count && ReferenceEquals(items[i], row)) continue;
            int old = i < items.Count ? items.IndexOf(row) : -1;
            if (old < 0) items.Insert(i, row);
            else items.Move(old, i);
        }
    }
}
