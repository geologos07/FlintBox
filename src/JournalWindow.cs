// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FlintBox;

internal sealed partial class JournalWindow : Window
{
    private static Brush Back => FlintAppearance.ColorBrush("Window");
    private static Brush Surface => FlintAppearance.ColorBrush("Panel");
    private static Brush Line => FlintAppearance.ColorBrush("Border");
    private static Brush Text => FlintAppearance.ColorBrush("Foreground");
    private static Brush Muted => FlintAppearance.ColorBrush("Muted");
    private static Brush Accent => FlintAppearance.ColorBrush("Info");

    private readonly Profile profile;
    private readonly Func<string?> password;
    private readonly CancellationTokenSource lifetime;
    private readonly bool offline;
    private readonly JournalFeed feed = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DataGrid grid = new();
    private readonly TextBox query = new() { MaxLength = 256 };
    private readonly ComboBox level = new();
    private readonly ComboBox service = new() { IsEditable = true, IsTextSearchEnabled = false };
    private readonly TabControl tabs = new();
    private readonly TextBlock status = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock count = new() { Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox pause = new() { Content = "Пауза" };
    private readonly CheckBox follow = new() { Content = "Автопрокрутка", IsChecked = true };
    private readonly Button refresh;
    private readonly Button copy;
    private readonly Button export;
    private JournalEntry[] systemRows = [], kernelRows = [];
    private JournalEntry[]? pausedSystem, pausedKernel;
    private readonly JournalRows visible = new();
    private long version = -1;
    private long evicted;
    private long pausedEvicted;
    private bool closed, dirty = true, collecting, loadingKernel, exporting;
    private bool hasCredential;
    private string? credential;
    private string? systemStatus;
    private string kernelStatus = "Снимок ещё не загружен.";
    private string? actionStatus;

    internal JournalWindow(Profile profile, Func<string?> password, CancellationToken lifetime, bool offline = false)
    {
        this.profile = profile;
        this.password = password;
        this.lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        this.offline = offline;
        Title = "FlintBox · Журнал";
        Width = 1120;
        Height = 700;
        MinWidth = 900;
        MinHeight = 550;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Back;
        Foreground = Text;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        UseLayoutRounding = true;

        refresh = Button("Обновить снимок", (_, _) =>
        {
            if (KernelMode) LoadKernel();
            else StartStream();
        });
        copy = Button("Копировать", (_, _) => Copy());
        export = Button("Экспорт на D:…", (_, _) => Export());
        Content = CreateLayout();
        timer.Tick += (_, _) => Update();
        Loaded += (_, _) => Start();
        Closed += (_, _) =>
        {
            closed = true;
            timer.Stop();
            this.lifetime.Cancel();
            this.lifetime.Dispose();
            credential = null;
        };
    }

    private bool KernelMode => tabs.SelectedIndex == 1;

    private UIElement CreateLayout()
    {
        var root = new DockPanel { Margin = new Thickness(22) };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        heading.Children.Add(new TextBlock { Text = "Журнал", FontSize = 25, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(status);
        AddDock(root, heading, Dock.Top);

        tabs.Background = Back;
        tabs.BorderThickness = new Thickness(0);
        tabs.Margin = new Thickness(0, 0, 0, 10);
        tabs.Items.Add(new TabItem { Header = "OpenWrt (logread)" });
        tabs.Items.Add(new TabItem { Header = "Ядро (dmesg)" });
        tabs.SelectedIndex = 0;
        tabs.SelectionChanged += (_, _) =>
        {
            actionStatus = null;
            if (IsLoaded && KernelMode && !loadingKernel && kernelRows.Length == 0) LoadKernel();
            dirty = true;
            if (IsLoaded) Update();
        };
        AddDock(root, tabs, Dock.Top);

        var controls = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        actions.Children.Add(refresh);
        actions.Children.Add(copy);
        actions.Children.Add(export);
        AddDock(controls, actions, Dock.Right);
        var filters = new Grid();
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 150 });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 145 });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 150 });
        controls.Children.Add(filters);
        AddFilter(filters, 0, "Уровень", level);
        AddFilter(filters, 1, "Служба или источник", service);
        AddFilter(filters, 2, "Поиск", query);
        level.Items.Add(new ComboBoxItem { Content = "Все уровни" });
        foreach (JournalLevel item in Enum.GetValues<JournalLevel>())
        {
            if (item == JournalLevel.Event) continue;
            string label = item == JournalLevel.Unknown ? "Без уровня" : new JournalEntry("", item, "", "", "").LevelText;
            level.Items.Add(new ComboBoxItem { Content = label, Tag = item });
        }
        level.SelectedIndex = 0;
        foreach (string item in new[] { "WAN/PPPoE", "DHCP", "DNS", "Wi-Fi", "Firewall", "USB" })
            service.Items.Add(item);
        query.TextChanged += (_, _) => FilterChanged();
        level.SelectionChanged += (_, _) => FilterChanged();
        service.SelectionChanged += (_, _) => FilterChanged();
        service.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => FilterChanged()));
        AddDock(root, controls, Dock.Top);

        var view = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        AddDock(view, count, Dock.Right);
        var options = new StackPanel { Orientation = Orientation.Horizontal };
        options.Children.Add(pause);
        options.Children.Add(follow);
        pause.Margin = new Thickness(0, 0, 18, 0);
        pause.Click += (_, _) =>
        {
            pausedSystem = pause.IsChecked == true ? systemRows : null;
            pausedKernel = pause.IsChecked == true ? kernelRows : null;
            pausedEvicted = evicted;
            dirty = true;
            Update(resuming: pausedSystem is null);
        };
        follow.Click += (_, _) => { if (follow.IsChecked == true) ScrollToEnd(whilePaused: true); };
        view.Children.Add(options);
        AddDock(root, view, Dock.Top);

        var details = new Border
        {
            Background = Surface,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(10, 6, 10, 6),
            Child = new ScrollViewer { Content = detail, MaxHeight = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        AddDock(root, details, Dock.Bottom);
        ConfigureGrid();
        root.Children.Add(grid);
        return root;
    }

    private void ConfigureGrid()
    {
        grid.Background = Surface;
        grid.Foreground = Text;
        grid.BorderBrush = Line;
        grid.GridLinesVisibility = DataGridGridLinesVisibility.None;
        grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        grid.IsReadOnly = true;
        grid.CanUserAddRows = false;
        grid.CanUserResizeRows = false;
        grid.CanUserSortColumns = false;
        grid.AutoGenerateColumns = false;
        grid.RowHeight = 27;
        grid.EnableRowVirtualization = true;
        ScrollViewer.SetCanContentScroll(grid, true);
        VirtualizingPanel.SetScrollUnit(grid, ScrollUnit.Item);
        grid.ItemsSource = visible.Items;
        grid.ClipboardCopyMode = DataGridClipboardCopyMode.None;
        grid.SelectionChanged += (_, _) =>
        {
            detail.Text = grid.SelectedItem is JournalEntry row ? row.Message : "Выберите запись, чтобы прочитать сообщение целиком.";
            copy.IsEnabled = grid.SelectedItems.Count > 0;
        };
        grid.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            Copy();
        };
        var rowStyle = new Style(typeof(DataGridRow), (Style)FindResource(typeof(DataGridRow)));
        SetRowColor(rowStyle, "Событие", Accent);
        SetRowColor(rowStyle, "Предупреждение", FlintAppearance.ColorBrush("Warning"));
        foreach (string severe in new[] { "Авария", "Тревога", "Критический", "Ошибка" })
            SetRowColor(rowStyle, severe, FlintAppearance.ColorBrush("Danger"));
        var selected = new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Control.ForegroundProperty, Text));
        rowStyle.Triggers.Add(selected);
        grid.RowStyle = rowStyle;

        AddColumn("Время", nameof(JournalEntry.Time), 195);
        AddColumn("Уровень", nameof(JournalEntry.LevelText), 130);
        AddColumn("Источник", nameof(JournalEntry.Source), 126);
        AddColumn("Служба", nameof(JournalEntry.Service), 106);
        AddColumn("Сообщение", nameof(JournalEntry.Message), null);
    }

    private static void SetRowColor(Style style, string level, Brush color)
    {
        var trigger = new DataTrigger { Binding = new Binding(nameof(JournalEntry.LevelText)), Value = level };
        trigger.Setters.Add(new Setter(Control.ForegroundProperty, color));
        style.Triggers.Add(trigger);
    }

    private void AddColumn(string label, string property, int? width)
    {
        var display = new Style(typeof(TextBlock));
        display.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(8, 0, 8, 0)));
        display.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        display.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = label, Binding = new Binding(property), ElementStyle = display,
            Width = width is int pixels ? new DataGridLength(pixels) : new DataGridLength(1, DataGridLengthUnitType.Star)
        });
    }

    private static void AddFilter(Grid filters, int column, string name, Control control)
    {
        control.MinHeight = 29;
        control.BorderBrush = Line;
        if (control is TextBox box) box.CaretBrush = Text;
        AutomationProperties.SetName(control, name);
        var field = new StackPanel { Margin = new Thickness(0, 0, 9, 0) };
        field.Children.Add(new TextBlock { Text = name, Foreground = Muted, Margin = new Thickness(0, 0, 0, 4) });
        field.Children.Add(control);
        Grid.SetColumn(field, column);
        filters.Children.Add(field);
    }

    private static void AddDock(DockPanel parent, UIElement child, Dock side)
    {
        DockPanel.SetDock(child, side);
        parent.Children.Add(child);
    }

    private static Button Button(string label, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = label, Margin = new Thickness(5, 0, 0, 0), Padding = new Thickness(9, 5, 9, 5),
            MinHeight = 29
        };
        button.Click += click;
        return button;
    }
}
