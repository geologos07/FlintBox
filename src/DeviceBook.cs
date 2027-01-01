// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace FlintBox;

internal sealed class DeviceBook : Window
{
    private readonly Session session;
    private readonly TelemetryJournal journal;
    private readonly bool ownsSession;
    private readonly TextBox search = new() { MinWidth = 210 };
    private readonly ComboBox filter = new() { Width = 165 };
    private readonly ComboBox groups = new() { Width = 180 };
    private readonly DataGrid devices = Table();
    private readonly DataGrid events = Table();
    private readonly DataGrid measurements = Table();
    private readonly DataGrid comparison = Table();
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    private readonly TextBlock title = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock historyStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock comparisonStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox favorite = new() { Content = "Избранное", IsThreeState = true };
    private readonly ComboBox group = new() { IsEditable = true, MinWidth = 150 };
    private readonly ComboBox kind = new() { MinWidth = 145 };
    private readonly TextBox notes = new() { MaxLength = 1000, MinHeight = 48, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox manufacturer = new() { MaxLength = 120, MinWidth = 150 };
    private readonly Button save = new() { Content = "Сохранить локально", Margin = new(0, 5, 0, 4) };
    private readonly ComboBox period = new() { Width = 120, SelectedIndex = 0 };
    private readonly TabControl history = new();
    private CancellationTokenSource? historyRead;
    private DeviceRow[] visible = [];
    private Entry[] selected = [];
    private string?[] comparisonKeys = [];
    private IReadOnlyList<TelemetryJournalPoint> comparisonPoints = [];
    private Observation? lastShownEvent;
    private bool rendering;

    internal static Session Track(Profile profile) => new(profile, persist: true);

    internal DeviceBook(Profile profile, IReadOnlyList<Client> clients, TelemetryJournal journal)
        : this(Track(profile), journal, ownsSession: true)
    {
        Observe(clients);
    }

    internal DeviceBook(Session session, TelemetryJournal journal) : this(session, journal, ownsSession: false)
    {
    }

    private DeviceBook(Session session, TelemetryJournal journal, bool ownsSession)
    {
        this.session = session;
        this.journal = journal;
        this.ownsSession = ownsSession;
        Title = "Справочник устройств";
        Width = 1200;
        Height = 750;
        MinWidth = 840;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Build();
        session.Changed += Refresh;
        Closed += (_, _) =>
        {
            session.Changed -= Refresh;
            historyRead?.Cancel();
            historyRead = null;
            if (ownsSession) session.Dispose();
        };
        Refresh();
    }

    internal void Observe(IReadOnlyList<Client> clients) => session.Observe(clients);
    internal void Gap() => session.Gap();

    private FrameworkElement Build()
    {
        filter.ItemsSource = new[] { "Все устройства", "Избранные", "Подтверждены сейчас", "Нет подтверждения", "Без классификации", "Локальный MAC" };
        filter.SelectedIndex = 0;
        kind.ItemsSource = new[] { "Без типа" }.Concat(ClientKind.All.Select(entry => entry.Label)).ToArray();
        kind.SelectedIndex = 0;
        TextSearch.SetTextPath(groups, nameof(GroupFilter.Label));
        groups.DisplayMemberPath = nameof(GroupFilter.Label);
        search.ToolTip = "Имя, MAC, IP, группа, заметка";
        search.TextChanged += (_, _) => Refresh();
        filter.SelectionChanged += (_, _) => Refresh();
        groups.SelectionChanged += (_, _) => Refresh();
        devices.SelectionMode = DataGridSelectionMode.Extended;
        devices.SelectionChanged += (_, _) => SelectDevices();
        Column(devices, "Устройство", nameof(DeviceRow.Name), 155);
        Column(devices, "Состояние", nameof(DeviceRow.Presence), 155);
        Column(devices, "IP", nameof(DeviceRow.Ip), 115);
        Column(devices, "Точка", nameof(DeviceRow.Point), 115);
        Column(devices, "Группа", nameof(DeviceRow.Group), 105);
        Column(devices, "MAC", nameof(DeviceRow.Mac), 135);

        Column(events, "Время", nameof(EventRow.At), 143);
        Column(events, "Событие", nameof(EventRow.Text), 235);
        Column(events, "IP", nameof(EventRow.Ip), 115);
        Column(events, "Точка", nameof(EventRow.Point), 210);
        Column(measurements, "Время", nameof(MeasureRow.At), 143);
        Column(measurements, "Точка / контекст", nameof(MeasureRow.Point), 155);
        Column(measurements, "RSSI, дБм", nameof(MeasureRow.Rssi), 85);
        Column(measurements, "RX / TX линка, Мбит/с", nameof(MeasureRow.Link), 148);
        Column(measurements, "RX / TX трафика, Мбит/с", nameof(MeasureRow.Traffic), 158);
        Column(measurements, "RX / TX счётчиков, Б", nameof(MeasureRow.Counters), 152);
        Column(comparison, "Устройство", nameof(CompareRow.Name), 130);
        Column(comparison, "Состояние", nameof(CompareRow.Presence), 150);
        Column(comparison, "Точка", nameof(CompareRow.Point), 106);
        Column(comparison, "IP", nameof(CompareRow.Ip), 105);
        Column(comparison, "RSSI, дБм", nameof(CompareRow.Signal), 86);
        Column(comparison, "RX / TX трафика, Мбит/с", nameof(CompareRow.Traffic), 158);

        period.ItemsSource = new[] { "24 часа", "7 дней", "30 дней" };
        period.SelectedIndex = 0;
        period.SelectionChanged += (_, _) => ReadHistory();
        var refresh = new Button { Content = "Обновить", Margin = new(8, 0, 0, 0) };
        refresh.Click += (_, _) => ReadHistory();
        save.Click += (_, _) => SaveSelected();

        var telemetry = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 4, 0, 4) };
        actions.Children.Add(period);
        actions.Children.Add(refresh);
        DockPanel.SetDock(actions, Dock.Top);
        DockPanel.SetDock(historyStatus, Dock.Top);
        telemetry.Children.Add(actions);
        telemetry.Children.Add(historyStatus);
        telemetry.Children.Add(measurements);
        history.Items.Add(new TabItem { Header = "Подключения и IP", Content = events });
        history.Items.Add(new TabItem { Header = "RSSI и трафик", Content = telemetry });
        var comparePane = new DockPanel();
        var refreshComparison = new Button { Content = "Обновить сравнение", HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 4, 0, 4) };
        refreshComparison.Click += (_, _) => ReadHistory();
        DockPanel.SetDock(refreshComparison, Dock.Top);
        DockPanel.SetDock(comparisonStatus, Dock.Top);
        comparePane.Children.Add(refreshComparison);
        comparePane.Children.Add(comparisonStatus);
        comparePane.Children.Add(comparison);
        history.Items.Add(new TabItem { Header = "Сравнение", Content = comparePane });
        history.SelectionChanged += (_, args) =>
        {
            if (ReferenceEquals(args.Source, history)) ReadHistory();
        };

        var root = new DockPanel { Margin = new(12) };
        var toolbar = new WrapPanel { Margin = new(0, 0, 0, 6) };
        toolbar.Children.Add(Field("Поиск", search));
        toolbar.Children.Add(Field("Фильтр", filter));
        toolbar.Children.Add(Field("Группа", groups));
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        DockPanel.SetDock(message, Dock.Bottom);
        root.Children.Add(message);
        var panes = new Grid();
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star), MinWidth = 280 });
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6, GridUnitType.Star), MinWidth = 360 });
        panes.Children.Add(devices);
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        Grid.SetColumn(splitter, 1);
        panes.Children.Add(splitter);
        var card = new DockPanel();
        var editor = new StackPanel { Margin = new(0, 0, 0, 6) };
        editor.Children.Add(title);
        editor.Children.Add(detail);
        var classification = new WrapPanel();
        classification.Children.Add(Field("Группа", group));
        classification.Children.Add(Field("Тип", kind));
        classification.Children.Add(favorite);
        editor.Children.Add(classification);
        editor.Children.Add(Field("Производитель по маркировке устройства", manufacturer));
        var lookup=new Button { Content="Найти по реестру IEEE MA-L…",HorizontalAlignment=HorizontalAlignment.Left,
            ToolTip="Выберите локальный файл oui.csv. Префикс определяет владельца блока адресов. Результат можно сохранить вручную." };
        lookup.Click+=async (_,_)=>{
            if(selected.Length!=1 || IsPrivate(selected[0].Mac))
            {message.Text="Выберите одно устройство с глобальным MAC. Локальный адрес не определяет производителя.";return;}
            var entry=selected[0];
            var dialog=new Microsoft.Win32.OpenFileDialog{Filter="Реестр IEEE MA-L (oui.csv)|*.csv",CheckFileExists=true};
            if(dialog.ShowDialog(this)!=true)return;
            lookup.IsEnabled=false;
            try{
                var textBefore=manufacturer.Text;
                var match=await Task.Run(()=>LookupOrganization(dialog.FileName,entry.Mac));
                if(selected.Length!=1 || selected[0]!=entry || manufacturer.Text!=textBefore)return;
                if(match is null){message.Text="Однозначное совпадение в реестре не найдено.";return;}
                if(MessageBox.Show(this,$"Владелец блока адресов по данным выбранного файла — {match}. Это может быть поставщик сетевого модуля. Подставить в карточку?","Проверка производителя",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes)
                    manufacturer.Text=match;
            }
            catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or Microsoft.VisualBasic.FileIO.MalformedLineException)
            {message.Text="Не удалось прочитать реестр IEEE MA-L. Проверьте формат CSV и локальный путь.";}
            finally{lookup.IsEnabled=true;}
        };
        editor.Children.Add(lookup);
        editor.Children.Add(Field("Локальная заметка", notes));
        editor.Children.Add(save);
        DockPanel.SetDock(editor, Dock.Top);
        card.Children.Add(editor);
        card.Children.Add(history);
        Grid.SetColumn(card, 2);
        panes.Children.Add(card);
        root.Children.Add(panes);
        return root;
    }

    private void Refresh()
    {
        if (rendering) return;
        rendering = true;
        try
        {
            var nextGroups = new[] { new GroupFilter(null, "Все группы"), new GroupFilter("", "Без группы") }
                .Concat(session.Entries.Values.Select(entry => entry.Group).Where(value => value != "")
                    .Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)
                    .Select(value => new GroupFilter(value, value))).ToArray();
            if (groups.ItemsSource is not GroupFilter[] oldGroups || !oldGroups.SequenceEqual(nextGroups))
            {
                var oldSelection = groups.SelectedItem as GroupFilter;
                groups.ItemsSource = nextGroups;
                groups.SelectedItem = nextGroups.FirstOrDefault(value => value == oldSelection) ?? nextGroups[0];
                var previousGroupText = group.Text;
                group.ItemsSource = nextGroups.Skip(1).ToArray();
                group.DisplayMemberPath = nameof(GroupFilter.Label);
                group.Text = previousGroupText;
            }

            var selectedGroup = (groups.SelectedItem as GroupFilter)?.Value;
            var query = search.Text.Trim();
            var next = session.Entries.Values
                .Where(entry => selectedGroup is null || string.Equals(selectedGroup, entry.Group, StringComparison.CurrentCultureIgnoreCase))
                .Where(entry => Matches(entry, filter.SelectedIndex, query))
                .OrderByDescending(entry => entry.Favorite)
                .ThenByDescending(entry => session.Live.ContainsKey(entry.Mac))
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(entry => entry.Mac, StringComparer.Ordinal)
                .Select(Row).ToArray();
            if (!next.SequenceEqual(visible))
            {
                var keep = devices.SelectedItems.Cast<DeviceRow>().Select(row => row.Mac).ToHashSet(StringComparer.Ordinal);
                visible = next;
                devices.ItemsSource = visible;
                foreach (var row in next.Where(row => keep.Contains(row.Mac)))
                    devices.SelectedItems.Add(row);
            }
            message.Text = session.Error ?? (next.Length == 0 ? "Устройства по заданным условиям отсутствуют." : "Ctrl или Shift — выбрать несколько устройств для сравнения и классификации.");
        }
        finally
        {
            rendering = false;
        }
        SelectDevices();
    }

    private void SelectDevices()
    {
        if (rendering) return;
        var entries = devices.SelectedItems.Cast<DeviceRow>().Select(row => session.Entries[row.Mac]).ToArray();
        bool changed = !entries.SequenceEqual(selected);
        selected = entries;
        var first = entries.FirstOrDefault();
        bool single = entries.Length == 1;
        save.IsEnabled = first is not null && session.CanSave;
        group.IsEnabled = kind.IsEnabled = favorite.IsEnabled = first is not null;
        notes.IsEnabled = manufacturer.IsEnabled = single;
        title.Text = single ? first!.Name : first is null ? "Выберите устройство" : $"Выбрано устройств · {entries.Length}";
        detail.Text = single ? Identity(first!) : "";
        if (changed)
        {
            group.Text = Common(entries, entry => entry.Group) ?? "";
            var type = Common(entries, entry => entry.Kind);
            kind.SelectedIndex = type is null ? -1 : 0;
            if (type?.Length > 0) kind.SelectedItem = ClientKind.All.FirstOrDefault(item => item.Id == type)?.Label;
            favorite.IsChecked = Common(entries, entry => entry.Favorite.ToString()) is { } marked
                ? bool.Parse(marked) : null;
            notes.Text = single ? first!.Notes : "";
            manufacturer.Text = single ? first!.Manufacturer : "";
            ReadHistory();
        }
        else if (history.SelectedIndex == 2)
            comparison.ItemsSource = Compare(entries, comparisonKeys, comparisonPoints);
        var lastEvent = single ? first!.History.LastOrDefault() : null;
        if (changed || !ReferenceEquals(lastShownEvent, lastEvent))
        {
            lastShownEvent = lastEvent;
            events.ItemsSource = single ? first!.History.AsEnumerable().Reverse().Select(item => new EventRow(
                FormatTime(item.At), EventText(item.Kind), item.Ip ?? "—",
                item.PreviousPoint is { } old ? $"{old} → {item.Point}" : item.Point ?? "—")).ToArray() : null;
        }
    }

    private void SaveSelected()
    {
        if (selected.Length == 0) return;
        var kindLabel = kind.SelectedItem as string;
        var type = kindLabel is null ? null : ClientKind.All.FirstOrDefault(item => item.Label == kindLabel)?.Id ?? "";
        var groupValue = group.SelectedItem is GroupFilter candidate && candidate.Label == group.Text
            ? candidate.Value ?? "" : group.Text.Trim();
        if (groupValue.Length > 80 || groupValue.Any(char.IsControl) || manufacturer.Text.Any(char.IsControl))
        {
            message.Text = "Название группы до 80 символов. Название группы и производитель должны быть в одну строку.";
            return;
        }

        bool single = selected.Length == 1;
        string? groupChange = groupValue.Length != 0 || single || group.SelectedItem is GroupFilter { Value: "" } ||
            Common(selected, entry => entry.Group) is not null
            ? groupValue : null;
        if (!session.Classify(selected, groupChange, type, favorite.IsChecked,
                single ? notes.Text.Trim() : null, single ? manufacturer.Text.Trim() : null))
            message.Text = session.Error;
    }

    private async void ReadHistory()
    {
        historyRead?.Cancel();
        historyRead = null;
        var entries = selected;
        bool comparing = history.SelectedIndex == 2;
        var status = comparing ? comparisonStatus : historyStatus;
        comparisonKeys = [];
        comparisonPoints = [];
        measurements.ItemsSource = null;
        comparison.ItemsSource = comparing ? Compare(entries, [], []) : null;
        if (history.SelectedIndex == 0) return;
        if (comparing ? entries.Length < 2 : entries.Length != 1)
        {
            status.Text = comparing ? "Выберите несколько устройств для сравнения." : "Выберите одно устройство для просмотра истории.";
            return;
        }

        using var request = new CancellationTokenSource();
        historyRead = request;
        status.Text = "Чтение локального журнала…";
        try
        {
            var keys = entries.Select(entry => journal.ClientKey(entry.Mac)).ToArray();
            var days = comparing ? 1 : period.SelectedIndex switch { 1 => 7, 2 => 30, _ => 1 };
            var since = comparing ? DateTimeOffset.UtcNow - session.Tolerance : DateTimeOffset.UtcNow.AddDays(-days);
            IReadOnlyList<TelemetryJournalPoint> points = keys.All(key => key is null) ? [] :
                await journal.ReadAsync(since, request.Token);
            if (request.IsCancellationRequested) return;
            if (comparing)
            {
                comparisonKeys = keys;
                comparisonPoints = points;
                comparison.ItemsSource = Compare(entries, keys, points);
                status.Text = "В таблице показаны свежие измерения. Для ранее замеченных устройств указаны последние известные IP и точка.";
            }
            else
            {
                var data = Measurements(keys[0], points);
                measurements.ItemsSource = data;
                status.Text = data.Length == 0 ? "За выбранный период измерений нет." :
                    "RX / TX трафика и счётчики доступны при наличии измерений.";
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!request.IsCancellationRequested) status.Text = "Локальный журнал недоступен.";
        }
        finally
        {
            if (ReferenceEquals(historyRead, request)) historyRead = null;
        }
    }

    private CompareRow[] Compare(Entry[] entries, string?[] keys, IReadOnlyList<TelemetryJournalPoint> points)
    {
        IReadOnlyDictionary<string, TelemetryJournalClientPoint> recent = points.LastOrDefault()?.Clients
            .GroupBy(item => item.Key, StringComparer.Ordinal).ToDictionary(items => items.Key, items => items.Last(), StringComparer.Ordinal)
            ?? new Dictionary<string, TelemetryJournalClientPoint>(StringComparer.Ordinal);
        return entries.Select((entry, index) =>
        {
            var row = Row(entry);
            var live = session.Live.GetValueOrDefault(entry.Mac);
            var key = index < keys.Length ? keys[index] : null;
            var point = key is not null && live is not null && points.LastOrDefault() is { } last &&
                last.At >= entry.LastSeen - session.Tolerance && recent.GetValueOrDefault(key) is { } measurement &&
                measurement.AccessPoint == Point(live.AccessPoint) ? measurement : null;
            return new CompareRow(row.Name, row.Presence, row.Point, row.Ip,
                point?.RssiDbm is double rssi ? Number(rssi) : Display(live?.Signal),
                Pair(point?.TrafficRxMbps, point?.TrafficTxMbps));
        }).ToArray();
    }

    private static MeasureRow[] Measurements(string? key, IReadOnlyList<TelemetryJournalPoint> points)
    {
        if (key is null) return [];
        var result = new List<MeasureRow>();
        bool seen = false;
        bool gap = false;
        foreach (var point in points)
        {
            var client = point.Clients.FirstOrDefault(item => item.Key == key);
            if (client is null)
            {
                gap = seen;
                continue;
            }

            if (point.BreakBefore || client.BreakBefore || gap)
                result.Add(new MeasureRow(FormatTime(point.At), "Пропуск наблюдения", "—", "—", "—", "—"));
            result.Add(new MeasureRow(FormatTime(point.At), Display(client.AccessPoint), Number(client.RssiDbm),
                Pair(client.RxMbps, client.TxMbps), Pair(client.TrafficRxMbps, client.TrafficTxMbps),
                $"{client.ReceivedBytes?.ToString("N0") ?? "—"} / {client.SentBytes?.ToString("N0") ?? "—"}"));
            seen = true;
            gap = false;
        }
        if (gap && points.Count != 0)
            result.Add(new MeasureRow(FormatTime(points[^1].At), "Нет новых измерений", "—", "—", "—", "—"));
        return result.AsEnumerable().Reverse().ToArray();
    }

    private bool Matches(Entry entry, int mode, string query)
    {
        bool live = session.Live.ContainsKey(entry.Mac);
        bool show = mode switch
        {
            1 => entry.Favorite,
            2 => live,
            3 => !live,
            4 => entry.Kind == "",
            5 => IsPrivate(entry.Mac),
            _ => true
        };
        return show && (query.Length == 0 || new[] { entry.Name, entry.Mac, entry.LastIp,
            entry.Group, entry.Notes, entry.Manufacturer }.Any(value => value?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true));
    }

    private DeviceRow Row(Entry entry)
    {
        var current = session.Live.GetValueOrDefault(entry.Mac);
        return new DeviceRow((entry.Favorite ? "★ " : "") + entry.Name,
            current is not null ? "Подтверждено" : session.Interrupted ? "Пропуск опроса" : "Нет подтверждения",
            current is null ? Display(entry.LastIp) : Display(current.Ip),
            current is null ? Display(entry.LastPoint) : Display(current.AccessPoint), Display(entry.Group), entry.Mac);
    }

    private string Identity(Entry entry)
    {
        var row = Row(entry);
        var source = session.Live.ContainsKey(entry.Mac) ? "Сейчас" : "Последние данные";
        var mac = IsPrivate(entry.Mac) ? $"{entry.Mac} · локальный MAC, возможно частный" : entry.Mac;
        return $"{mac} · {row.Presence}\n{source} · IP {row.Ip} · точка {row.Point} · {FormatTime(entry.LastSeen)}";
    }

    private static FrameworkElement Field(string label, FrameworkElement control)
    {
        var labelControl = new Label { Content = label, Target = control, Padding = new(0, 0, 0, 2) };
        var stack = new StackPanel { Margin = new(0, 2, 8, 3) };
        stack.Children.Add(labelControl);
        stack.Children.Add(control);
        return stack;
    }

    private static DataGrid Table() => new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, SelectionUnit = DataGridSelectionUnit.FullRow,
        HeadersVisibility = DataGridHeadersVisibility.Column, EnableRowVirtualization = true,
        EnableColumnVirtualization = true, ClipboardCopyMode = DataGridClipboardCopyMode.None,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private static void Column(DataGrid target, string header, string path, double width) =>
        target.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = new DataGridLength(width) });

    private static string? Common(Entry[] entries, Func<Entry, string> select) =>
        entries.Select(select).Distinct(StringComparer.Ordinal).Take(2).ToArray() is [var value] ? value : null;

    private static string FormatTime(DateTimeOffset at) => at.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture);
    private static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
    private static string Number(double? value) => value is double number && double.IsFinite(number) ? number.ToString("0.#") : "—";
    private static string Pair(double? rx, double? tx) => $"{Number(rx)} / {Number(tx)}";
    private static string EventText(EventKind kind) => kind switch
    {
        EventKind.First => "Первое подтверждение",
        EventKind.Seen => "Подтверждено снова",
        EventKind.AfterGap => "Подтверждено после пропуска",
        EventKind.Unconfirmed => "Подключение не подтверждено",
        EventKind.Gap => "Пропуск опроса",
        EventKind.Ip => "Изменился наблюдаемый IP",
        EventKind.Roam => "Подтверждена смена точки",
        _ => "—"
    };

    private static string? Mac(string value)
    {
        var octets = value.Replace('-', ':').Split(':');
        if (octets.Length != 6 || octets.Any(octet => octet.Length != 2 || !octet.All(Uri.IsHexDigit))) return null;
        int first = Convert.ToInt32(octets[0], 16);
        return (first & 1) != 0 || octets.All(octet => octet == "00") ? null : string.Join(":", octets).ToUpperInvariant();
    }

    private static string? LookupOrganization(string path,string mac)
    {
        if(IsPrivate(mac))return null;
        using var stream=File.OpenRead(AdminBackup.SafeDestination(path));
        if(stream.Length>32*1024*1024)throw new InvalidDataException();
        using var input=new StreamReader(stream,new System.Text.UTF8Encoding(false,true));
        return FindOrganization(input,mac);
    }
    private static string? FindOrganization(TextReader input,string mac)
    {
        if(IsPrivate(mac))return null;
        string prefix=mac.Replace(":","")[..6];
        using var parser=new Microsoft.VisualBasic.FileIO.TextFieldParser(input);
        parser.SetDelimiters(",");
        if(parser.ReadFields() is not ["Registry","Assignment","Organization Name",..])throw new InvalidDataException();
        string? found=null;
        while(!parser.EndOfData)
        {
            if(parser.ReadFields() is not ["MA-L",var key,var org,..] || !string.Equals(key,prefix,StringComparison.OrdinalIgnoreCase))continue;
            if(org.Length is <1 or >80 || org.Any(char.IsControl) || (found!=null&&found!=org))return null;
            found=org;
        }
        return found;
    }

    private static bool IsPrivate(string mac) => (Convert.ToInt32(mac[..2], 16) & 2) != 0;
    private static string? Point(string value) => value is "" or "—" or "Не определена" ? null : value;

    private sealed record GroupFilter(string? Value, string Label);
    public sealed record DeviceRow(string Name, string Presence, string Ip, string Point, string Group, string Mac);
    public sealed record EventRow(string At, string Text, string Ip, string Point);
    public sealed record MeasureRow(string At, string Point, string Rssi, string Link, string Traffic, string Counters);
    public sealed record CompareRow(string Name, string Presence, string Point, string Ip, string Signal, string Traffic);

    internal enum EventKind { First, Seen, AfterGap, Unconfirmed, Gap, Ip, Roam }
    internal sealed record Observation(DateTimeOffset At, EventKind Kind, string? Ip, string? Point, string? PreviousPoint = null);
    internal sealed record Entry(string Mac)
    {
        public string Name { get; set; } = "Неизвестное устройство";
        public string? LastIp { get; set; }
        public string? LastPoint { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public string Group { get; set; } = "";
        public string Kind { get; set; } = "";
        public bool Favorite { get; set; }
        public string Notes { get; set; } = "";
        public string Manufacturer { get; set; } = "";
        public List<Observation> History { get; init; } = [];
    }

    internal sealed class Session : IDisposable
    {
        private const int FileLimit = 32 * 1024 * 1024;
        private readonly string? path;
        private readonly byte[]? entropy;
        private readonly FileStream? storageLock;
        private bool disposed;
        private bool dirty;
        private DateTimeOffset previousAt;
        private DateTimeOffset lastSaved;
        internal readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
        internal Dictionary<string, Client> Live { get; private set; } = new(StringComparer.Ordinal);
        internal bool Interrupted { get; private set; } = true;
        internal string? Error { get; private set; }
        internal bool CanSave => !disposed && (path is null ? Error is null : storageLock is not null);
        internal TimeSpan Tolerance { get; }
        internal event Action? Changed;

        internal Session(Profile profile, bool persist)
        {
            Tolerance = TimeSpan.FromSeconds(Math.Max(15, profile.Seconds * 2 + 2));
            if (!persist) return;
            try
            {
                string edition = typeof(DeviceBook).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                    .InformationalVersion.Contains("-public", StringComparison.OrdinalIgnoreCase) == true ? "public" : "working";
                var identity = JsonSerializer.SerializeToUtf8Bytes(new[] { "FlintBox.DeviceBook.v2", WorkspaceScope.For(profile,edition) });
                entropy = SHA256.HashData(identity);
                var directory = Path.Combine(Profiles.DirectoryPath, "Devices", edition);
                for (DirectoryInfo? ancestor = new(directory); ancestor is not null; ancestor = ancestor.Parent)
                    if (ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException();
                Directory.CreateDirectory(directory);
                path = Path.Combine(directory, $"{Convert.ToHexString(entropy)}.dpapi");
                RejectReparse(path);
                RejectReparse(path + ".lock");
                var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    ReadState();
                    storageLock = lease;
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }
            catch (Exception error) when (StorageFailure(error))
            {
                Error = "Справочник на локальном диске недоступен. Изменения хранятся только в текущем сеансе.";
            }
        }

        internal void Observe(IReadOnlyList<Client> clients) => ObserveAt(clients, DateTimeOffset.UtcNow);

        internal void ObserveAt(IReadOnlyList<Client> clients, DateTimeOffset at)
        {
            if (disposed) return;
            if (previousAt != default && (at < previousAt || at - previousAt > Tolerance))
                GapAt(at, notify: false);

            var current = new Dictionary<string, Client>(StringComparer.Ordinal);
            foreach (var client in clients)
            {
                if (client.Status is not ("Подключён по Wi-Fi" or "В сети") || Mac(client.Mac) is not { } address)
                    continue;
                if (!current.TryGetValue(address, out var existing) || Point(existing.AccessPoint) is null && Point(client.AccessPoint) is not null)
                    current[address] = client with { Mac = address };
            }

            foreach (var (address, client) in current)
            {
                string? ip = IPAddress.TryParse(client.Ip, out var addressValue) ? addressValue.ToString() : null;
                string? point = Point(client.AccessPoint);
                bool introduced = !Entries.TryGetValue(address, out var existing);
                var entry = existing ?? new Entry(address);
                if (introduced) Entries.Add(address, entry);
                if (introduced || !Live.ContainsKey(address))
                    Add(entry, at, introduced ? EventKind.First : Interrupted ? EventKind.AfterGap : EventKind.Seen, ip, point);
                if (ip is not null && entry.LastIp is { } oldIp && ip != oldIp)
                    Add(entry, at, EventKind.Ip, ip, point);
                if (point is not null && Live.TryGetValue(address, out var old) && Point(old.AccessPoint) is { } oldPoint && oldPoint != point)
                    Add(entry, at, EventKind.Roam, ip, point, oldPoint);
                if (!string.IsNullOrWhiteSpace(client.Name) && client.Name != "—" && entry.Name != client.Name)
                {
                    entry.Name = client.Name;
                    dirty = true;
                }
                if (entry.LastIp != (ip ?? entry.LastIp) || entry.LastPoint != (point ?? entry.LastPoint))
                    dirty = true;
                entry.LastIp = ip ?? entry.LastIp;
                entry.LastPoint = point ?? entry.LastPoint;
                entry.LastSeen = at;
            }

            foreach (var missing in Live.Keys.Except(current.Keys, StringComparer.Ordinal))
                Add(Entries[missing], at, EventKind.Unconfirmed, null, null);

            Live = current;
            Interrupted = false;
            previousAt = at;
            if (dirty || Live.Count != 0 && at - lastSaved >= TimeSpan.FromMinutes(1))
                Persist(at);
            Changed?.Invoke();
        }

        internal void Gap() => GapAt(DateTimeOffset.UtcNow, notify: true);

        internal void GapAt(DateTimeOffset at, bool notify)
        {
            if (disposed || Interrupted) return;
            foreach (var address in Live.Keys)
                Add(Entries[address], at, EventKind.Gap, null, null);
            Live.Clear();
            Interrupted = true;
            previousAt = default;
            if (notify)
            {
                if (dirty) Persist(at);
                Changed?.Invoke();
            }
        }

        internal bool Classify(Entry[] selected, string? group, string? kind, bool? favorite, string? notes, string? manufacturer)
        {
            if (!CanSave) return false;
            var prior = selected.Select(entry => (entry, entry.Group, entry.Kind, entry.Favorite, entry.Notes, entry.Manufacturer)).ToArray();
            foreach (var entry in selected)
            {
                entry.Group = group ?? entry.Group;
                entry.Kind = kind ?? entry.Kind;
                entry.Favorite = favorite ?? entry.Favorite;
                entry.Notes = notes ?? entry.Notes;
                entry.Manufacturer = manufacturer ?? entry.Manufacturer;
            }
            if (!Persist(DateTimeOffset.UtcNow))
            {
                foreach (var (entry, oldGroup, oldKind, oldFavorite, oldNotes, oldManufacturer) in prior)
                    (entry.Group, entry.Kind, entry.Favorite, entry.Notes, entry.Manufacturer) =
                        (oldGroup, oldKind, oldFavorite, oldNotes, oldManufacturer);
                return false;
            }

            Changed?.Invoke();
            return true;
        }

        private void Add(Entry entry, DateTimeOffset at, EventKind kind, string? ip, string? point, string? previous = null)
        {
            entry.History.Add(new Observation(at, kind, ip, point, previous));
            int excess = entry.History.Count - 500;
            if (excess > 0) entry.History.RemoveRange(0, excess);
            entry.History.RemoveAll(item => item.At < at.AddDays(-30));
            dirty = true;
        }

        private void ReadState()
        {
            byte[] encrypted;
            try
            {
                using var input = File.OpenRead(path!);
                if (input.Length > FileLimit) throw new InvalidDataException();
                encrypted = new byte[(int)input.Length];
                input.ReadExactly(encrypted);
            }
            catch (FileNotFoundException)
            {
                return;
            }

            byte[] plain = PasswordProtection.Transform(encrypted, entropy!, protect: false);
            try
            {
                var entries = JsonSerializer.Deserialize<List<Entry>>(plain) ?? throw new InvalidDataException();
                if (entries.Any(entry => entry is null || entry.Mac is null || Mac(entry.Mac) != entry.Mac ||
                        entry.Name is null || entry.Group is null || entry.Kind is null || entry.Notes is null ||
                        entry.Manufacturer is null || entry.History is null || entry.History.Any(item => item is null)) ||
                    entries.Select(entry => entry.Mac).Distinct(StringComparer.Ordinal).Count() != entries.Count)
                    throw new InvalidDataException();
                foreach (var entry in entries) Entries.Add(entry.Mac, entry);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        private bool Persist(DateTimeOffset at)
        {
            if (!CanSave) return false;
            if (path is null)
            {
                dirty = false;
                lastSaved = at;
                return true;
            }

            string pending = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                foreach (var entry in Entries.Values)
                    entry.History.RemoveAll(item => item.At < at.AddDays(-30));
                byte[] plain = JsonSerializer.SerializeToUtf8Bytes(Entries.Values);
                try
                {
                    byte[] encrypted = PasswordProtection.Transform(plain, entropy!, protect: true);
                    if (encrypted.Length > FileLimit) throw new InvalidDataException();
                    using var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    stream.Write(encrypted);
                    stream.Flush(flushToDisk: true);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
                File.Move(pending, path, overwrite: true);
                dirty = false;
                lastSaved = at;
                Error = null;
                return true;
            }
            catch (Exception error) when (StorageFailure(error))
            {
                Error = "Не удалось сохранить справочник на локальном диске. Изменения истории доступны в текущем сеансе.";
                try { File.Delete(pending); }
                catch (Exception cleanupError) when (StorageFailure(cleanupError)) { }
                return false;
            }
        }

        private static bool StorageFailure(Exception error) =>
            error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or CryptographicException;

        private static void RejectReparse(string file)
        {
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException();
            }
            catch (FileNotFoundException)
            {
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            if (Live.Count != 0 || dirty) Persist(DateTimeOffset.UtcNow);
            disposed = true;
            storageLock?.Dispose();
        }
    }

    internal static void CheckOffline()
    {
        const string privateMac = "02:00:00:00:00:66";
        const string publicMac = "00:00:00:00:00:66";
        const string example="Registry,Assignment,Organization Name,Organization Address\nMA-L,000000,\"Vendor, Inc.\",\n";
        Require(FindOrganization(new StringReader(example),publicMac)=="Vendor, Inc." &&
            FindOrganization(new StringReader(example),privateMac)==null &&
            FindOrganization(new StringReader(example+"MA-L,000000,Other,\n"),publicMac)==null,"Реестр и частный MAC");
        using var session = new Session(Profile.Default, persist: false);
        var now = DateTimeOffset.UtcNow;
        var station = new Client("—", "192.0.2.3", privateMac.ToLowerInvariant(), "Подключён по Wi-Fi",
            "5 ГГц", "-60", "Wi-Fi 6", 36, 5180, 80, 540, 540, false, "Flint 2");
        var lease = station with { Mac = publicMac, Status = "Только DHCP" };
        session.ObserveAt([station, station, lease], now);
        Require(session.Entries.Count == 1 && session.Live.Count == 1 && IsPrivate(privateMac) && !IsPrivate(publicMac) &&
            session.Entries[privateMac].Name == "Неизвестное устройство", "Подтверждённое обнаружение и локальный MAC");

        var entry = session.Entries[privateMac];
        session.ObserveAt([station with { Ip = "192.0.2.4", AccessPoint = "MikroTik AP" }], now.AddSeconds(5));
        Require(session.Entries.Count == 1 && entry.LastIp == "192.0.2.4" && entry.LastPoint == "MikroTik AP" &&
            entry.History.Select(item => item.Kind).SequenceEqual([EventKind.First, EventKind.Ip, EventKind.Roam]), "IP и перемещение");

        session.GapAt(now.AddSeconds(6), notify: true);
        session.GapAt(now.AddSeconds(7), notify: true);
        session.ObserveAt([station], now.AddSeconds(10));
        Require(entry.History.Count(item => item.Kind == EventKind.Gap) == 1 &&
            entry.History.Count(item => item.Kind == EventKind.Roam) == 1 &&
            entry.History.Any(item => item.Kind == EventKind.AfterGap), "Разрыв без ложного перемещения");

        session.ObserveAt([station with { Status = "Только DHCP" }], now.AddSeconds(13));
        Require(session.Live.Count == 0 && session.Entries.Count == 1 && entry.History[^1].Kind == EventKind.Unconfirmed,
            "Аренда не поддерживает статус подключения");
        session.ObserveAt([station], now.AddSeconds(14));
        session.ObserveAt([station with { AccessPoint = "MikroTik AP" }], now.AddSeconds(50));
        Require(entry.History[^1].Kind == EventKind.AfterGap && entry.History.Count(item => item.Kind == EventKind.Roam) == 1,
            "Разрыв по времени между снимками");

        var second = station with { Mac = publicMac, Status = "В сети", Name = "ПК" };
        session.ObserveAt([station, second], now.AddSeconds(55));
        Require(session.Classify(session.Entries.Values.ToArray(), "Дом", "computer", true, null, null) &&
            session.Entries.Values.All(item => item.Group == "Дом" && item.Kind == "computer" && item.Favorite),
            "Массовая классификация");
        Require(session.Classify([entry], null, null, null, "Наблюдение", "Производитель") &&
            entry.Notes == "Наблюдение" && entry.Manufacturer == "Производитель" && session.Entries[publicMac].Notes == "",
            "Локальные поля одной карточки");
        var roundTrip = JsonSerializer.Deserialize<Entry[]>(JsonSerializer.SerializeToUtf8Bytes(session.Entries.Values));
        Require(roundTrip is { Length: 2 } && roundTrip.Any(item => item.Mac == privateMac &&
            item.Favorite && item.Group == "Дом" && item.Notes == "Наблюдение" && item.History.Any(observation => observation.Kind == EventKind.Roam)),
            "Формат постоянного справочника");

        static void Require(bool condition, string rule)
        {
            if (!condition) throw new InvalidOperationException($"Справочник устройств · {rule}");
        }
    }
}
