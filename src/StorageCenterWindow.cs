// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FlintBox;

internal sealed class StorageCenterWindow : Window
{
    private sealed record BackupRow(StorageBackup Backup, int Occurrence)
    {
        public string Object => Backup.Object;
        public string Source => Backup.Source;
        public string DateText => Backup.DateText;
        public string SizeText => Backup.SizeText;
        public string Evidence => Backup.Evidence;
    }

    readonly ComboBox volumes = new() { DisplayMemberPath = nameof(StorageVolume.Display), MinWidth = 340 };
    readonly TextBlock details = Label("Выберите накопитель.");
    readonly TextBlock cardStatus = Label("");
    readonly TextBlock journal = Label("Данные журнала ещё не получены.");
    readonly DataGrid backups = new() { IsReadOnly = true, AutoGenerateColumns = false, MinHeight = 170,
        MaxHeight = 385, CanUserAddRows = false, CanUserDeleteRows = false };
    readonly Button refresh, files, admin, inspect;
    bool available, busy;
    internal bool IsBusy => busy;
    internal StorageVolume? Selected => volumes.SelectedItem as StorageVolume;
    internal string Status { get => cardStatus.Text; set => cardStatus.Text = value; }

    internal StorageCenterWindow(Action<bool> read, Action files, Action admin, Action inspect)
    {
        Title = "Система · Накопители и резервирование";
        Width = 1000;
        Height = 730;
        MinWidth = 700;
        MinHeight = 485;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        refresh = Command("Обновить", () => read(true));
        this.files = Command("Файлы на Flint", files);
        this.admin = Command("Копии конфигурации Flint", admin);
        this.inspect = Command("SMART выбранного диска", inspect);
        volumes.SelectionChanged += (_, _) => ShowVolume();

        var storage = new StackPanel { Margin = new Thickness(12) };
        storage.Children.Add(Label("Накопители USB"));
        storage.Children.Add(volumes);
        storage.Children.Add(details);
        storage.Children.Add(Commands(this.files, this.inspect));
        storage.Children.Add(Label("Журнал USB и файловых систем"));
        storage.Children.Add(journal);

        Column("Объект", nameof(BackupRow.Object), 145);
        Column("Источник", nameof(BackupRow.Source), 126);
        Column("Дата", nameof(BackupRow.DateText), 140);
        Column("Объём", nameof(BackupRow.SizeText), 92);
        Column("Свидетельство", nameof(BackupRow.Evidence), 210);
        var backup = new StackPanel { Margin = new Thickness(12) };
        backup.Children.Add(backups);
        backup.Children.Add(Commands(this.admin));
        backup.Children.Add(Label("Целостность архива проверяется при работе с копиями конфигурации. Просрочка отмечается при возрасте копии свыше 8 суток."));

        var tabs = new TabControl
        {
            Items = { Tab("Накопители", storage), Tab("Резервирование", backup) },
            Margin = new Thickness(10, 4, 10, 12)
        };
        var layout = new DockPanel();
        var header = Commands(refresh, cardStatus);
        header.Margin = new Thickness(10, 7, 10, 4);
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        layout.Children.Add(tabs);
        Content = layout;
        ShowVolume();
    }

    void Column(string name, string key, int width) => backups.Columns.Add(new DataGridTextColumn
    {
        Header = name, Binding = new System.Windows.Data.Binding("Value." + key), SortMemberPath = "Value." + key,
        Width = new DataGridLength(width)
    });

    internal void Present(StorageSnapshot? snapshot, IReadOnlyList<StorageBackup> rows, bool connected)
    {
        available = connected && snapshot != null;
        var active = Selected?.Name;
        if (!ReferenceEquals(volumes.ItemsSource, snapshot?.Volumes))
        {
            volumes.ItemsSource = snapshot?.Volumes;
            volumes.SelectedItem = snapshot?.Volumes.FirstOrDefault(v => v.Name == active) ?? snapshot?.Volumes.FirstOrDefault();
        }
        var backupRows = rows.GroupBy(row => (row.Object, row.Source))
            .SelectMany(group => group.Select((row, index) => new BackupRow(row, index)));
        LiveRows.Sync(backups, backupRows, row => (row.Object, row.Source, row.Occurrence));
        journal.Text = snapshot is not { KernelAvailable: true } ? "Чтение журнала ядра недоступно."
            : snapshot.KernelIssues.Count == 0 ? "В последнем фрагменте журнала подходящих записей нет."
            : string.Join("\n", snapshot.KernelIssues.Reverse().Select(issue => $"{issue.At:F2} с после загрузки · {issue.Message}"));
        ShowVolume();
    }

    // The WPF binding may fail even when the selected object and details are correct.
    // Exercise both halves of the installed template without opening a popup on the desktop.
    void CheckVolumeText(StorageVolume expected)
    {
        static void Layout(FrameworkElement element)
        {
            element.ApplyTemplate();
            element.Measure(new Size(1000, 730));
            element.Arrange(new Rect(0, 0, 1000, 730));
            element.UpdateLayout();
            element.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        }

        static string Text(DependencyObject node) => node is TextBlock block ? block.Text :
            string.Concat(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(node))
                .Select(i => Text(VisualTreeHelper.GetChild(node, i))));

        Layout((FrameworkElement)Content);
        var presenter = (ContentPresenter)volumes.Template.FindName("SelectedItem", volumes);
        Layout(presenter);
        if (!ReferenceEquals(Selected, expected) || Text(presenter) != expected.Display ||
            details.Text != Describe(expected))
            throw new InvalidOperationException("Подпись или карточка выбранного USB-тома не соответствует снимку.");

        var popup = (System.Windows.Controls.Primitives.Popup)volumes.Template.FindName("PART_Popup", volumes);
        Layout((FrameworkElement)popup.Child);
        for (int i = 0; i < volumes.Items.Count; i++)
        {
            var volume = (StorageVolume)volumes.Items[i];
            if (volumes.ItemContainerGenerator.ContainerFromIndex(i) is not ComboBoxItem row)
                throw new InvalidOperationException("Нет строки USB-тома.");
            Layout(row);
            if (!volume.Display.Contains("/dev/" + volume.Name, StringComparison.Ordinal) || Text(row) != volume.Display)
                throw new InvalidOperationException("Подпись строки USB-тома не соответствует снимку.");
        }
    }

    void CheckVolumeSelection(StorageSnapshot first, StorageSnapshot second)
    {
        var named = first.Volumes.Single();
        var mount = named.Mounts.Single();
        var readOnly = named with { Name = "sdb1", Disk = "sdb", Number = "8:17", Uuid = "ABCD-0002",
            Mounts = [mount with { Id = "29", Path = "/mnt/second", Mode = "ro" }] };
        var unnamed = named with { Name = "sdc1", Disk = "sdc", Number = "8:33", Uuid = "ABCD-0003",
            Label = "", Mounts = [] };
        if (named.Display == readOnly.Display || !readOnly.Display.Contains("только чтение") ||
            !unnamed.Display.StartsWith("/dev/sdc1  ·  не смонтирован", StringComparison.Ordinal) ||
            !second.Volumes.Single().Display.Contains("двойное монтирование"))
            throw new InvalidOperationException("Не различаются состояния томов USB.");

        Present(first, [], true);
        CheckVolumeText(named);
        Present(first with { Volumes = [named, readOnly, unnamed] }, [], true);
        CheckVolumeText(named);
        volumes.SelectedIndex = 1;
        CheckVolumeText(readOnly);
        volumes.SelectedIndex = 2;
        CheckVolumeText(unnamed);
        var refreshed = unnamed with { Label = "DATA" };
        Present(first with { Volumes = [readOnly, refreshed, named] }, [], true);
        CheckVolumeText(refreshed);
        Present(second, [], true);
        CheckVolumeText(second.Volumes.Single());
        Present(first with { Volumes = [] }, [], true);
        if (volumes.SelectedIndex != -1 || volumes.Items.Count != 0 || inspect.IsEnabled ||
            details.Text != "Подтверждённый USB-том отсутствует.")
            throw new InvalidOperationException("После отключения USB остались выбор или доступные операции.");
    }

    internal static void CheckOffline(StorageSnapshot first, StorageSnapshot second)
    {
        var window = new StorageCenterWindow(_ => { }, () => { }, () => { }, () => { });
        try
        {
            window.CheckVolumeSelection(first, second);
            var backup = new StorageBackup("Flint", "ПК · FlintBox", "old.fbxa", null, 1024, "Найден");
            window.Present(first, [backup], true);
            var source = window.backups.ItemsSource;
            var row = window.backups.Items[0];
            window.backups.SelectedItem = row;
            window.Present(first, [backup with { Artifact = "new.fbxa", Bytes = 2048 }], true);
            if (!ReferenceEquals(source, window.backups.ItemsSource) || !ReferenceEquals(row, window.backups.SelectedItem) ||
                LiveRows.Selected<BackupRow>(window.backups)?.Backup.Bytes != 2048 || !window.inspect.IsEnabled)
                throw new InvalidOperationException("При обновлении резервирования сброшена строка или выбор тома.");
            window.Present(first, [backup], false);
            if (window.inspect.IsEnabled || window.files.IsEnabled || window.admin.IsEnabled)
                throw new InvalidOperationException("Операции с USB доступны после потери связи.");
            window.Present(second, [], true);
            if (!window.inspect.IsEnabled || window.backups.Items.Count != 0 || !ReferenceEquals(source, window.backups.ItemsSource))
                throw new InvalidOperationException("Состояние окна USB после смены снимка не обновилось.");
        }
        finally { window.Close(); }
    }

    internal void SetBusy(bool value)
    {
        busy = value;
        UpdateButtons();
    }

    void ShowVolume()
    {
        details.Text = Selected is StorageVolume volume ? Describe(volume) : "Подтверждённый USB-том отсутствует.";
        UpdateButtons();
    }

    void UpdateButtons()
    {
        refresh.IsEnabled = !busy;
        files.IsEnabled = available && !busy;
        admin.IsEnabled = available && !busy;
        inspect.IsEnabled = available && !busy && Selected != null;
    }

    internal static string Describe(StorageVolume volume)
    {
        static string Value(string s) => string.IsNullOrWhiteSpace(s) ? "неизвестно" : s;

        var lines = new List<string>
        {
            $"Производитель · {Value(volume.Vendor)}     Модель · {Value(volume.Model)}",
            $"Серийный номер · {Value(volume.Serial)}     UUID · {Value(volume.Uuid)}",
            $"Файловая система · {Value(volume.FileSystem)}     Ёмкость раздела · {StorageMount.Capacity(volume.CapacityKiB)}",
            volume.Temperature is double temp ? $"Температура · {temp:F1} °C" : "Температура · датчик USB не обнаружен",
        };
        if (volume.Mounts.Count == 0) lines.Add("Раздел не смонтирован.");
        foreach (var mount in volume.Mounts)
        {
            string access = mount.Mode switch { "ro" => "Только чтение", "rw" => "Чтение и запись", _ => "Режим неизвестен" };
            lines.Add($"{mount.Path} · {mount.FileSystem} · {access}");
            string percent = mount.PercentUsed is int usage ? $" ({usage} %)" : "";
            lines.Add($"Всего {StorageMount.Capacity(mount.TotalKiB)} · занято {StorageMount.Capacity(mount.UsedKiB)}{percent} · свободно {StorageMount.Capacity(mount.FreeKiB)}");
        }
        return string.Join("\n", lines);
    }

    static TextBlock Label(string text) => new() { Text = text, Margin = new Thickness(4), TextWrapping = TextWrapping.Wrap };
    static TabItem Tab(string label, UIElement contents) => new() { Header = label, Content = new ScrollViewer
    {
        Content = contents, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    }};
    static Button Command(string title, Action run)
    {
        var button = new Button { Content = title, Margin = new Thickness(4) };
        button.Click += (_, _) => run();
        return button;
    }

    static WrapPanel Commands(params UIElement[] commands)
    {
        var panel = new WrapPanel();
        foreach (var command in commands) panel.Children.Add(command);
        return panel;
    }
}
