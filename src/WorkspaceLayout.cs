// SPDX-License-Identifier: MPL-2.0
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FlintBox;

public partial class MainWindow
{
    private WorkspaceLayout? layoutManager;

    private void InitWorkspaceLayout()
    {
        if (session is null || layoutManager is not null) return;
        var widgets = Metrics.Children.OfType<FrameworkElement>().Take(3).ToList();
        foreach (var target in new FrameworkElement[] { Chart, Summary })
            widgets.Add(Home.Children.OfType<FrameworkElement>().First(child => child.IsAncestorOf(target)));
        layoutManager = new WorkspaceLayout(this, MainPanel, Nav, Home, Metrics, widgets, Summary, Rows, Dashboard,
            WorkspaceScope.For(profile, JournalEdition), () => page, Navigate);
    }

    internal WorkspaceLayout? WorkspaceLayoutManager => layoutManager;

    private void WorkspaceLayoutWindow() => layoutManager?.Open();

    private void AddWorkspaceLayoutFavorites(ContextMenu menu) => layoutManager?.AddFavorites(menu);
}

internal sealed class WorkspaceLayout
{
    private const int Version = 1;
    private const int SizeLimit = 32 * 1024;
    private const int MinimumScale = 85;
    private const int MaximumScale = 125;
    private const string Extension = ".flint-layout.json";
    private static readonly string[] Sections = ["Обзор", "Интерфейсы", "Клиенты", "Система", "Подключение"];
    private static readonly string[] Widgets = ["Процессор", "Память", "Хранилище", "Трафик WAN", "Клиенты в обзоре"];
    private static readonly string[] Tables = ["Клиенты в обзоре", "Интерфейсы", "Группы клиентов"];
    private static readonly string[][] Headings =
    [
        ["Устройство / MAC", "IPv4 / Статус", "Точка доступа", "Стандарт", "Частота", "Канал", "Ширина", "RX", "TX"],
        ["Интерфейс", "Состояние", "Адрес", "Вход", "Выход", "Принято", "Передано"],
        ["Имя", "Подключение", "IP и MAC", "Скорость", "Трафик", "Резерв IP", "Блокировка", "Ещё", "Радиолиния", "Точка"]
    ];
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        MaxDepth = 8
    };
    private static readonly HashSet<string> ChildKinds = new(StringComparer.Ordinal)
    {
        "FleetDashboard", "fleet-details", "Editor", "TrendWindow", "RadioView", "DeviceBook",
        "NetworkTools", "WorkspaceHub", "RevisionWindow"
    };

    static WorkspaceLayout()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window)
                {
                    string kind = window.GetType().Name;
                    if (ChildKinds.Contains(kind)) TrackOwned(window, kind);
                }
            }));
    }

    private readonly Window owner;
    private readonly FrameworkElement surface;
    private readonly Panel navigation;
    private readonly Grid home;
    private readonly System.Windows.Controls.Primitives.UniformGrid metrics;
    private readonly FrameworkElement[] widgets;
    private readonly GridLength[] homeHeights;
    private readonly double[] homeMinimums;
    private readonly int metricColumns;
    private readonly Func<int> getPage;
    private readonly Action<int> navigate;
    private readonly TableBinding[] bindings;
    private readonly Dictionary<Window, string> tracked = [];
    private Dictionary<string, SavedBounds> children = new(StringComparer.Ordinal);
    private LayoutDocument layout = Defaults();
    private MonitorLocation? originalMonitor;
    private string? storage;
    private string? loadNote;
    private Editor? editor;

    internal WorkspaceLayout(Window owner, FrameworkElement surface, Panel navigation, Grid home,
        System.Windows.Controls.Primitives.UniformGrid metrics, IReadOnlyList<FrameworkElement> widgets, DataGrid overview,
        DataGrid interfaces, ClientDashboard clients, string scope, Func<int> getPage, Action<int> navigate)
    {
        this.owner = owner;
        this.surface = surface;
        this.navigation = navigation;
        this.home = home;
        this.metrics = metrics;
        this.widgets = widgets.ToArray();
        this.getPage = getPage;
        this.navigate = navigate;
        homeHeights = home.RowDefinitions.Select(row => row.Height).ToArray();
        homeMinimums = home.RowDefinitions.Select(row => row.MinHeight).ToArray();
        metricColumns = metrics.Columns;
        bindings = [new(0, overview), new(1, interfaces),
            .. new[] { "Online", "Offline", "Other" }.Select(name => clients.FindName(name))
                .OfType<DataGrid>().Select(grid => new TableBinding(2, grid))];

        ReadLocal(scope);
        Apply();
        interfaces.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true && !bindings[1].HasDefaults)
                _ = owner.Dispatcher.InvokeAsync(() => ApplyTable(bindings[1]), DispatcherPriority.Loaded);
        };
        foreach (var binding in bindings) binding.AddEditorAction(() => Open(binding.Index + 1));
        owner.PreviewKeyDown += Shortcuts;
        owner.Closing += (_, e) =>
        {
            if (!e.Cancel)
            {
                bool changed = false;
                foreach (var (window, kind) in tracked) changed |= CaptureChild(window, kind);
                KeepPositionAndSorting(changed);
            }
        };
    }

    internal static void TrackOwned(Window window, string kind)
    {
        if (!ChildKinds.Contains(kind)) return;
        Window? ancestor = window.Owner;
        while (ancestor is not null && ancestor is not MainWindow) ancestor = ancestor.Owner;
        if (ancestor is MainWindow { WorkspaceLayoutManager: { } manager }) manager.Track(window, kind);
    }

    private void Track(Window window, string kind)
    {
        if (!tracked.TryAdd(window, kind)) return;
        if (window.IsLoaded) RestoreChild(window, kind);
        else window.Loaded += (_, _) => RestoreChild(window, kind);
        window.Closing += (_, e) =>
        {
            if (!e.Cancel && CaptureChild(window, kind)) KeepPositionAndSorting(true);
        };
        window.Closed += (_, _) => tracked.Remove(window);
    }

    private bool CaptureChild(Window window, string kind)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (window.WindowState != WindowState.Normal || CurrentMonitor(window) is not { } monitor ||
            handle == IntPtr.Zero || !GetWindowRect(handle, out var rect)) return false;
        var saved = new SavedBounds(monitor.X, monitor.Y, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        if (!ValidBounds(saved) || children.GetValueOrDefault(kind) == saved) return false;
        children[kind] = saved;
        return true;
    }

    private void RestoreChild(Window window, string kind)
    {
        if (!children.TryGetValue(kind, out var saved)) return;
        var handle = new WindowInteropHelper(window).Handle;
        var target = MonitorFromPoint(new MonitorPoint { X = saved.MonitorX, Y = saved.MonitorY }, 0);
        if (handle == IntPtr.Zero || DescribeMonitor(target) is not { } monitor ||
            FitChild(saved, monitor.Work) is not { } fitted) return;
        if (window.SizeToContent != SizeToContent.Manual)
        {
            if (!GetWindowRect(handle, out var current)) return;
            fitted = FitChild(fitted with { Width = current.Right - current.Left, Height = current.Bottom - current.Top }, monitor.Work)!;
            if (fitted is null) return;
        }
        uint flags = window.SizeToContent == SizeToContent.Manual ? 0x0014u : 0x0015u;
        _ = SetWindowPos(handle, IntPtr.Zero, fitted.X, fitted.Y, fitted.Width, fitted.Height, flags);
    }

    private static bool ValidBounds(SavedBounds? bounds) => bounds is
        { Width: >= 100 and <= 20000, Height: >= 80 and <= 20000 };

    private static SavedBounds? FitChild(SavedBounds saved, MonitorRect work)
    {
        int width = Math.Min(saved.Width, work.Right - work.Left);
        int height = Math.Min(saved.Height, work.Bottom - work.Top);
        if (width <= 0 || height <= 0) return null;
        return saved with
        {
            X = Math.Clamp(saved.X, work.Left, work.Right - width),
            Y = Math.Clamp(saved.Y, work.Top, work.Bottom - height),
            Width = width, Height = height
        };
    }

    internal void Open(int tab = 0)
    {
        if (editor is { } existing)
        {
            existing.SelectTab(tab);
            existing.Activate();
            return;
        }
        var window = new Editor(CaptureSorting(), loadNote, ApplyAndSave) { Owner = owner };
        window.SelectTab(tab);
        editor = window;
        window.Closed += (_, _) => editor = null;
        window.Show();
    }

    internal void AddFavorites(ContextMenu menu)
    {
        foreach (int index in layout.Favorites)
        {
            var item = new MenuItem { Header = Sections[index] };
            item.Click += (_, _) => navigate(index);
            menu.Items.Add(item);
        }
    }

    private void Shortcuts(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.L)
        {
            Open();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt) &&
            e.Key >= Key.D1 && e.Key <= Key.D5)
        {
            int index = (int)e.Key - (int)Key.D1;
            if (index >= layout.Favorites.Length) return;
            navigate(layout.Favorites[index]);
            e.Handled = true;
        }
    }

    private void ReadLocal(string scope)
    {
        try
        {
            string directory = Profiles.DirectoryPath;
            storage = Path.Combine(directory, "workspace-layout-" + scope + ".json");
            if (!File.Exists(storage))
            {
                string legacy = Path.Combine(directory, "workspace-layout.json");
                if (File.Exists(legacy)) layout = Validate(Read<LocalDocument>(legacy).Layout);
                return;
            }
            var saved = Read<LocalDocument>(storage);
            layout = Validate(saved.Layout);
            if (saved.Children is not null)
                children = saved.Children.Where(pair => ChildKinds.Contains(pair.Key) && ValidBounds(pair.Value))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            originalMonitor = saved.Monitor;
            if (originalMonitor is { } point) RestoreMonitor(owner, point);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            loadNote = "Локальная раскладка недоступна или повреждена. Показаны стандартные настройки.";
        }
    }

    private void ApplyAndSave(LayoutDocument next)
    {
        var monitor = CurrentMonitor(owner) ?? originalMonitor;
        SaveLocal(next, monitor);
        originalMonitor = monitor;
        layout = next;
        loadNote = null;
        Apply();
    }

    private void KeepPositionAndSorting(bool childChanged = false)
    {
        if (storage is null || loadNote is not null) return;
        var monitor = CurrentMonitor(owner) ?? originalMonitor;
        var sorted = CaptureSorting();
        if (!childChanged && monitor == originalMonitor && sorted.Tables.SequenceEqual(layout.Tables)) return;
        try
        {
            SaveLocal(sorted, monitor);
            originalMonitor = monitor;
            layout = sorted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void SaveLocal(LayoutDocument next, MonitorLocation? monitor)
    {
        if (storage is null) throw new IOException("Недоступен путь локальной раскладки.");
        Directory.CreateDirectory(Path.GetDirectoryName(storage)!);
        Write(storage, new LocalDocument(next, monitor, children));
    }

    private void Apply()
    {
        surface.LayoutTransform = layout.Scale == 100 ? Transform.Identity :
            new ScaleTransform(layout.Scale / 100d, layout.Scale / 100d);
        for (int i = 0; i < Sections.Length && i < navigation.Children.Count; i++)
            navigation.Children[i].Visibility = layout.HiddenSections.Contains(i) ? Visibility.Collapsed : Visibility.Visible;
        for (int i = 0; i < widgets.Length; i++)
            widgets[i].Visibility = layout.HiddenWidgets.Contains(i) ? Visibility.Collapsed : Visibility.Visible;

        int hiddenMetrics = layout.HiddenWidgets.Count(index => index < 3);
        metrics.Columns = Math.Max(1, metricColumns - hiddenMetrics);
        SetHomeRow(Grid.GetRow(metrics), hiddenMetrics == 3 && metricColumns == 3);
        for (int i = 3; i < widgets.Length; i++)
            SetHomeRow(Grid.GetRow(widgets[i]), layout.HiddenWidgets.Contains(i));

        foreach (var table in bindings) ApplyTable(table);
        if (layout.HiddenSections.Contains(getPage())) navigate(0);
    }

    private void SetHomeRow(int index, bool hidden)
    {
        var row = home.RowDefinitions[index];
        row.MinHeight = hidden ? 0 : homeMinimums[index];
        row.Height = hidden ? new GridLength(0) : homeHeights[index];
    }

    private void ApplyTable(TableBinding table) => table.Apply(layout.Tables.FirstOrDefault(item => item.Table == table.Index));

    private LayoutDocument CaptureSorting()
    {
        var tables = layout.Tables.ToList();
        foreach (var binding in bindings.Where(table => table.Index < 2 && table.IsReady))
        {
            var saved = tables.SingleOrDefault(item => item.Table == binding.Index);
            var current = binding.GetSort();
            if (current == saved?.Sort) continue;
            if (saved is not null) tables.Remove(saved);
            if (current is not null || saved is { Columns.Length: > 0 })
                tables.Add(new(binding.Index, saved?.Columns ?? [], current));
        }
        return layout with { Tables = tables.OrderBy(item => item.Table).ToArray() };
    }

    private static LayoutDocument Defaults() => new(Version, 100, [], [], [], []);

    private static LayoutDocument Validate(LayoutDocument? value)
    {
        if (value is null || value.Version != Version || value.Scale is < MinimumScale or > MaximumScale ||
            !Indices(value.HiddenWidgets, Widgets.Length) || !Indices(value.HiddenSections, Sections.Length) ||
            !Indices(value.Favorites, Sections.Length) ||
            value.HiddenSections.Any(index => index is 0 or 4 || value.Favorites.Contains(index)) ||
            value.Tables is null || value.Tables.Length > Tables.Length || value.Tables.Any(item => item is null) ||
            !Indices(value.Tables.Select(item => item.Table).ToArray(), Tables.Length))
            throw new InvalidDataException("Проверьте версию и параметры раскладки.");

        foreach (var table in value.Tables)
        {
            int size = Headings[table.Table].Length;
            if (table.Columns is null || (table.Columns.Length != 0 && table.Columns.Length != size) ||
                table.Columns.Any(column => column is null) ||
                !Indices(table.Columns.Select(column => column.Index).ToArray(), size) ||
                table.Columns.Any(column => column.Width is { } width && (!double.IsFinite(width) || width is < 40 or > 1200)) ||
                (table.Columns.Length > 0 && table.Columns.All(column => !column.Visible)) ||
                table.Sort is { } sort && (table.Table == 2 || sort.Index < 0 || sort.Index >= size ||
                    table.Columns.Any(column => column.Index == sort.Index && !column.Visible)))
                throw new InvalidDataException("Проверьте ширину, видимость и сортировку столбцов.");
        }
        return value;
    }

    private static bool Indices(int[]? indices, int size) =>
        indices is not null && indices.Length <= size && indices.Distinct().Count() == indices.Length &&
        indices.All(index => index >= 0 && index < size);

    private static T Read<T>(string path) where T : class
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > SizeLimit) throw new InvalidDataException("Размер файла раскладки недопустим.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Файл раскладки изменился при чтении.");
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Пустая раскладка.");
    }

    private static void Write<T>(string path, T value)
    {
        string destination = Path.GetFullPath(path);
        string pending = Path.Combine(Path.GetDirectoryName(destination)!, $"{Guid.NewGuid():N}.flint-layout.tmp");
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    private sealed record LayoutDocument(int Version, int Scale, int[] HiddenSections, int[] Favorites, int[] HiddenWidgets, TableSetting[] Tables);
    private sealed record TableSetting(int Table, ColumnSetting[] Columns, SortSetting? Sort);
    private sealed record ColumnSetting(int Index, bool Visible, double? Width);
    private sealed record SortSetting(int Index, bool Descending);
    private sealed record LocalDocument(LayoutDocument Layout, MonitorLocation? Monitor, Dictionary<string, SavedBounds>? Children = null);
    private sealed record MonitorLocation(int X, int Y);
    private sealed record SavedBounds(int MonitorX, int MonitorY, int X, int Y, int Width, int Height);

    private sealed class TableBinding(int index, DataGrid grid)
    {
        private DataGridLength[]? widths;
        internal int Index => index;
        internal bool IsReady => grid.Columns.Count == Headings[index].Length;
        internal bool HasDefaults => widths is not null;

        private static string PathFor(DataGridColumn column) =>
            column.SortMemberPath is { Length: > 0 } path ? path :
            (column as DataGridBoundColumn)?.Binding is Binding binding ? binding.Path?.Path ?? "" : "";

        internal void AddEditorAction(Action open)
        {
            if (grid.ContextMenu is not null) return;
            var menu = new ContextMenu();
            var action = new MenuItem { Header = "Настроить столбцы…" };
            action.Click += (_, _) => open();
            menu.Items.Add(action);
            grid.ContextMenu = menu;
        }

        internal SortSetting? GetSort()
        {
            if (grid.Items.SortDescriptions.Count != 1) return null;
            var sort = grid.Items.SortDescriptions[0];
            for (int i = 0; i < grid.Columns.Count; i++)
                if (grid.Columns[i].Visibility == Visibility.Visible && PathFor(grid.Columns[i]) == sort.PropertyName)
                    return new(i, sort.Direction == ListSortDirection.Descending);
            return null;
        }

        internal void Apply(TableSetting? table)
        {
            if (!IsReady) return;
            widths ??= grid.Columns.Select(column => column.Width).ToArray();
            var columns = table is { Columns.Length: > 0 } ? table.Columns :
                Enumerable.Range(0, grid.Columns.Count).Select(i => new ColumnSetting(i, true, null)).ToArray();
            for (int order = 0; order < columns.Length; order++)
            {
                var setting = columns[order];
                var column = grid.Columns[setting.Index];
                column.DisplayIndex = order;
                column.Visibility = setting.Visible ? Visibility.Visible : Visibility.Collapsed;
                column.Width = setting.Width is { } width ? new DataGridLength(width) : widths[setting.Index];
            }
            if (index == 2 || !grid.Items.CanSort) return;
            var requested = table?.Sort;
            if (requested == GetSort() && (requested is not null || grid.Items.SortDescriptions.Count == 0)) return;
            using (grid.Items.DeferRefresh())
            {
                grid.Items.SortDescriptions.Clear();
                foreach (var column in grid.Columns) column.SortDirection = null;
                if (requested is { } sort)
                {
                    var column = grid.Columns[sort.Index];
                    string path = PathFor(column);
                    if (path.Length == 0) return;
                    var direction = sort.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
                    grid.Items.SortDescriptions.Add(new SortDescription(path, direction));
                    column.SortDirection = direction;
                }
            }
        }
    }

    private sealed class Editor : Window
    {
        private readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 8) };
        private readonly TabControl tabs = new() { MinHeight = 365 };
        private CheckBox[] sections = [];
        private CheckBox[] favorites = [];
        private CheckBox[] widgets = [];
        private Slider scale = null!;
        private TableDraft[] tables = [];

        internal Editor(LayoutDocument current, string? loadNote, Action<LayoutDocument> apply)
        {
            Title = "Раскладка рабочего окна";
            Width = 660;
            Height = 595;
            MinWidth = 555;
            MinHeight = 470;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var root = new DockPanel { Margin = new(12) };
            var toolbar = new WrapPanel();
            DockPanel.SetDock(toolbar, Dock.Bottom);
            toolbar.Children.Add(ButtonFor("Импорт…", Import));
            toolbar.Children.Add(ButtonFor("Экспорт…", Export));
            toolbar.Children.Add(ButtonFor("Сбросить", () => Load(Defaults(), "Подготовлены исходные настройки. Нажмите «Применить».")));
            toolbar.Children.Add(ButtonFor("Применить", () =>
            {
                apply(Gather());
                notice.Text = "Раскладка применена и сохранена на ПК.";
            }));
            root.Children.Add(toolbar);
            DockPanel.SetDock(notice, Dock.Bottom);
            root.Children.Add(notice);
            root.Children.Add(tabs);
            Content = root;
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                Close();
                e.Handled = true;
            };
            Load(current, loadNote);
        }

        internal void SelectTab(int tab) => tabs.SelectedIndex = tab;

        private Button ButtonFor(string title, Action run)
        {
            var button = new Button { Content = title, Margin = new(0, 0, 6, 0), Padding = new(9, 5, 9, 5) };
            button.Click += (_, _) =>
            {
                try { run(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    notice.Text = ex is InvalidDataException ? ex.Message : "Не удалось прочитать или сохранить раскладку.";
                }
            };
            return button;
        }

        private void Load(LayoutDocument value, string? text)
        {
            tabs.Items.Clear();
            var general = new StackPanel { Margin = new(8) };
            scale = new Slider { Minimum = MinimumScale, Maximum = MaximumScale, Value = value.Scale };
            var scaleText = new TextBlock();
            scaleText.SetBinding(TextBlock.TextProperty, new Binding("Value") { Source = scale, StringFormat = "Масштаб рабочей области · {0:F0} %" });
            general.Children.Add(scaleText);
            general.Children.Add(scale);
            general.Children.Add(new TextBlock { Text = "Разделы в боковой панели и избранное", Margin = new(0, 9, 0, 4) });
            sections = Sections.Select((name, index) => Check(name, !value.HiddenSections.Contains(index))).ToArray();
            favorites = Sections.Select((_, index) => Check("В избранное", value.Favorites.Contains(index))).ToArray();
            for (int i = 0; i < sections.Length; i++)
            {
                var section = sections[i];
                var favorite = favorites[i];
                var line = new StackPanel { Orientation = Orientation.Horizontal };
                section.MinWidth = 150;
                section.IsEnabled = i is not (0 or 4);
                line.Children.Add(section);
                line.Children.Add(favorite);
                section.Unchecked += (_, _) => favorite.IsChecked = false;
                favorite.Checked += (_, _) => section.IsChecked = true;
                general.Children.Add(line);
            }
            general.Children.Add(new TextBlock { Text = "Карточки обзора", Margin = new(0, 9, 0, 4) });
            widgets = Widgets.Select((label, index) => Check(label, !value.HiddenWidgets.Contains(index))).ToArray();
            foreach (var widget in widgets) general.Children.Add(widget);
            general.Children.Add(new TextBlock
            {
                Text = "Ctrl+Shift+L · открыть раскладку\nCtrl+Alt+1…5 · открыть избранный раздел",
                Margin = new(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
            tabs.Items.Add(new TabItem { Header = "Вид и разделы", Content = new ScrollViewer { Content = general } });
            tables = Tables.Select((caption, index) => new TableDraft(index, value.Tables.SingleOrDefault(table => table.Table == index))).ToArray();
            for (int i = 0; i < tables.Length; i++)
                tabs.Items.Add(new TabItem { Header = Tables[i], Content = BuildTable(tables[i]) });
            notice.Text = text ?? "";
        }

        private FrameworkElement BuildTable(TableDraft draft)
        {
            var area = new DockPanel { Margin = new(8) };
            var top = new WrapPanel { Margin = new(0, 0, 0, 7) };
            var order = draft.Grid;
            top.Children.Add(ButtonFor("↑ Выше", () => draft.Move(-1)));
            top.Children.Add(ButtonFor("↓ Ниже", () => draft.Move(1)));
            if (draft.Index != 2)
            {
                top.Children.Add(draft.SortColumn);
                top.Children.Add(draft.Descending);
            }
            DockPanel.SetDock(top, Dock.Top);
            area.Children.Add(top);
            var help = new TextBlock { Text = "Ширина 40–1200. Пустое поле оставляет стандартную ширину.", Margin = new(0, 0, 0, 7) };
            DockPanel.SetDock(help, Dock.Top);
            area.Children.Add(help);
            area.Children.Add(order);
            return area;
        }

        private LayoutDocument Gather() => Validate(new(Version, (int)Math.Round(scale.Value),
            Enumerable.Range(0, sections.Length).Where(i => sections[i].IsChecked != true).ToArray(),
            Enumerable.Range(0, favorites.Length).Where(i => favorites[i].IsChecked == true).ToArray(),
            Enumerable.Range(0, widgets.Length).Where(i => widgets[i].IsChecked != true).ToArray(),
            tables.Select(table => table.Gather()).ToArray()));

        private void Import()
        {
            var picker = new OpenFileDialog { Filter = "Раскладка FlintBox|*" + Extension, CheckFileExists = true };
            if (picker.ShowDialog(this) == true)
                Load(Validate(Read<LayoutDocument>(picker.FileName)), "Раскладка загружена в редактор. Нажмите «Применить».");
        }

        private void Export()
        {
            var value = Gather();
            var picker = new SaveFileDialog
            {
                Filter = "Раскладка FlintBox|*" + Extension,
                FileName = "workspace" + Extension,
                DefaultExt = Extension,
                AddExtension = true
            };
            if (picker.ShowDialog(this) != true) return;
            if (!picker.FileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Выберите имя с расширением " + Extension);
            Write(picker.FileName, value);
            notice.Text = "Раскладка экспортирована.";
        }
    }

    private sealed class TableDraft
    {
        private readonly ObservableCollection<ColumnDraft> items;
        internal readonly DataGrid Grid = new()
        {
            AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserReorderColumns = false, CanUserSortColumns = false, SelectionMode = DataGridSelectionMode.Single
        };
        internal readonly ComboBox SortColumn = new() { MinWidth = 150, Margin = new(5, 0, 6, 0) };
        internal readonly CheckBox Descending = Check("По убыванию", false);
        internal readonly int Index;

        internal TableDraft(int table, TableSetting? saved)
        {
            Index = table;
            var columns = saved is { Columns.Length: > 0 } ? saved.Columns :
                Enumerable.Range(0, Headings[table].Length).Select(i => new ColumnSetting(i, true, null)).ToArray();
            items = new(columns.Select(column => new ColumnDraft(column.Index, Headings[table][column.Index],
                column.Visible, column.Width?.ToString(CultureInfo.CurrentCulture) ?? "")));
            Grid.Columns.Add(new DataGridTextColumn
            {
                Header = "Столбец", IsReadOnly = true, Binding = new Binding(nameof(ColumnDraft.Name)),
                Width = new(1, DataGridLengthUnitType.Star)
            });
            Grid.Columns.Add(new DataGridCheckBoxColumn
            {
                Header = "Виден", Binding = new Binding(nameof(ColumnDraft.Visible)), Width = 80
            });
            Grid.Columns.Add(new DataGridTextColumn
            {
                Header = "Ширина", Binding = new Binding(nameof(ColumnDraft.Width)), Width = 100
            });
            Grid.ItemsSource = items;
            SortColumn.ItemsSource = new[] { "Без сортировки" }.Concat(Headings[table]);
            SortColumn.SelectedIndex = (saved?.Sort?.Index ?? -1) + 1;
            Descending.IsChecked = saved?.Sort?.Descending == true;
            Descending.IsEnabled = SortColumn.SelectedIndex > 0;
            SortColumn.SelectionChanged += (_, _) => Descending.IsEnabled = SortColumn.SelectedIndex > 0;
        }

        internal void Move(int delta)
        {
            if (!Grid.CommitEdit(DataGridEditingUnit.Row, true)) return;
            int from = Grid.SelectedIndex;
            if (from >= 0 && from + delta >= 0 && from + delta < items.Count)
                items.Move(from, from + delta);
        }

        internal TableSetting Gather()
        {
            if (!Grid.CommitEdit(DataGridEditingUnit.Cell, true) || !Grid.CommitEdit(DataGridEditingUnit.Row, true))
                throw new InvalidDataException("Завершите редактирование столбца.");
            var columns = items.Select(item =>
            {
                double? width = null;
                if (!string.IsNullOrWhiteSpace(item.Width))
                {
                    if (!double.TryParse(item.Width, NumberStyles.Float, CultureInfo.CurrentCulture, out double parsed))
                        throw new InvalidDataException("Ширина столбца должна быть числом.");
                    width = parsed;
                }
                return new ColumnSetting(item.Index, item.Visible, width);
            }).ToArray();
            SortSetting? sort = Index != 2 && SortColumn.SelectedIndex > 0
                ? new(SortColumn.SelectedIndex - 1, Descending.IsChecked == true) : null;
            return new(Index, columns, sort);
        }
    }

    private sealed class ColumnDraft(int index, string name, bool visible, string width)
    {
        internal int Index { get; } = index;
        public string Name { get; } = name;
        public bool Visible { get; set; } = visible;
        public string Width { get; set; } = width;
    }

    private static CheckBox Check(string text, bool initial) => new()
    {
        Content = text, IsChecked = initial, Margin = new(0, 2, 0, 2)
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorPoint { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { internal int Size; internal MonitorRect Bounds, Work; internal int Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(MonitorPoint point, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out MonitorRect rect);

    private static MonitorInfo? DescribeMonitor(IntPtr monitor)
    {
        if (monitor == IntPtr.Zero) return null;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfoW(monitor, ref info) ? info : null;
    }

    private static MonitorLocation? CurrentMonitor(Window owner)
    {
        var handle = new WindowInteropHelper(owner).Handle;
        if (handle == IntPtr.Zero || DescribeMonitor(MonitorFromWindow(handle, 2)) is not { } info) return null;
        return new(info.Bounds.Left + (info.Bounds.Right - info.Bounds.Left) / 2,
            info.Bounds.Top + (info.Bounds.Bottom - info.Bounds.Top) / 2);
    }

    private static void RestoreMonitor(Window owner, MonitorLocation point)
    {
        var handle = new WindowInteropHelper(owner).Handle;
        if (handle == IntPtr.Zero) return;
        var target = MonitorFromPoint(new MonitorPoint { X = point.X, Y = point.Y }, 0);
        if (target == MonitorFromWindow(handle, 2) || DescribeMonitor(target) is not { } info) return;
        const uint PreserveSizeAndOrder = 0x0015;
        owner.WindowState = WindowState.Normal;
        _ = SetWindowPos(handle, IntPtr.Zero, info.Work.Left, info.Work.Top, 0, 0, PreserveSizeAndOrder);
        owner.WindowState = WindowState.Maximized;
    }

    internal static void CheckOffline()
    {
        var defaults = Defaults();
        Validate(defaults);
        Reject(defaults with { Scale = MaximumScale + 1 });
        Reject(defaults with { HiddenSections = [4] });
        Reject(defaults with { HiddenSections = [2], Favorites = [2] });
        Reject(defaults with { Tables = [new(2, [], new(0, false))] });
        var child = new SavedBounds(-1280, 400, -1450, 900, 600, 500);
        Require(FitChild(child, new MonitorRect { Left = -1600, Top = 0, Right = -800, Bottom = 700 })
            is { X: -1450, Y: 200, Width: 600, Height: 500 } &&
            FitChild(child, new MonitorRect()) is null && !ValidBounds(child with { Width = -1 }),
            "Окно ограничено рабочей областью доступного монитора");

        var columns = Enumerable.Range(0, Headings[1].Length)
            .Select(i => new ColumnSetting(i, i != 2, i == 1 ? 180 : null)).Reverse().ToArray();
        var custom = Validate(defaults with { Tables = [new(1, columns, new(1, true))], Favorites = [1] });
        Reject(defaults with { Tables = [new(1, columns, new(2, false))] });
        var wire = JsonSerializer.Serialize(custom, Json);
        Validate(JsonSerializer.Deserialize<LayoutDocument>(wire, Json));
        using (var stored = JsonDocument.Parse(wire))
            Require(stored.RootElement.EnumerateObject().Select(pair => pair.Name)
                .SequenceEqual(new[] { "version", "scale", "hiddenSections", "favorites", "hiddenWidgets", "tables" }), "Поля экспортируемой раскладки");
        try
        {
            _ = JsonSerializer.Deserialize<LayoutDocument>(wire.Insert(1, "\"profile\":{},"),
                Json);
            throw new InvalidOperationException("NW08 · Принято неизвестное поле");
        }
        catch (JsonException) { }

        var grid = new DataGrid { AutoGenerateColumns = false };
        for (int i = 0; i < Headings[1].Length; i++)
            grid.Columns.Add(new DataGridTextColumn { SortMemberPath = i == 1 ? "Value.Status" : "Value.Name", Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        LiveRows.Sync(grid, new[] { new LayoutFixture("first", 1), new LayoutFixture("second", 2) }, item => item.Name);
        var row = grid.Items[0];
        grid.SelectedItem = row;
        var table = new TableBinding(1, grid);
        table.Apply(custom.Tables[0]);
        LiveRows.Sync(grid, new[] { new LayoutFixture("first", 3), new LayoutFixture("second", 2) }, item => item.Name);
        Require(ReferenceEquals(grid.SelectedItem, row) && grid.Columns[2].Visibility == Visibility.Collapsed &&
            grid.Columns[1].Width.Value == 180 && grid.Columns[0].DisplayIndex == columns.Length - 1 &&
            table.GetSort() == new SortSetting(1, true), "Настройка столбцов сохраняет строки");
        table.Apply(null);
        Require(grid.Columns[2].Visibility == Visibility.Visible && grid.Columns[1].Width.IsStar &&
            grid.Columns[0].DisplayIndex == 0 && table.GetSort() is null, "Исходная раскладка");
    }

    private sealed record LayoutFixture(string Name, int Status);

    private static void Reject(LayoutDocument document)
    {
        try { Validate(document); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("NW08 · Принята недопустимая раскладка");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("NW08 · " + message);
    }
}
