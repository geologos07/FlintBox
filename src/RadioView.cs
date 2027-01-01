// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FlintBox;

internal sealed class RadioView : Window
{
    private static readonly TimeSpan LiveAge = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan FreshScanAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MinimumWeak = TimeSpan.FromMinutes(1);
    private const int ScanLimit = 256 * 1024;
    private const string ScanExample =
        """
        {"version":1,"measuredAt":"2027-01-01T10:00:00+04:00","complete":true,
         "networks":[{"primaryMHz":5180,"centerMHz":5210,"widthMHz":80,"rssiDbm":-72,"noiseDbm":-97}]}
        """;
    private readonly TelemetryJournal journal;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly DataGrid stations = Table();
    private readonly DataGrid scanTable = Table();
    private readonly DataGrid summary = Table();
    private readonly DataGrid roams = Table();
    private readonly TextBlock snapshotStatus = Label();
    private readonly TextBlock spectrumStatus = Label();
    private readonly TextBlock historyStatus = Label();
    private readonly ComboBox band = new() { Width = 108, Margin = new(0, 0, 6, 0) };
    private readonly ComboBox period = new() { Width = 108 };
    private readonly ComboBox threshold = new() { Width = 110, Margin = new(8, 0, 0, 0) };
    private readonly SpectrumChart spectrum = new() { MinHeight = 165 };
    private readonly SignalChart signals = new() { MinHeight = 165 };
    private readonly TabControl tabs = new();
    private Station[] current = [];
    private readonly Dictionary<string, string> seen = new(StringComparer.Ordinal);
    private readonly ListBox pick = new() { SelectionMode = SelectionMode.Extended, Height = 96, MinWidth = 210 };
    private DateTimeOffset observed = DateTimeOffset.MinValue;
    private Scan? scan;
    private string? importError;
    private bool renderedFresh;
    private bool renderedScanFresh;
    private bool replacingPick;
    private CancellationTokenSource? activeRead;

    internal RadioView(IReadOnlyList<Client> clients, TelemetryJournal journal)
    {
        this.journal = journal;
        Title = "Wi-Fi и качество связи";
        Width = 1130;
        Height = 760;
        MinWidth = 760;
        MinHeight = 530;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Build();
        timer.Tick += (_, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            if (Fresh(now) != renderedFresh || ScanFresh(now) != renderedScanFresh) RenderCurrent();
        };
        Loaded += (_, _) => timer.Start();
        Closed += (_, _) =>
        {
            timer.Stop();
            lifetime.Cancel();
            lifetime.Dispose();
        };
        Observe(clients);
    }

    internal void Observe(IReadOnlyList<Client> clients)
    {
        current = Confirmed(clients);
        observed = DateTimeOffset.UtcNow;
        bool added = false;
        foreach (var station in current)
        {
            if (seen.TryGetValue(station.Mac, out string? previous) && previous == station.Name) continue;
            if (seen.Count == 1000 && previous is null) continue;
            seen[station.Mac] = station.Name;
            added = true;
        }
        if (added) UpdatePick();
        RenderCurrent();
    }

    internal void Gap()
    {
        current = [];
        observed = DateTimeOffset.MinValue;
        RenderCurrent();
    }

    private FrameworkElement Build()
    {
        var root = new DockPanel { Margin = new(12) };
        DockPanel.SetDock(snapshotStatus, Dock.Top);
        root.Children.Add(snapshotStatus);
        root.Children.Add(tabs);
        Column(stations, "Устройство", nameof(Station.Name), 160);
        Column(stations, "Точка", nameof(Station.Point), 115);
        Column(stations, "Диапазон", nameof(Station.Band), 90);
        Column(stations, "Канал", nameof(Station.Channel), 60);
        Column(stations, "Частота, МГц", nameof(Station.Frequency), 110);
        Column(stations, "Ширина", nameof(Station.Width), 125);
        Column(stations, "RSSI, дБм", nameof(Station.Signal), 86);
        Column(stations, "Стандарт", nameof(Station.Standard), 96);
        Column(stations, "RX / TX линка, Мбит/с", nameof(Station.Link), 148);
        Column(stations, "Шум, дБм", nameof(Station.Noise), 90);
        Column(stations, "SNR, дБ", nameof(Station.Snr), 80);
        Column(stations, "MCS RX / TX", nameof(Station.Mcs), 104);
        Column(stations, "NSS RX / TX", nameof(Station.Streams), 104);
        Column(stations, "Повторы TX", nameof(Station.Retries), 100);
        Column(stations, "Отказы TX", nameof(Station.Failed), 100);
        var live = new DockPanel();
        var note = Label("Источник — подтверждённая регистрация клиента на точке. SNR рассчитывается по RSSI и измеренному шуму. Прочерк означает, что источник не передал измерение. Каналы и подключения здесь только просматриваются.");
        DockPanel.SetDock(note, Dock.Top);
        live.Children.Add(note);
        live.Children.Add(stations);

        var channels = new DockPanel();
        var controls = new WrapPanel { Margin = new(0, 4, 0, 4) };
        band.ItemsSource = new[] { "2,4 ГГц", "5 ГГц", "6 ГГц" };
        band.SelectedIndex = 0;
        band.SelectionChanged += (_, _) => RenderCurrent();
        controls.Children.Add(band);
        var load = new Button { Content = "Открыть файл измерений", Margin = new(0, 0, 8, 0) };
        load.Click += async (_, _) => await Import();
        controls.Children.Add(load);
        var clear = new Button { Content = "Убрать измерения", Margin = new(0, 0, 8, 0) };
        clear.Click += (_, _) => { scan = null; importError = null; RenderCurrent(); };
        controls.Children.Add(clear);
        var format = new Button { Content = "Формат файла" };
        format.Click += (_, _) => ShowFormat();
        controls.Children.Add(format);
        DockPanel.SetDock(controls, Dock.Top);
        DockPanel.SetDock(spectrumStatus, Dock.Top);
        DockPanel.SetDock(spectrum, Dock.Top);
        channels.Children.Add(controls);
        channels.Children.Add(spectrumStatus);
        channels.Children.Add(spectrum);
        Column(scanTable, "Запись", nameof(ScanRow.Id), 75);
        Column(scanTable, "Первичный канал", nameof(ScanRow.Channel), 120);
        Column(scanTable, "Центр, МГц", nameof(ScanRow.Center), 103);
        Column(scanTable, "Ширина, МГц", nameof(ScanRow.Width), 103);
        Column(scanTable, "RSSI, дБм", nameof(ScanRow.Rssi), 90);
        Column(scanTable, "Шум, дБм", nameof(ScanRow.Noise), 90);
        Column(scanTable, "SNR, дБ", nameof(ScanRow.Snr), 90);
        Column(scanTable, "Перекрытий в файле", nameof(ScanRow.Overlaps), 142);
        channels.Children.Add(scanTable);

        var history = new DockPanel();
        var historyControls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 4, 0, 4) };
        pick.DisplayMemberPath = nameof(Selection.Label);
        pick.SelectionChanged += (_, _) => { if (!replacingPick) ReadHistory(); };
        historyControls.Children.Add(pick);
        var options = new StackPanel { Margin = new(12, 0, 0, 0) };
        var settings = new StackPanel { Orientation = Orientation.Horizontal };
        period.ItemsSource = new[] { "1 час", "24 часа", "7 дней", "30 дней" };
        period.SelectedIndex = 0;
        period.SelectionChanged += (_, _) => ReadHistory();
        threshold.ItemsSource = new[] { "≤ −65 дБм", "≤ −70 дБм", "≤ −75 дБм", "≤ −80 дБм" };
        threshold.SelectedIndex = 2;
        threshold.SelectionChanged += (_, _) => ReadHistory();
        settings.Children.Add(period);
        settings.Children.Add(threshold);
        var reload = new Button { Content = "Обновить", Margin = new(8, 0, 0, 0) };
        reload.Click += (_, _) => ReadHistory();
        settings.Children.Add(reload);
        options.Children.Add(settings);
        options.Children.Add(Label("Выберите до четырёх устройств с Ctrl или Shift."));
        historyControls.Children.Add(options);
        DockPanel.SetDock(historyControls, Dock.Top);
        DockPanel.SetDock(historyStatus, Dock.Top);
        DockPanel.SetDock(signals, Dock.Top);
        history.Children.Add(historyControls);
        history.Children.Add(historyStatus);
        history.Children.Add(signals);
        var details = new TabControl();
        Column(summary, "Устройство", nameof(SummaryRow.Name), 160);
        Column(summary, "Точка", nameof(SummaryRow.Point), 115);
        Column(summary, "Минимум", nameof(SummaryRow.Min), 85);
        Column(summary, "Среднее", nameof(SummaryRow.Mean), 85);
        Column(summary, "Максимум", nameof(SummaryRow.Max), 85);
        Column(summary, "Длительно слабый сигнал", nameof(SummaryRow.Weak), 190);
        Column(roams, "Устройство", nameof(RoamRow.Name), 175);
        Column(roams, "Время подтверждения", nameof(RoamRow.At), 168);
        Column(roams, "Смена точки", nameof(RoamRow.Points), 265);
        details.Items.Add(new TabItem { Header = "Сравнение RSSI по точкам", Content = summary });
        details.Items.Add(new TabItem { Header = "Подтверждённые смены точки", Content = roams });
        history.Children.Add(details);
        tabs.Items.Add(new TabItem { Header = "Клиенты Wi-Fi", Content = live });
        tabs.Items.Add(new TabItem { Header = "Каналы и перекрытия", Content = channels });
        tabs.Items.Add(new TabItem { Header = "История покрытия", Content = history });
        tabs.SelectionChanged += (_, args) =>
        {
            if (!ReferenceEquals(args.Source, tabs)) return;
            if (tabs.SelectedIndex == 2) ReadHistory();
            else activeRead?.Cancel();
        };
        return root;
    }

    private bool Fresh(DateTimeOffset now) => observed != DateTimeOffset.MinValue && now - observed <= LiveAge;
    private bool ScanFresh(DateTimeOffset now) => scan is not null && now - scan.MeasuredAt <= FreshScanAge;
    private int SelectedBand => Math.Max(0, band.SelectedIndex);

    private void RenderCurrent()
    {
        var now = DateTimeOffset.UtcNow;
        renderedFresh = Fresh(now);
        renderedScanFresh = ScanFresh(now);
        snapshotStatus.Text = renderedFresh
            ? $"Снимок {Time(observed)} · подтверждённых клиентов Wi-Fi: {current.Length}"
            : "Нет свежего подтверждённого снимка Wi-Fi.";
        stations.ItemsSource = renderedFresh ? current : [];
        var networks = scan?.Networks.Where(item => Plan(item.PrimaryMHz)?.Band == SelectedBand).ToArray() ?? [];
        var primary = renderedFresh
            ? current.Where(item => item.Radio is { } location && location.Band == SelectedBand)
                .Select(item => item.Radio!.Frequency).Distinct().Order().ToArray() : [];
        spectrum.Set(SelectedBand, primary, networks);
        scanTable.ItemsSource = networks.Select((item, index) => new ScanRow(index + 1, Plan(item.PrimaryMHz)!.Channel,
            item.CenterMHz, item.WidthMHz, Number(item.RssiDbm), Number(item.NoiseDbm),
            Number(item.RssiDbm - item.NoiseDbm), networks.Count(other => !ReferenceEquals(item, other) && Overlap(item, other))))
            .ToArray();

        int crossing = networks.Count(item => primary.Any(frequency => item.Low < frequency + 10 && item.High > frequency - 10));
        string imported = scan is null ? "Локальный файл измерений отсутствует."
            : $"Файл измерений · {Time(scan.MeasuredAt)} · записей в диапазоне: {networks.Length}." +
                (renderedScanFresh ? "" : " Снимок устарел для оценки текущего эфира.");
        string advice = crossing > 0 && renderedScanFresh
            ? $" Первичные каналы видимых клиентов пересекаются с {crossing} наблюдаемыми полосами. Сверьте принадлежность сетей и повторите измерение рядом с проблемным клиентом."
            : "";
        spectrumStatus.Text = (importError is null ? "" : importError + "\n") + imported +
            " Метки показывают первичные каналы клиентов. Полосы из файла показывают номинальную ширину наблюдаемых сетей." + advice;
    }

    private void UpdatePick()
    {
        var keep = pick.SelectedItems.Cast<Selection>().Select(item => item.Mac).ToHashSet(StringComparer.Ordinal);
        replacingPick = true;
        try
        {
            var entries = seen.Select(item => new Selection(item.Key, $"{item.Value} · {item.Key}"))
                .OrderBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
            pick.ItemsSource = entries;
            foreach (var entry in entries.Where(item => keep.Contains(item.Mac))) pick.SelectedItems.Add(entry);
        }
        finally
        {
            replacingPick = false;
        }
    }

    private async Task Import()
    {
        var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var file = new FileInfo(dialog.FileName);
            if (new DriveInfo(Path.GetPathRoot(file.FullName)!).DriveType is not (DriveType.Fixed or DriveType.Removable) ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
            for (var directory = file.Directory; directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            var token = lifetime.Token;
            await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, useAsync: true);
            if (stream.Length is <= 0 or > ScanLimit) throw new InvalidDataException();
            byte[] data = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(data, token);
            token.ThrowIfCancellationRequested();
            scan = ParseScan(data, DateTimeOffset.UtcNow);
            importError = null;
            RenderCurrent();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            if (lifetime.IsCancellationRequested) return;
            importError = "Файл не загружен. Проверьте формат, дату, полноту снимка, значения каналов и ширины.";
            RenderCurrent();
        }
    }

    private void ShowFormat()
    {
        var help = new Window
        {
            Owner = this, Title = "Формат файла измерений", Width = 680, Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new(12) };
        panel.Children.Add(Label("Откройте локальный JSON с завершённым снимком. Добавьте время измерения со смещением UTC, первичную частоту, центр полосы, ширину и RSSI каждой записи. Шум в той же записи необязателен. Допустимо до 256 КБ и 512 записей. Состав файла ограничен обезличенными параметрами."));
        panel.Children.Add(new TextBox { Text = ScanExample, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) });
        help.Content = panel;
        help.ShowDialog();
    }

    private async void ReadHistory()
    {
        activeRead?.Cancel();
        activeRead = null;
        if (tabs.SelectedIndex != 2 || lifetime.IsCancellationRequested) return;
        var selected = pick.SelectedItems.Cast<Selection>().ToArray();
        summary.ItemsSource = null;
        roams.ItemsSource = null;
        signals.Set([], DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, -75);
        if (selected.Length is < 1 or > 4)
        {
            historyStatus.Text = "Для истории выберите от одного до четырёх устройств.";
            return;
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeRead = request;
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset from = period.SelectedIndex switch
        {
            1 => now.AddDays(-1), 2 => now.AddDays(-7), 3 => now.AddDays(-30), _ => now.AddHours(-1)
        };
        double weakAt = threshold.SelectedIndex switch { 0 => -65, 1 => -70, 3 => -80, _ => -75 };
        historyStatus.Text = "Чтение локального журнала…";
        try
        {
            var points = await journal.ReadAsync(from, request.Token);
            if (request.IsCancellationRequested) return;
            var series = selected.Select(item => Analyze(item.Label, journal.ClientKey(item.Mac), points, weakAt)).ToArray();
            signals.Set(series, from, now, weakAt);
            summary.ItemsSource = series.SelectMany(item => item.Summary).ToArray();
            roams.ItemsSource = series.SelectMany(item => item.Roams).OrderByDescending(item => item.Time).ToArray();
            historyStatus.Text = series.Any(item => item.Samples.Length > 0)
                ? "Слабый сигнал — не менее 1 минуты непрерывных исходных замеров ниже выбранного порога или на его уровне. При повторении сравните замеры в том же месте рядом с другой точкой."
                : "Для выбора за указанный период отсутствуют измерения RSSI.";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!request.IsCancellationRequested) historyStatus.Text = "Локальный журнал недоступен.";
        }
        finally
        {
            if (ReferenceEquals(activeRead, request)) activeRead = null;
        }
    }

    private static Station[] Confirmed(IReadOnlyList<Client> clients)
    {
        var result = new List<Station>();
        foreach (var group in clients.Where(item => item.Status == "Подключён по Wi-Fi")
            .Where(item => PhysicalAddress.TryParse(item.Mac, out var address) && address.GetAddressBytes().Length == 6)
            .GroupBy(item => PhysicalAddress.Parse(item.Mac).ToString(), StringComparer.Ordinal))
        {
            var options = group.Select(item => item with { Mac = group.Key }).Distinct().ToArray();
            if (options is not [var client]) continue;
            string point = client.AccessPoint;
            bool ambiguous = string.IsNullOrWhiteSpace(point) || point is "—" or "Не определена";
            if (ambiguous) continue;
            var location = client.FrequencyMHz is int frequency ? Plan(frequency) : null;
            bool inconsistent = location is not null && client.Channel is int channel && location.Channel != channel;
            if (inconsistent) location = null;
            int radioBand = location?.Band ?? (client.Band switch { "2.4" => 0, "5" => 1, "6" => 2, _ => -1 });
            var width = client.WidthMHz is 20 or 40 or 80 or 160 or 320 && !inconsistent
                ? $"{client.WidthMHz} МГц · {(client.RadioWidthOnly ? "радио" : "клиент")}" : "—";
            string mac = string.Join(":", Enumerable.Range(0, 6).Select(index => group.Key.Substring(index * 2, 2)));
            var metrics = client.RadioMetrics;
            result.Add(new Station(mac, client.Name is "" or "—" ? mac : client.Name, point,
                radioBand >= 0 ? BandName(radioBand) : "—", location?.Channel.ToString() ?? "—",
                location?.Frequency.ToString() ?? "—", width, Number(ReadSignal(client.Signal)),
                client.Standard, $"{Number(client.RxMbps)} / {Number(client.TxMbps)}", location,
                Whole(metrics?.NoiseDbm), Whole(metrics?.SnrDb),
                $"{Whole(metrics?.RxMcs)} / {Whole(metrics?.TxMcs)}", $"{Whole(metrics?.RxStreams)} / {Whole(metrics?.TxStreams)}",
                Whole(metrics?.TxRetries), Whole(metrics?.TxFailed)));
        }
        return result.OrderBy(item => item.Point, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static Analysis Analyze(string name, string? key, IReadOnlyList<TelemetryJournalPoint> points, double weakAt)
    {
        var samples = new List<SignalSample>();
        var moves = new List<RoamRow>();
        var weak = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        string? established = null, pending = null, lastPoint = null;
        DateTimeOffset weakStart = default, previous = default;
        bool lastSignal = false;

        foreach (var point in points)
        {
            var item = key is null ? null : point.Clients.FirstOrDefault(client => client.Key == key);
            string? observedPoint = item?.AccessPoint is null or "" or "—" or "Не определена" ? null : item.AccessPoint;
            bool gap = point.BreakBefore || previous == default || point.From <= previous || point.From - previous > LiveAge || item is null;
            bool raw = point.Samples == 1 && point.At == point.From;
            bool usableSignal = item?.RssiDbm is >= -127 and < 0;
            if (gap || !raw || observedPoint is null)
            {
                established = null;
                pending = null;
            }

            // Per-client breaks also mark a changed AP. Require one further adjacent
            // observation at the new AP before displaying a transition.
            if (raw && observedPoint is not null)
            {
                if (established is null || established == observedPoint)
                {
                    established = observedPoint;
                    pending = null;
                }
                else if (pending == observedPoint && item?.BreakBefore != true)
                {
                    moves.Add(new RoamRow(name, point.At, $"{established} → {observedPoint}"));
                    established = observedPoint;
                    pending = null;
                }
                else
                    pending = observedPoint;
            }

            bool split = gap || item?.BreakBefore != false || !lastSignal || lastPoint != observedPoint;
            if (usableSignal)
            {
                var value = item!.RssiDbm!.Value;
                samples.Add(new SignalSample(point.At, value, observedPoint, split));
                if (raw && value <= weakAt && observedPoint is not null)
                {
                    if (split || weakStart == default) weakStart = point.At;
                    var duration = point.At - weakStart;
                    if (duration > weak.GetValueOrDefault(observedPoint)) weak[observedPoint] = duration;
                }
                else weakStart = default;
            }
            else weakStart = default;

            lastSignal = usableSignal;
            lastPoint = observedPoint;
            previous = point.At;
        }

        var rows = samples.GroupBy(item => item.Point).Select(group => new SummaryRow(name, group.Key ?? "Точка неизвестна",
            Number(group.Min(item => item.Rssi)), Number(group.Average(item => item.Rssi)), Number(group.Max(item => item.Rssi)),
            group.Key is { } location && weak.GetValueOrDefault(location) is var duration && duration >= MinimumWeak
                ? $"{(int)duration.TotalMinutes} мин {duration.Seconds} с" : "—")).ToArray();
        return new Analysis(name, samples.ToArray(), rows, moves.ToArray());
    }

    private static readonly JsonSerializerOptions ScanOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static Scan ParseScan(ReadOnlySpan<byte> bytes, DateTimeOffset now)
    {
        if (bytes.Length is 0 or > ScanLimit) throw new InvalidDataException();
        var parsed = JsonSerializer.Deserialize<Scan>(bytes, ScanOptions) ?? throw new InvalidDataException();
        if (parsed.Version != 1 || !parsed.Complete || parsed.MeasuredAt == default ||
            parsed.MeasuredAt > now.AddMinutes(2) || parsed.Networks is null || parsed.Networks.Length > 512 ||
            parsed.Networks.Any(network => network is null || !Valid(network)))
            throw new InvalidDataException();
        return parsed;
    }

    private static bool Valid(SpectrumNetwork item)
    {
        var primary = Plan(item.PrimaryMHz);
        if (primary is null || item.RssiDbm is < -127 or >= 0 ||
            item.NoiseDbm is double noise && (noise is < -140 or >= 0 || noise > item.RssiDbm) ||
            item.CenterMHz is < 2400 or > 7125 ||
            item.WidthMHz is not (20 or 40 or 80 or 160 or 320))
            return false;
        int offset = item.PrimaryMHz - item.CenterMHz;
        if (item.WidthMHz == 20) return offset == 0;
        if (primary.Band == 0)
            return item.WidthMHz == 40 && Math.Abs(offset) == 10 && item.PrimaryMHz != 2484 &&
                Plan(item.CenterMHz - offset) is { Band: 0, Frequency: not 2484 };
        if (primary.Band == 1 && item.WidthMHz == 320 || item.PrimaryMHz == 5935) return false;

        int start = item.CenterMHz - item.WidthMHz / 2 + 10;
        int end = item.CenterMHz + item.WidthMHz / 2 - 10;
        if (item.PrimaryMHz < start || item.PrimaryMHz > end || (item.PrimaryMHz - start) % 20 != 0) return false;
        for (int frequency = start; frequency <= end; frequency += 20)
            if (Plan(frequency) is not { } entry || entry.Band != primary.Band || entry.Frequency == 5935) return false;
        return primary.Band == 1
            ? item.WidthMHz switch
            {
                40 => new[] { 5190, 5230, 5270, 5310, 5510, 5550, 5590, 5630, 5670, 5710, 5755, 5795, 5835, 5875 }.Contains(item.CenterMHz),
                80 => new[] { 5210, 5290, 5530, 5610, 5690, 5775, 5855 }.Contains(item.CenterMHz),
                160 => new[] { 5250, 5570, 5815 }.Contains(item.CenterMHz),
                _ => false
            }
            : (start - 5955) % (item.WidthMHz == 320 ? 160 : item.WidthMHz) == 0;
    }

    private static ChannelPlan? Plan(int frequency)
    {
        if (frequency == 2484) return new(0, 14, frequency);
        if (frequency is >= 2412 and <= 2472 && (frequency - 2407) % 5 == 0)
            return new(0, (frequency - 2407) / 5, frequency);
        if (frequency is >= 5180 and <= 5885 && frequency % 5 == 0)
        {
            int channel = (frequency - 5000) / 5;
            if (channel is >= 36 and <= 64 && channel % 4 == 0 ||
                channel is >= 100 and <= 144 && channel % 4 == 0 ||
                channel is >= 149 and <= 177 && (channel - 149) % 4 == 0)
                return new(1, channel, frequency);
        }
        if (frequency == 5935) return new(2, 2, frequency);
        if (frequency is >= 5955 and <= 7115 && (frequency - 5955) % 20 == 0)
            return new(2, (frequency - 5950) / 5, frequency);
        return null;
    }

    private static bool Overlap(SpectrumNetwork first, SpectrumNetwork second) =>
        first.Low < second.High && second.Low < first.High;

    private static double? ReadSignal(string signal) =>
        double.TryParse(signal, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value) &&
        value is >= -127 and < 0 ? value : null;

    private static string Time(DateTimeOffset value) => value.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture);
    private static string Number(double? value) => value is double number && double.IsFinite(number) ? number.ToString("0.#") : "—";
    private static string Whole(long? value) => value?.ToString(CultureInfo.CurrentCulture) ?? "—";
    private static string BandName(int value) => value switch { 0 => "2,4 ГГц", 1 => "5 ГГц", _ => "6 ГГц" };
    private static TextBlock Label(string text = "") => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 4) };

    private static DataGrid Table() => new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, ClipboardCopyMode = DataGridClipboardCopyMode.None,
        HeadersVisibility = DataGridHeadersVisibility.Column, EnableColumnVirtualization = true, EnableRowVirtualization = true
    };

    private static void Column(DataGrid target, string header, string path, double width) =>
        target.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = new DataGridLength(width) });

    public sealed record ChannelPlan(int Band, int Channel, int Frequency);
    public sealed record Station(string Mac, string Name, string Point, string Band, string Channel, string Frequency,
        string Width, string Signal, string Standard, string Link, ChannelPlan? Radio,
        string Noise, string Snr, string Mcs, string Streams, string Retries, string Failed);
    public sealed record ScanRow(int Id, int Channel, int Center, int Width, string Rssi, string Noise, string Snr, int Overlaps);
    public sealed record SummaryRow(string Name, string Point, string Min, string Mean, string Max, string Weak);
    public sealed record RoamRow(string Name, DateTimeOffset Time, string Points)
    {
        public string At => RadioView.Time(Time);
    }

    private sealed record Selection(string Mac, string Label);
    private sealed record SignalSample(DateTimeOffset At, double Rssi, string? Point, bool BreakBefore);
    private sealed record Analysis(string Name, SignalSample[] Samples, SummaryRow[] Summary, RoamRow[] Roams);

    private sealed record Scan(
        [property: JsonRequired] int Version,
        [property: JsonRequired] DateTimeOffset MeasuredAt,
        [property: JsonRequired] bool Complete,
        [property: JsonRequired] SpectrumNetwork[] Networks);

    private sealed record SpectrumNetwork(
        [property: JsonRequired] int PrimaryMHz,
        [property: JsonRequired] int CenterMHz,
        [property: JsonRequired] int WidthMHz,
        [property: JsonRequired] double RssiDbm,
        double? NoiseDbm)
    {
        [JsonIgnore] public double Low => CenterMHz - WidthMHz / 2d;
        [JsonIgnore] public double High => CenterMHz + WidthMHz / 2d;
    }

    private abstract class RadioChart : FrameworkElement
    {
        protected Brush Foreground => TryFindResource("Flint.Foreground") as Brush ?? SystemColors.WindowTextBrush;
        protected Brush Muted => TryFindResource("Flint.Muted") as Brush ?? SystemColors.GrayTextBrush;
        protected Rect Area => new(45, 16, Math.Max(0, ActualWidth - 68), Math.Max(0, ActualHeight - 49));

        protected void Text(DrawingContext dc, string value, Point point, Brush? brush = null, double maxWidth = 210)
        {
            var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 11, brush ?? Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                Trimming = TextTrimming.CharacterEllipsis, MaxTextWidth = maxWidth, MaxLineCount = 1
            };
            dc.DrawText(text, point);
        }

        protected static Brush ColorBrush(byte red, byte green, byte blue, byte alpha = 255)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
            brush.Freeze();
            return brush;
        }

        protected void Grid(DrawingContext dc, Rect area, double max, double min, params int[] labels)
        {
            var pen = new Pen(Muted, 0.7);
            foreach (int label in labels)
            {
                double y = area.Top + area.Height * (max - label) / (max - min);
                dc.DrawLine(pen, new Point(area.Left, y), new Point(area.Right, y));
                Text(dc, label.ToString(CultureInfo.InvariantCulture), new Point(5, y - 7));
            }
        }
    }

    private sealed class SpectrumChart : RadioChart
    {
        private static readonly Brush Fill = ColorBrush(108, 157, 241, 53);
        private static readonly Brush Edge = ColorBrush(108, 157, 241);
        private static readonly Brush Active = ColorBrush(64, 194, 139);
        private int band;
        private int[] primary = [];
        private SpectrumNetwork[] scans = [];

        internal void Set(int value, int[] stations, SpectrumNetwork[] networks)
        {
            if (band == value && primary.SequenceEqual(stations) && scans.SequenceEqual(networks)) return;
            band = value;
            primary = stations;
            scans = networks;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var area = Area;
            if (area.Width < 30 || area.Height < 30) return;

            var (low, high, ticks) = band switch
            {
                1 => (5150, 5900, new[] { 5180, 5300, 5500, 5700, 5885 }),
                2 => (5920, 7130, new[] { 5935, 6155, 6435, 6715, 7095 }),
                _ => (2395, 2500, new[] { 2412, 2437, 2462, 2484 })
            };
            double X(double frequency) => area.Left + area.Width * (frequency - low) / (high - low);
            double Y(double rssi) => area.Top + area.Height * (-20 - Math.Clamp(rssi, -127, -20)) / 107;
            Grid(dc, area, -20, -127, -20, -50, -80, -110);
            var tickPen = new Pen(Muted, 1);
            foreach (var frequency in ticks)
            {
                dc.DrawLine(tickPen, new Point(X(frequency), area.Bottom), new Point(X(frequency), area.Bottom + 4));
                Text(dc, frequency.ToString(CultureInfo.InvariantCulture), new Point(X(frequency) - 13, area.Bottom + 5), maxWidth: 42);
            }
            dc.PushClip(new RectangleGeometry(area));
            foreach (var item in scans.OrderBy(item => item.RssiDbm))
            {
                var left = X(item.Low);
                var top = Y(item.RssiDbm);
                dc.DrawRectangle(Fill, new Pen(Edge, 1), new Rect(left, top, X(item.High) - left, Math.Max(1, area.Bottom - top)));
            }
            foreach (var frequency in primary)
                dc.DrawLine(new Pen(Active, 2), new Point(X(frequency), area.Top), new Point(X(frequency), area.Bottom));
            dc.Pop();
            Text(dc, "Первичные каналы клиентов", new Point(area.Left, area.Bottom + 19), Active);
            Text(dc, "Полосы из файла · RSSI, дБм", new Point(area.Left + 180, area.Bottom + 19), Edge);
        }
    }

    private sealed class SignalChart : RadioChart
    {
        private static readonly Brush[] Colors =
        [
            ColorBrush(73, 195, 141), ColorBrush(106, 157, 247),
            ColorBrush(225, 144, 82), ColorBrush(193, 128, 229)
        ];
        private Analysis[] series = [];
        private DateTimeOffset from;
        private DateTimeOffset to;
        private double threshold;

        internal void Set(Analysis[] value, DateTimeOffset start, DateTimeOffset end, double weak)
        {
            series = value;
            from = start;
            to = end;
            threshold = weak;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var area = Area;
            if (area.Width < 30 || area.Height < 30 || to <= from) return;
            double X(DateTimeOffset time) => area.Left + area.Width * (time - from).TotalSeconds / (to - from).TotalSeconds;
            double Y(double rssi) => area.Top + area.Height * (-20 - Math.Clamp(rssi, -127, -20)) / 107;
            Grid(dc, area, -20, -127, -20, -50, -80, -110);
            var weak = new Pen(Muted, 1) { DashStyle = DashStyles.Dash };
            dc.DrawLine(weak, new Point(area.Left, Y(threshold)), new Point(area.Right, Y(threshold)));
            var timeFormat = to - from > TimeSpan.FromDays(1) ? "dd.MM HH:mm" : "HH:mm";
            Text(dc, from.ToLocalTime().ToString(timeFormat), new Point(area.Left, area.Bottom + 2));
            Text(dc, to.ToLocalTime().ToString(timeFormat), new Point(area.Right - 66, area.Bottom + 2));
            double legends = area.Width / Math.Max(1, series.Length);
            for (int index = 0; index < series.Length; index++)
            {
                var pen = new Pen(Colors[index], 1.5);
                var data = series[index];
                var geometry = new StreamGeometry();
                using (var path = geometry.Open())
                {
                    bool needsOrigin = true;
                    foreach (var sample in data.Samples)
                    {
                        var dot = new Point(X(sample.At), Y(sample.Rssi));
                        if (needsOrigin || sample.BreakBefore)
                        {
                            path.BeginFigure(dot, isFilled: false, isClosed: false);
                            path.LineTo(new Point(dot.X + .8, dot.Y), isStroked: true, isSmoothJoin: true);
                            needsOrigin = false;
                        }
                        else
                            path.LineTo(dot, isStroked: true, isSmoothJoin: true);
                    }
                }
                geometry.Freeze();
                dc.PushClip(new RectangleGeometry(area));
                dc.DrawGeometry(null, pen, geometry);
                dc.Pop();
                Text(dc, data.Name, new Point(area.Left + legends * index, area.Bottom + 17), Colors[index],
                    Math.Max(15, legends - 6));
            }
        }
    }

    internal static void CheckOffline()
    {
        var now = new DateTimeOffset(2027, 1, 1, 7, 0, 0, TimeSpan.Zero);
        byte[] file = System.Text.Encoding.UTF8.GetBytes(ScanExample);
        var scan = ParseScan(file, now);
        Require(scan.Networks is [{ PrimaryMHz: 5180, WidthMHz: 80 }] &&
            Plan(2412) is { Band: 0, Channel: 1 } && Plan(5975) is { Band: 2, Channel: 5 }, "Три диапазона");
        var first = scan.Networks.Single();
        Require(Valid(new SpectrumNetwork(2412, 2422, 40, -75, null)) &&
            Valid(new SpectrumNetwork(5955, 6105, 320, -64, -99)) &&
            !Valid(new SpectrumNetwork(5955, 6125, 320, -64, null)) &&
            !Valid(first with { NoiseDbm = -61 }) && !Valid(first with { CenterMHz = 5230 }),
            "Ширина, центр, уровень и шум");
        Require(Overlap(first, first with { PrimaryMHz = 5220, CenterMHz = 5220, WidthMHz = 20 }) &&
            !Overlap(first, first with { PrimaryMHz = 5260, CenterMHz = 5260, WidthMHz = 20 }),
            "Фактические границы полосы");

        Reject(ScanExample.Replace("\"complete\":true", "\"complete\":false", StringComparison.Ordinal));
        Reject(ScanExample.Replace("\"complete\":true,", "", StringComparison.Ordinal));
        Reject(ScanExample.Replace("\"primaryMHz\":5180", "\"ssid\":\"private\",\"primaryMHz\":5180", StringComparison.Ordinal));
        Reject(ScanExample.Replace("\"rssiDbm\":-72", "\"rssiDbm\":400", StringComparison.Ordinal));
        Reject(ScanExample.Replace("2027-01-01", "2027-01-02", StringComparison.Ordinal));

        const string mac = "02:00:00:00:00:66";
        var local = new Client("Телефон", "192.0.2.3", mac, "Подключён по Wi-Fi", "5", "-74",
            "Wi-Fi 6", 36, 5180, 80, 650, 540, true, "Flint 2");
        var lease = local with { Status = "Только DHCP" };
        var unknown = local with { Mac = "02:00:00:00:00:77", AccessPoint = "Не определена" };
        Require(Confirmed([local, lease, unknown]) is [{ Width: "80 МГц · радио", Channel: "36" }] &&
            Confirmed([local with { RadioWidthOnly = false, FrequencyMHz = null, Channel = null }])
                is [{ Width: "80 МГц · клиент", Frequency: "—", Noise: "—", Snr: "—", Mcs: "— / —" }],
            "Источник ширины, отсутствие измерений и подтверждение регистрации");
        const string wire = """
            model Fixture
            firmware 1.0
            kernel fixture
            uptime 10
            cpu 1 1 1 10
            ram 1024 500
            disk 1024 200
            ipv6 0
            wan 198.51.100.1
            lan 192.0.2.1
            ssid fixture
            radio rax0 36 5180 80
            station rax0 02:00:00:00:00:66 -74 dBm / -96 dBm (SNR 22) 0 ms ago
            station rax0 RX: 650 MBit/s, HE-MCS 9, 80MHz, HE-NSS 2
            station rax0 TX: 540 MBit/s, HE-MCS 8, 80MHz, HE-NSS 2 retries: 12 failed: 0
            """;
        var parsedStation = new Telemetry().Parse(wire);
        Require(Confirmed(parsedStation.Clients) is [{ Noise: "-96", Snr: "22", Mcs: "9 / 8", Streams: "2 / 2", Retries: "12", Failed: "0" }],
            "Раздельные измерения RX и TX, измеренный шум и нулевой счётчик");
        var partial = new Telemetry().Parse(wire.Replace("-96 dBm (SNR 22)", "unknown (SNR -74)", StringComparison.Ordinal)
            .Replace("HE-MCS 9", "HE-MCS 99", StringComparison.Ordinal));
        Require(Confirmed(partial.Clients) is [{ Noise: "—", Snr: "—", Mcs: "— / 8" }], "Нет шума и индекс MCS вне допуска");
        Require(Telemetry.Merge(parsedStation, [local with { AccessPoint = "MikroTik AP" }], true)
            .Single().RadioMetrics is null, "Нет метрик при неоднозначной регистрации");

        var points = new[] { At(0, "Flint 2"), At(25, "Flint 2"), At(50, "Flint 2"), At(75, "Flint 2"),
            At(85, "MikroTik AP", clientBreak: true), At(95, "MikroTik AP"), At(105, "Flint 2", gap: true),
            At(120, "Flint 2"), At(220, "MikroTik AP"), At(230, "MikroTik AP") };
        var analysis = Analyze("Телефон", "key", points, -75);
        Require(analysis.Roams is [{ Points: "Flint 2 → MikroTik AP" }] &&
            analysis.Samples[4].BreakBefore && analysis.Samples[8].BreakBefore &&
            analysis.Summary.Single(item => item.Point == "Flint 2").Weak == "1 мин 15 с",
            "Подтверждённое перемещение и серия RSSI без склейки пропусков");

        void Reject(string text)
        {
            try { ParseScan(System.Text.Encoding.UTF8.GetBytes(text), now); }
            catch (Exception error) when (error is JsonException or InvalidDataException) { return; }
            throw new InvalidOperationException("Wi-Fi · принят недостоверный снимок.");
        }

        TelemetryJournalPoint At(int seconds, string point, bool gap = false, bool clientBreak = false) =>
            new(now.AddSeconds(seconds), now.AddSeconds(seconds), 1, gap, null, null, null, null, 1, null, null,
                [new TelemetryJournalClientPoint("key", -80, point, null, null, null, null, null, null, clientBreak)]);

        static void Require(bool condition, string rule)
        {
            if (!condition) throw new InvalidOperationException($"Wi-Fi · {rule}");
        }
    }
}
