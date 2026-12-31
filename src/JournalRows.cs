// SPDX-License-Identifier: MPL-2.0
using System.Collections.ObjectModel;

namespace FlintBox;

internal sealed class JournalRows
{
    private readonly ObservableCollection<JournalEntry> rows = [];

    internal JournalRows() => Items = new(rows);

    internal ReadOnlyObservableCollection<JournalEntry> Items { get; }

    internal (bool Changed, int? ScrollIndex) Apply(JournalEntry[] next, int? topIndex = null)
    {
        if (rows.SequenceEqual(next, ReferenceEqualityComparer.Instance)) return (false, null);

        var nextPositions = new Dictionary<JournalEntry, int>(next.Length, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < next.Length; i++)
            nextPositions.Add(next[i], i);
        int? scrollIndex = topIndex is int index ? FindScrollIndex(index, nextPositions) : null;

        for (int i = rows.Count - 1; i >= 0; i--)
            if (!nextPositions.ContainsKey(rows[i])) rows.RemoveAt(i);

        // A feed snapshot and a filter both preserve the order of retained entries.
        // Insert around those entries so WPF keeps their rows and selection.
        for (int i = 0; i < next.Length; i++)
        {
            if (i < rows.Count && ReferenceEquals(rows[i], next[i])) continue;
            rows.Insert(i, next[i]);
        }
        return (true, scrollIndex);
    }

    private int FindScrollIndex(int topIndex, Dictionary<JournalEntry, int> nextPositions)
    {
        for (int i = topIndex; i < rows.Count; i++)
            if (nextPositions.TryGetValue(rows[i], out int nextIndex)) return nextIndex;
        for (int i = topIndex - 1; i >= 0; i--)
            if (nextPositions.TryGetValue(rows[i], out int previousIndex)) return previousIndex;
        return 0;
    }
}
