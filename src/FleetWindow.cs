// SPDX-License-Identifier: MPL-2.0
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace FlintBox;

public partial class MainWindow
{
    private FleetDashboard? fleetDashboard;

    private void FleetWindow()
    {
        if (fleetDashboard is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new FleetDashboard(JournalEdition) { Owner = this };
        fleetDashboard = window;
        window.Closed += (_, _) => fleetDashboard = null;
        window.Show();
    }
}

internal sealed class FleetDashboard : Window
{
    private const int ParallelLimit = 4;
    private const int PointLimit = 3;
    private const int PreferenceLimit = 512;
    private const int EventLimit = 100;
    private const string Idle = "Остановлен";
    private const string Connecting = "Подключение";
    private const string Online = "На связи";
    private const string Retrying = "Нет ответа · повтор";
    private const string Manual = "Проверьте вход";
    private const string Blocked = "Нужен сохранённый ключ или способ входа";
    private const string None = "—";

    private readonly ObservableCollection<Station> stations = [];
    private readonly ObservableCollection<FleetEvent> events = [];
    private readonly DataGrid summary = Grid();
    private readonly TreeView topology = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6) };
    private readonly TextBox group = new() { Width = 140, MaxLength = 48, Margin = new(5, 0, 0, 0) };
    private readonly Button start = ActionButton("Начать опрос");
    private readonly Button stop = ActionButton("Остановить");
    private readonly Button details = ActionButton("Открыть показатели");
    private readonly Button assignGroup = ActionButton("Задать группу");
    private readonly Button assignPoints = ActionButton("Точки доступа…");
    private Dictionary<string, Preference> preferences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AccessPointProfile> availablePoints = new(StringComparer.Ordinal);
    private readonly string edition;
    private bool closed;

    internal FleetDashboard(string edition)
    {
        this.edition = edition;
        Title = "Несколько роутеров";
        Width = 1120;
        Height = 670;
        MinWidth = 740;
        MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Build();
        Closed += (_, _) =>
        {
            closed = true;
            foreach (var station in stations) station.Run?.Cancel();
        };
        try
        {
            var saved = Profiles.Load().Items.Select(profile => profile.ForStorage()).ToArray();
            preferences = LoadPreferences();
            foreach (var point in saved.Select(profile => profile.AccessPoint).OfType<AccessPointProfile>())
                if (CanStart(point.Connection)) availablePoints.TryAdd(WorkspaceScope.For(point.Connection, edition), point);
            foreach (var profile in saved)
            {
                string scope = WorkspaceScope.For(profile, edition);
                var station = new Station(profile, scope);
                if (preferences.TryGetValue(scope, out var preference)) station.Group = preference.Group;
                ConfigurePoints(station);
                stations.Add(station);
            }
            status.Text = stations.Count == 0 ? "Сохраните профиль в разделе «Подключение»." :
                "Выберите сохранённый профиль и начните опрос. Одновременно можно опрашивать до четырёх профилей.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status.Text = "Не удалось загрузить сохранённые профили.";
        }
        UpdateSelection();
    }

    private FrameworkElement Build()
    {
        var root = new DockPanel { Margin = new(12) };
        DockPanel.SetDock(status, Dock.Top);
        root.Children.Add(status);
        var controls = new WrapPanel { Margin = new(0, 0, 0, 8) };
        controls.Children.Add(start);
        controls.Children.Add(stop);
        controls.Children.Add(details);
        controls.Children.Add(new TextBlock { Text = "Группа в этом окне", VerticalAlignment = VerticalAlignment.Center });
        controls.Children.Add(group);
        controls.Children.Add(assignGroup);
        controls.Children.Add(assignPoints);
        DockPanel.SetDock(controls, Dock.Top);
        root.Children.Add(controls);

        start.Click += async (_, _) =>
        {
            if (summary.SelectedItem is Station station)
                await Start(station);
        };
        stop.Click += (_, _) =>
        {
            if (summary.SelectedItem is Station station) Stop(station);
        };
        details.Click += (_, _) =>
        {
            if (summary.SelectedItem is Station station) ShowDetails(station);
        };
        assignGroup.Click += (_, _) =>
        {
            if (summary.SelectedItem is not Station station) return;
            var previous = preferences.GetValueOrDefault(station.Scope);
            SaveSelection(station, new(group.Text.Trim(), previous?.Points ?? []));
        };
        assignPoints.Click += (_, _) =>
        {
            if (summary.SelectedItem is Station station) ShowPoints(station);
        };
        summary.SelectionChanged += (_, _) =>
        {
            group.Text = (summary.SelectedItem as Station)?.Group ?? "";
            UpdateSelection();
        };
        summary.ItemsSource = stations;
        Column(summary, "Группа", nameof(Station.Group), 125);
        Column(summary, "Профиль", nameof(Station.Name), 155);
        Column(summary, "Адрес SSH", nameof(Station.Endpoint), 135);
        Column(summary, "Роутер", nameof(Station.RouterState), 195);
        Column(summary, "Интервал, с", nameof(Station.RouterInterval), 90);
        Column(summary, "CPU", nameof(Station.Cpu), 75);
        Column(summary, "RAM", nameof(Station.Memory), 75);
        Column(summary, "Точка доступа", nameof(Station.PointState), 195);
        Column(summary, "Клиенты Wi-Fi", nameof(Station.Clients), 105);
        Column(summary, "Обновление", nameof(Station.Updated), 100);

        var journal = Grid();
        journal.ItemsSource = events;
        Column(journal, "Время", nameof(FleetEvent.Time), 100);
        Column(journal, "Профиль", nameof(FleetEvent.Name), 175);
        Column(journal, "Источник", nameof(FleetEvent.Source), 125);
        Column(journal, "Событие", nameof(FleetEvent.State), 280);
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Сводка", Content = summary });
        var view = new DockPanel();
        var note = new TextBlock
        {
            Text = "Расположение точек задано в профилях. Интерфейсы и клиенты показаны по последнему успешному опросу их источника.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new(4, 4, 4, 8)
        };
        DockPanel.SetDock(note, Dock.Top);
        view.Children.Add(note);
        view.Children.Add(topology);
        tabs.Items.Add(new TabItem { Header = "Карта", Content = view });
        tabs.Items.Add(new TabItem { Header = "События", Content = journal });
        root.Children.Add(tabs);
        stations.CollectionChanged += (_, _) => RenderTopology();
        return root;
    }

    private void UpdateSelection()
    {
        var selected = summary.SelectedItem as Station;
        bool free = stations.Count(station => station.Run is not null) < ParallelLimit;
        start.IsEnabled = selected is { Run: null } && CanStart(selected.Connection) && free;
        stop.IsEnabled = selected is { Run.IsCancellationRequested: false };
        details.IsEnabled = assignGroup.IsEnabled = group.IsEnabled = selected is not null;
        assignPoints.IsEnabled = selected is { Run: null } && availablePoints.Count > 0;
    }

    private static string PreferencePath => Path.Combine(Profiles.DirectoryPath, "fleet-view.json");

    private Dictionary<string, Preference> LoadPreferences()
    {
        try
        {
            if (!File.Exists(PreferencePath)) return new(StringComparer.Ordinal);
            using var stream = File.OpenRead(PreferencePath);
            if (stream.Length is <= 0 or > 512 * 1024) throw new InvalidDataException();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return ParsePreferences(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static readonly JsonSerializerOptions PreferenceJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private static Dictionary<string, Preference> ParsePreferences(byte[] bytes)
    {
        var result = JsonSerializer.Deserialize<Dictionary<string, Preference>>(bytes, PreferenceJson);
        if (result is null || result.Count > PreferenceLimit || result.Any(pair => !ScopeId(pair.Key) || !Valid(pair.Value)))
            throw new InvalidDataException();
        return result;
    }

    private static bool ScopeId(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    private static bool Valid(Preference? value) => value is { Group: { Length: <= 48 }, Points: { Length: < PointLimit } } &&
        !value.Group.Any(char.IsControl) && value.Points.All(id => id is not null && ScopeId(id)) &&
        value.Points.Distinct(StringComparer.Ordinal).Count() == value.Points.Length;

    private void SaveSelection(Station station, Preference value)
    {
        if (!Valid(value))
        {
            status.Text = "Проверьте название группы и выберите до двух дополнительных точек.";
            return;
        }
        var next = new Dictionary<string, Preference>(preferences, StringComparer.Ordinal);
        if (value.Group.Length == 0 && value.Points.Length == 0) next.Remove(station.Scope);
        else next[station.Scope] = value;
        if (next.Count > PreferenceLimit)
        {
            status.Text = "Хранилище групп заполнено.";
            return;
        }
        try
        {
            string path = PreferencePath;
            string root = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(root);
            string pending = Path.Combine(root, $"{Guid.NewGuid():N}.fleet.tmp");
            try
            {
                using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, next, PreferenceJson);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(pending, path, overwrite: true);
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status.Text = "Не удалось сохранить группы и привязки точек на ПК.";
            return;
        }
        preferences = next;
        foreach (var row in stations.Where(row => row.Scope == station.Scope))
        {
            row.Group = value.Group;
            if (row.Run is null && row.Points.Skip(row.Connection.AccessPoint is null ? 0 : 1)
                .Select(point => WorkspaceScope.For(point.Profile.Connection, edition))
                .SequenceEqual(value.Points) == false)
                ConfigurePoints(row);
            row.Refresh();
        }
        status.Text = "Группа и привязки точек сохранены на ПК.";
        RenderTopology();
    }

    private void ConfigurePoints(Station station)
    {
        var primary = station.Connection.AccessPoint;
        var entries = new List<Point>();
        if (primary is not null) entries.Add(new(primary));
        var extra = preferences.GetValueOrDefault(station.Scope)?.Points ?? [];
        foreach (string id in extra)
        {
            if (!availablePoints.TryGetValue(id, out var point)) continue;
            if (entries.All(item => SshTrust.DisplayEndpoint(item.Profile.Connection) != SshTrust.DisplayEndpoint(point.Connection)))
                entries.Add(new(point));
        }
        station.Points = entries.ToArray();
    }

    private void ShowPoints(Station station)
    {
        var selected = preferences.GetValueOrDefault(station.Scope) ?? new("", []);
        var primary = station.Connection.AccessPoint;
        var choices = availablePoints.Where(item => primary is null ||
            SshTrust.DisplayEndpoint(item.Value.Connection) != SshTrust.DisplayEndpoint(primary.Connection))
            .OrderBy(item => item.Value.Connection.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(item => (Id: item.Key, Check: new CheckBox
            {
                Content = $"{item.Value.Connection.Name} ({SshTrust.DisplayEndpoint(item.Value.Connection)})",
                IsChecked = selected.Points.Contains(item.Key), Margin = new(0, 3, 0, 3)
            })).ToArray();
        var panel = new StackPanel { Margin = new(12) };
        panel.Children.Add(new TextBlock { Text = "Выберите до двух дополнительных точек из сохранённых профилей с подтверждённым ключом.",
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) });
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(feedback);
        foreach (var choice in choices) panel.Children.Add(choice.Check);
        var window = new Window
        {
            Owner = this, Title = "Дополнительные точки доступа", Width = 480, Height = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = panel }
        };
        var apply = ActionButton("Сохранить");
        apply.Click += (_, _) =>
        {
            var ids = choices.Where(item => item.Check.IsChecked == true).Select(item => item.Id).ToArray();
            if (ids.Length >= PointLimit) { feedback.Text = "Выберите не более двух дополнительных точек."; return; }
            if (station.Run is not null) return;
            SaveSelection(station, selected with { Points = ids });
            window.Close();
        };
        panel.Children.Add(apply);
        window.ShowDialog();
    }

    private async Task Start(Station station)
    {
        if (closed || station.Run is not null || !CanStart(station.Connection) ||
            stations.Count(row => row.Run is not null) >= ParallelLimit) return;

        using var run = new CancellationTokenSource();
        station.Run = run;
        var token = run.Token;
        UpdateSelection();
        ApplyRouter(station, new(Connecting, null));
        foreach (var point in station.Points.Where(point => CanStart(point.Profile.Connection)))
            ApplyPoint(station, point, new(Connecting, null));
        try
        {
            var router = Task.Run(() => MonitorRouter(station.Connection, token,
                result => Publish(station, run, () => ApplyRouter(station, result))));
            var points = station.Points.Where(point => CanStart(point.Profile.Connection))
                .Select(point => Task.Run(() => Poll(point.Profile.Connection.Seconds,
                    ct => DeviceOperations.ReadAccessPoint(point.Profile, Password(point.Profile.Connection), ct),
                    result => Publish(station, run, () => ApplyPoint(station, point, result)), token)));
            await Task.WhenAll(points.Prepend(router));
        }
        finally
        {
            station.Run = null;
            if (!closed) UpdateSelection();
        }
    }

    private void Stop(Station station)
    {
        station.Run?.Cancel();
        ApplyRouter(station, new(Idle, null));
        foreach (var point in station.Points.Where(point => CanStart(point.Profile.Connection)))
            ApplyPoint(station, point, new(Idle, null));
        UpdateSelection();
    }

    private void Publish(Station station, CancellationTokenSource generation, Action update)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.Invoke(() =>
        {
            if (!closed && ReferenceEquals(station.Run, generation) && !generation.IsCancellationRequested)
                update();
        }, DispatcherPriority.Background, generation.Token);
    }

    private void ApplyRouter(Station station, Observation<Reading> result)
    {
        bool changed = station.RouterState != result.State;
        if (changed)
            AddEvent(station, "Роутер", result.State);
        station.Router = result;
        station.Refresh();
        RenderTopology();
    }

    private void ApplyPoint(Station station, Point point, Observation<IReadOnlyList<Client>> result)
    {
        bool changed = point.Value.State != result.State;
        if (changed)
            AddEvent(station, point.Profile.Connection.Name, result.State);
        point.Value = result;
        station.Refresh();
        RenderTopology();
    }

    private void AddEvent(Station station, string source, string state)
    {
        events.Insert(0, new(DateTime.Now.ToString("HH:mm:ss"), station.Name, source, state));
        if (events.Count > EventLimit) events.RemoveAt(EventLimit);
    }

    private void RenderTopology()
    {
        var next = new List<TreeViewItem>();
        foreach (var partition in stations.GroupBy(row => row.Group, StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(item => item.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var branch = TreeNode(partition.Key, partition.Key.Length == 0 ? "Без группы" : partition.Key, true);
            foreach (var row in partition)
            {
                var endpoint = TreeNode(row, $"{row.Name} ({row.Endpoint}) · {row.RouterState}", true);
                if (row.Router.Value?.Snapshot is { } snapshot)
                {
                    var interfaces = TreeNode("interfaces", "Активные интерфейсы");
                    foreach (var link in snapshot.Interfaces.Where(link => link.Status == "up").Take(32))
                        interfaces.Items.Add(TreeNode(link.Name, link.Name));
                    if (interfaces.Items.Count > 0) endpoint.Items.Add(interfaces);
                    AppendClients(endpoint, snapshot.Clients.Where(client => client.AccessPoint == "Flint 2"));
                }
                foreach (var point in row.Points)
                {
                    var ap = point.Profile.Connection;
                    var source = TreeNode(SshTrust.DisplayEndpoint(ap), $"{ap.Name} ({SshTrust.DisplayEndpoint(ap)}) · {point.Value.State}");
                    if (point.Value.Value is { } clients) AppendClients(source, clients);
                    endpoint.Items.Add(source);
                }
                branch.Items.Add(endpoint);
            }
            next.Add(branch);
        }
        SyncTree(topology, next);
    }

    private static void AppendClients(TreeViewItem parent, IEnumerable<Client> clients)
    {
        var observed = clients.Where(client => client.AccessPoint != "Не определена")
            .DistinctBy(client => client.Mac).Take(65).ToArray();
        if (observed.Length == 0) return;
        var branch = TreeNode("clients", "Наблюдаемые клиенты Wi-Fi");
        foreach (var client in observed.Take(64))
            branch.Items.Add(TreeNode(client.Mac, client.Name == None ? client.Mac : $"{client.Name} · {client.Mac}"));
        if (observed.Length > 64) branch.Items.Add(TreeNode("", "Показаны первые 64 клиента"));
        parent.Items.Add(branch);
    }

    private static TreeViewItem TreeNode(object id, object header, bool expanded = false) =>
        new() { Tag = id, Header = header, IsExpanded = expanded };

    private static void SyncTree(ItemsControl parent, IEnumerable<TreeViewItem> incoming)
    {
        var current = parent.Items.Cast<TreeViewItem>().ToDictionary(node => node.Tag);
        int index = 0;
        foreach (var source in incoming)
        {
            if (!current.TryGetValue(source.Tag, out var item))
            {
                item = TreeNode(source.Tag, source.Header, source.IsExpanded);
                parent.Items.Insert(index, item);
            }
            else
            {
                if (!Equals(item.Header, source.Header)) item.Header = source.Header;
                if (!ReferenceEquals(parent.Items[index], item))
                {
                    parent.Items.Remove(item);
                    parent.Items.Insert(index, item);
                }
            }
            SyncTree(item, source.Items.Cast<TreeViewItem>());
            index++;
        }
        while (parent.Items.Count > index) parent.Items.RemoveAt(parent.Items.Count - 1);
    }

    private void ShowDetails(Station station)
    {
        if (station.Details is { } existing)
        {
            existing.Activate();
            return;
        }

        var panel = new StackPanel { Margin = new(14), DataContext = station };
        foreach (var (name, property) in new (string, string)[]
        {
            ("Адрес SSH", nameof(Station.Endpoint)),
            ("Роутер", nameof(Station.RouterState)),
            ("Интервал роутера, с", nameof(Station.RouterInterval)),
            ("Устройство", nameof(Station.Model)),
            ("CPU", nameof(Station.Cpu)),
            ("RAM", nameof(Station.Memory)),
            ("Точка доступа", nameof(Station.PointState)),
            ("Интервал точки, с", nameof(Station.PointInterval)),
            ("Подтверждённые клиенты Wi-Fi", nameof(Station.Clients)),
            ("Последнее измерение", nameof(Station.Updated))
        })
        {
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 5) };
            label.SetBinding(TextBlock.TextProperty, new Binding(property) { StringFormat = name + " · {0}" });
            panel.Children.Add(label);
        }
        var window = new Window
        {
            Owner = this,
            Title = station.Name,
            Width = 470,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel
        };
        station.Details = window;
        window.Closed += (_, _) => station.Details = null;
        WorkspaceLayout.TrackOwned(window, "fleet-details");
        window.Show();
    }

    private static bool CanStart(Profile connection) =>
        LanHostPin.Valid(connection.PinnedHostKey) &&
        (connection.PasswordMode ? !string.IsNullOrWhiteSpace(connection.Secret) : !string.IsNullOrWhiteSpace(connection.Key));

    private static string? Password(Profile connection)
    {
        if (!connection.PasswordMode)
        {
            if (!File.Exists(connection.Key)) throw new SshLoginRejected("Ключ недоступен.");
            return null;
        }
        try { return connection.ReadPassword(); }
        catch (IOException) { throw new SshLoginRejected("Пароль недоступен."); }
    }

    private static async Task MonitorRouter(Profile connection, CancellationToken token, Action<Observation<Reading>> publish)
    {
        DeviceMonitor? session = null;
        var parser = new Telemetry();
        PlatformSample? previous = null;
        void Reset()
        {
            session?.Dispose();
            session = null;
            parser = new Telemetry();
            previous = null;
        }

        async Task<Reading> Read(CancellationToken ct)
        {
            string raw;
            if (session is null)
            {
                var opened = await DeviceOperations.For(connection).OpenMonitor(Password(connection), ct, allowBasic: true);
                session = opened.Session;
                raw = opened.Raw;
            }
            else
            {
                raw = await session.Read(ct);
            }

            if (session.BasicOnly)
            {
                previous = PlatformSample.Parse(raw, previous);
                double? memory = previous.TotalKiB is > 0 && previous.AvailableKiB is { } available
                    ? Percentage(previous.TotalKiB.Value - available, previous.TotalKiB.Value) : null;
                return new(previous.Model, previous.Firmware, previous.CpuPercent, memory, null);
            }

            var snapshot = parser.Parse(raw);
            return new(snapshot.Model, snapshot.Firmware, snapshot.Cpu, Percentage(snapshot.RamUsed, snapshot.RamTotal),
                snapshot);
        }

        try { await Poll(connection.Seconds, Read, publish, token, Reset); }
        finally { session?.Dispose(); }
    }

    private static async Task Poll<T>(int seconds, Func<CancellationToken, Task<T>> read,
        Action<Observation<T>> publish, CancellationToken token, Action? reset = null,
        Func<TimeSpan, CancellationToken, Task>? wait = null) where T : class
    {
        wait ??= Task.Delay;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Observation<T> result;
                try
                {
                    result = new(Online, await read(token).ConfigureAwait(false), DateTimeOffset.Now);
                }
                catch (Exception ex) when (ex is SshLoginRejected or PlatformRejected or UnauthorizedAccessException
                    or InvalidOperationException or InvalidDataException or System.ComponentModel.Win32Exception)
                {
                    token.ThrowIfCancellationRequested();
                    publish(new(Manual, null));
                    return;
                }
                catch (Exception ex) when (ex is IOException or FormatException or TimeoutException or OverflowException)
                {
                    reset?.Invoke();
                    result = new(Retrying, null);
                }

                token.ThrowIfCancellationRequested();
                publish(result);
                int interval = result.State == Online ? seconds : Math.Max(seconds, 10);
                await wait(TimeSpan.FromSeconds(interval), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static double? Percentage(double used, double total) =>
        total > 0 && used >= 0 && used <= total ? 100 * used / total : null;

    private static string ShowPercent(double? value) => value is { } percent ? $"{percent:N1} %" : None;

    private static Button ActionButton(string caption) => new() { Content = caption, Margin = new(4, 0, 6, 0) };

    private static DataGrid Grid() => new()
    {
        AutoGenerateColumns = false,
        IsReadOnly = true,
        SelectionMode = DataGridSelectionMode.Single,
        CanUserAddRows = false,
        CanUserDeleteRows = false
    };

    private static void Column(DataGrid table, string heading, string property, int width) =>
        table.Columns.Add(new DataGridTextColumn { Header = heading, Binding = new Binding(property), Width = width });

    private sealed record Observation<T>(string State, T? Value, DateTimeOffset? At = null) where T : class;
    private sealed record Reading(string Model, string Firmware, double? Cpu, double? Memory, Snapshot? Snapshot);
    private sealed record FleetEvent(string Time, string Name, string Source, string State);
    private sealed record Preference(string Group, string[] Points);
    private sealed class Point(AccessPointProfile profile)
    {
        internal AccessPointProfile Profile { get; } = profile;
        internal Observation<IReadOnlyList<Client>> Value { get; set; } = new(CanStart(profile.Connection) ? Idle : Blocked, null);
    }

    private sealed class Station(Profile connection, string scope) : INotifyPropertyChanged
    {
        internal Profile Connection { get; } = connection;
        internal string Scope { get; } = scope;
        internal Observation<Reading> Router { get; set; } = new(CanStart(connection) ? Idle : Blocked, null);
        internal Point[] Points { get; set; } = [];
        internal CancellationTokenSource? Run { get; set; }
        internal Window? Details { get; set; }
        public string Name => Connection.Name;
        public string Group { get; set; } = "";
        public string Endpoint => SshTrust.DisplayEndpoint(Connection);
        public string RouterState => Router.State;
        public string PointState => Points.Length switch { 0 => None, 1 => Points[0].Value.State,
            _ => $"{Points.Count(point => point.Value.State == Online)}/{Points.Length} на связи" };
        public int RouterInterval => Connection.Seconds;
        public string PointInterval => Points.Length == 0 ? None : string.Join(", ", Points.Select(point => point.Profile.Connection.Seconds));
        public string Cpu => ShowPercent(Router.Value?.Cpu);
        public string Memory => ShowPercent(Router.Value?.Memory);
        public string Model => Router.Value is { } reading ? $"{reading.Model} · {reading.Firmware}" : None;
        public string Updated => Points.Select(point => point.Value.At).Append(Router.At).Max()?.LocalDateTime.ToString("HH:mm:ss") ?? None;
        public string Clients
        {
            get
            {
                var snapshot = Router.Value?.Snapshot;
                var sources = Points.Select(point => point.Value.Value).OfType<IReadOnlyList<Client>>().ToArray();
                if (snapshot?.FlintRegistrationsVerified != true && sources.Length == 0) return None;
                int total = CountClients(snapshot?.Clients ?? [], sources);
                bool complete = snapshot?.FlintRegistrationsVerified == true && sources.Length == Points.Length;
                return complete ? total.ToString() : $"{total} (частично)";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        internal void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private static int CountClients(IReadOnlyList<Client> local, IEnumerable<IReadOnlyList<Client>> points) =>
        local.Where(client => client.AccessPoint == "Flint 2")
            .Concat(points.SelectMany(source => source).Where(client => client.AccessPoint != "Не определена"))
            .Select(client => System.Net.NetworkInformation.PhysicalAddress.TryParse(client.Mac, out var address) ? address : null)
            .Where(address => address?.GetAddressBytes().Length == 6).Distinct().Count();

    internal static void CheckOffline()
    {
        var algorithm = System.Text.Encoding.ASCII.GetBytes("ssh-ed25519");
        var bytes = new byte[4 + algorithm.Length + 1];
        bytes[3] = (byte)algorithm.Length;
        algorithm.CopyTo(bytes, 4);
        string pin = "ssh-ed25519 " + Convert.ToBase64String(bytes);
        var first = new Profile("192.0.2.1", "", 3, PasswordMode: true, Secret: "fixture") { PinnedHostKey = pin };
        var second = first with { Address = "192.0.2.2", Seconds = 30, PinnedHostKey = null, SessionHostKey = pin };
        Require(CanStart(first) && !CanStart(first with { Secret = null }) && !CanStart(second.ForStorage()),
            "Для каждого профиля нужны собственный сохранённый отпечаток и данные входа");
        Require(!CanStart(first with { PinnedHostKey = "invalid", VerifiedHostKey = pin }),
            "Временное доверие не заменяет закреплённый ключ");
        string scope = WorkspaceScope.For(first, "fixture");
        var values = new Dictionary<string, Preference> { [scope] = new("Группа", [new string('A', 64), new string('B', 64)]) };
        var persisted = ParsePreferences(JsonSerializer.SerializeToUtf8Bytes(values));
        Require(persisted[scope].Points.Length == 2 &&
            WorkspaceScope.For(first with { Address = second.Address }, "fixture") == scope &&
            WorkspaceScope.For(first with { PinnedHostKey = pin + " fixture" }, "fixture") != scope &&
            !Valid(new("", [new string('A', 64), new string('A', 64)])), "Изоляция постоянных групп и точек");
        var client = new Client("Имя", "", "020000000001", "", "", "", "", null, null, null, null, null, false, "Flint 2");
        Require(CountClients([client], [[client with { Mac = "02-00-00-00-00-01" }], [client with { Mac = string.Join(":",new byte[]{2,0,0,0,0,2}.Select(x=>x.ToString("X2"))) }]]) == 2,
            "Клиенты нескольких источников не дублируются");
        CheckPolling().GetAwaiter().GetResult();
    }

    private static async Task CheckPolling()
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var firstSeen = new List<Observation<string>>();
        var secondSeen = new List<Observation<string>>();
        var ticks = new List<double>();
        var otherIsPolling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishOther = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int firstReads = 0;
        int resets = 0;
        var other = Poll(30, _ => Task.FromResult("другой профиль"), secondSeen.Add, second.Token,
            wait: (interval, ct) =>
            {
                Require(interval.TotalSeconds == 30, "Независимый интервал");
                otherIsPolling.SetResult();
                return finishOther.Task.WaitAsync(ct);
            });
        await otherIsPolling.Task.ConfigureAwait(false);
        await Poll(3, _ => ++firstReads == 1 ? Task.FromException<string>(new IOException()) : Task.FromResult("после сбоя"),
            firstSeen.Add, first.Token, () => resets++, (interval, _) =>
            {
                ticks.Add(interval.TotalSeconds);
                if (ticks.Count == 2) first.Cancel();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        Require(resets == 1 && ticks.SequenceEqual(new double[] { 10, 3 }) &&
            firstSeen is [{ State: Retrying, Value: null }, { State: Online, Value: "после сбоя" }],
            "Сбой очищает измерение, а повтор использует новый сеанс");
        Require(!second.IsCancellationRequested && secondSeen is [{ State: Online, Value: "другой профиль" }],
            "Остановка одного опроса не затрагивает другой");
        second.Cancel();
        await other.ConfigureAwait(false);

        var rejected = new List<Observation<string>>();
        await Poll(3, _ => Task.FromException<string>(new SshLoginRejected("fixture")), rejected.Add,
            CancellationToken.None, wait: (_, _) => throw new InvalidOperationException("Вход повторён без подтверждения")).ConfigureAwait(false);
        Require(rejected is [{ State: Manual, Value: null }], "Отказ SSH требует действий пользователя");

        using var canceled = new CancellationTokenSource();
        var late = new List<Observation<string>>();
        await Poll(3, _ =>
        {
            canceled.Cancel();
            return Task.FromResult("ответ после закрытия");
        }, late.Add, canceled.Token).ConfigureAwait(false);
        Require(late.Count == 0, "После отмены ответ не виден в сводке");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("NW06 · " + message);
    }
}
