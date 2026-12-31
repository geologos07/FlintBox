// SPDX-License-Identifier: MPL-2.0
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace FlintBox;

internal static class LiveRowChecks
{
    private sealed record Reading(int Id, int Rate);

    internal static void Check()
    {
        var grid = new DataGrid { IsReadOnly = true, CanUserAddRows = false,
            AutoGenerateColumns = false, CanUserSortColumns = true, RowHeight = 32 };
        var column = new DataGridTextColumn { Binding = new Binding("Value.Rate"), Width = 600 };
        grid.Columns.Add(column);
        var host = new Border { Child = grid };
        void Layout()
        {
            host.Measure(new Size(330, 220));
            host.Arrange(new Rect(0, 0, 330, 220));
            grid.UpdateLayout();
            grid.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            grid.UpdateLayout();
        }
        void Populate(IEnumerable<Reading> rows) => LiveRows.Sync(grid, rows, item => item.Id);
        var data = Enumerable.Range(1, 50).Select(i => new Reading(i, i)).ToArray();
        Populate(data);
        Layout();
        Layout();
        var scroll = FindScroll(grid) ?? throw new InvalidOperationException($"ScrollViewer missing {grid.ActualWidth}, {VisualTreeHelper.GetChildrenCount(grid)}, {grid.Visibility}");
        scroll.ScrollToVerticalOffset(9);
        scroll.ScrollToHorizontalOffset(80);
        Layout();
        double v = scroll.VerticalOffset, h = scroll.HorizontalOffset;
        if (v <= 0 || h <= 0) throw new InvalidOperationException("Test grid did not scroll");
        var selected = grid.Items[10];
        grid.SelectedItem = selected;
        Layout();
        var container = grid.ItemContainerGenerator.ContainerFromItem(selected);
        var original = grid.ItemsSource;
        int reset = 0, changes = 0;
        ((INotifyCollectionChanged)grid.Items).CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) reset++;
        };
        grid.SelectionChanged += (_, _) => changes++;
        for (int i = 1; i <= 50; i++)
        {
            Populate(data.Select(r => r with { Rate = i + r.Id }));
            Layout();
        }
        if (reset != 0 || changes != 0 || grid.SelectedItem != selected || grid.ItemsSource != original ||
            container == null || container != grid.ItemContainerGenerator.ContainerFromItem(selected) ||
            scroll.VerticalOffset != v || scroll.HorizontalOffset != h ||
            (column.GetCellContent(selected) as TextBlock)?.Text != "61")
            throw new InvalidOperationException($"WPF refresh reset={reset}, changes={changes}, scroll={v}/{h}, cell={(column.GetCellContent(selected) as TextBlock)?.Text}");

        grid.Items.SortDescriptions.Add(new SortDescription("Value.Rate", ListSortDirection.Descending));
        Layout();
        reset = changes = 0;
        Populate(data.Select(r => r.Id == 11 ? r with { Rate = 500 } : r));
        Layout();
        if (grid.Items[0] != selected || grid.SelectedItem != selected || reset != 0 || changes != 0)
            throw new InvalidOperationException($"WPF live sort index={grid.Items.IndexOf(selected)}, reset={reset}, changes={changes}");
        Populate([new(2, 1), new(2, 2)]);
        if (grid.SelectedItem != null || grid.Items.Count != 2) throw new InvalidOperationException("Removed selection");
        Populate([]);
        if (grid.Items.Count != 0 || grid.ItemsSource != original) throw new InvalidOperationException("Empty snapshot");
    }

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }
}
