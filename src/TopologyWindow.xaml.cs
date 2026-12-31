// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

internal sealed record TopologyView(string Flint, string Agent, bool CanReadFlint, bool CanReadAgent,
    bool Paused, bool FlintCurrent, bool AgentCurrent, string? ActiveWan, IReadOnlyList<Client> Rows, IReadOnlyList<TopologyRoam> Moves,
    IReadOnlyList<string> Ports, bool CanFollow);

internal sealed record TopologyLine(DateTimeOffset ReadAt, TopologyFeatures? Flint, TopologyAgent? Agent,
    EthernetSample? Ethernet, string? Port, bool AutoPort);

internal partial class TopologyWindow : Window
{
    private readonly CancellationTokenSource lifetime;
    private readonly Func<string?, CancellationToken, Task<TopologyLine>> read;
    private readonly Action<Window, string> openPort;
    private bool closed, loading;
    private TopologyView? view;
    private TopologyLine? line;
    private EthernetSample? previous;
    private EthernetReport? errors;
    private string? readError;

    internal sealed record StationRow(string Name, string Mac, string Point, string Ip, string Signal);
    internal sealed record RoamRow(string Time, string Client, TopologyRoam Event)
    {
        public string From => Event.From;
        public string To => Event.To;
        public string Sources => Event.Sources;
    }

    internal TopologyWindow(Func<string?, CancellationToken, Task<TopologyLine>> read, Action<Window, string> openPort,
        CancellationToken token)
    {
        InitializeComponent();
        this.read = read;
        this.openPort = openPort;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Loaded += ReadLine;
        Closed += (_, _) => { closed = true; lifetime.Cancel(); lifetime.Dispose(); };
    }

    internal void Update(TopologyView next)
    {
        if (closed) return;
        bool lost = view?.CanReadFlint == true && !next.CanReadFlint ||
                    view?.AgentCurrent == true && !next.AgentCurrent;
        view = next;
        if (lost || next.Paused || line is { } snapshot && DateTimeOffset.UtcNow - snapshot.ReadAt > TimeSpan.FromMinutes(2))
            Invalidate("Сведения о линии требуют обновления.");

        string Label(string target) => next.Rows.Count(c => c.AccessPoint == target).ToString();
        FlintStatus.Text = next.Flint + (next.FlintCurrent ? $"\nWi-Fi клиентов · {Label(TopologyHistory.Flint)}" : "");
        AgentStatus.Text = next.Agent + (next.AgentCurrent ? $"\nWi-Fi клиентов · {Label(TopologyHistory.MikroTik)}" : "");

        var associations = next.Paused ? [] : next.Rows.Where(c =>
            c.AccessPoint is TopologyHistory.Flint or TopologyHistory.MikroTik ||
            c.Status == "Подключён по Wi-Fi" && c.AccessPoint == "Не определена").ToArray();
        LiveRows.Sync(Stations, associations.Select(c => new StationRow(c.Name, c.Mac, c.AccessPoint, c.Ip,
            c.Signal != "—" ? c.Signal + " дБм" : "—")), row => row.Mac);
        LiveRows.Sync(Moves, next.Moves.Select(m => new RoamRow(
            m.ObservedAt.ToLocalTime().ToString("dd.MM HH:mm:ss"),
            m.Name == m.Mac ? m.Mac : m.Name + " · " + m.Mac, m)),
            row => (row.Event.Mac, row.Event.ObservedAt, row.Event.From, row.Event.To));
        HistoryState.Text = next.CanFollow
            ? "До 200 переходов за сеанс. Время последней подтверждающей пары опросов."
            : "Наблюдение приостановлено. Для регистрации переходов нужны текущие снимки обеих точек.";
        var ports = next.Ports.Prepend("Авто").ToArray();
        if (Ports.ItemsSource is not string[] candidates || !candidates.SequenceEqual(ports))
        {
            var selected = Ports.SelectedItem as string;
            Ports.ItemsSource = ports;
            Ports.SelectedItem = selected != null && ports.Contains(selected) ? selected : "Авто";
        }
        RenderLine();
    }

    internal void Invalidate(string message)
    {
        line = null;
        previous = null;
        errors = null;
        readError = message;
        RenderLine();
    }

    private void PortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (view == null) return;
        if (line != null && SelectedPort() != (line.AutoPort ? null : line.Port))
            Invalidate("Обновите состояние выбранного порта.");
        else RenderLine();
    }

    private string? SelectedPort() => Ports.SelectedItem is string port && port != "Авто" ? port : null;

    private void OpenPortDetails(object sender, RoutedEventArgs e)
    {
        if (view?.CanReadFlint == true && !view.Paused &&
            (SelectedPort() ?? line?.Port) is { } port)
            openPort(this, port);
    }

    private async void ReadLine(object sender, RoutedEventArgs e)
    {
        if (loading || closed || view == null || view.Paused || !view.CanReadAgent && !view.CanReadFlint) return;
        var selected = SelectedPort();
        loading = true;
        readError = null;
        RenderLine();
        try
        {
            var snapshot = await read(selected, lifetime.Token);
            if (!closed && SelectedPort() == selected)
                Accept(snapshot);
        }
        catch (OperationCanceledException)
        {
            if (!closed) Invalidate("Чтение отменено или истекло время ожидания.");
        }
        catch
        {
            if (!closed) Invalidate("Снимок линии недоступен. Проверьте подключения.");
        }
        finally
        {
            loading = false;
            if (!closed) RenderLine();
        }
    }

    private void Accept(TopologyLine snapshot)
    {
        line = snapshot;
        errors = snapshot.Ethernet is { } current
            ? EthernetReport.Compare(previous is { } old && snapshot.Ethernet.Time - old.Time >= TimeSpan.Zero &&
                snapshot.Ethernet.Time - old.Time <= TimeSpan.FromMinutes(5) ? old : null, current)
            : null;
        previous = snapshot.Ethernet;
        readError = null;
        RenderLine();
    }

    private static string Flag(bool? value) => value switch
    {
        true => "обнаружено",
        false => "не обнаружено",
        _ => "данных для подтверждения нет"
    };

    private static string Link(EthernetInterface? port) =>
        port is null ? "данные недоступны" :
        $"{(port.Carrier == true ? "сигнал есть" : port.Carrier == false ? "нет сигнала" : "сигнал не определён")}" +
        $" · {(port.SpeedMbps is int rate ? $"{rate} Мбит/с" : "скорость не определена")}" +
        (port.Duplex == "full" ? " · полный дуплекс" : port.Duplex == "half" ? " · полудуплекс" : "");

    private void RenderLine()
    {
        if (view == null) return;
        ReadButton.IsEnabled = !loading && !view.Paused && (view.CanReadFlint || view.CanReadAgent);
        OpenPort.IsEnabled = !loading && !view.Paused && view.CanReadFlint &&
            (SelectedPort() ?? line?.Port) is { } known && view.Ports.Contains(known);
        Ports.IsEnabled = !loading && !view.Paused && view.CanReadFlint;
        if (line == null)
        {
            WireStatus.Text = "Нет актуального снимка";
            Feedback.Text = loading ? "Читаем состояние портов и EasyMesh…" :
                readError ?? (view.Paused ? "Опрос на паузе." : "Обновите состояние линии и оборудования.");
            LinkDetail.Text = "Выберите порт Flint для подробной диагностики. В режиме «Авто» используется таблица моста.";
            Hardware.Text = "Сведения о возможностях появятся после чтения источников. Режимы работы доступны для просмотра.";
            return;
        }

        string mesh = line.Agent?.Mesh switch
        {
            "wired-backhaul-connected" => "Агент EasyMesh сообщает о проводном бэкхоле",
            "wireless-backhaul-connected" => "Агент EasyMesh сообщает о беспроводном бэкхоле",
            "disabled" => "Агент EasyMesh отключён",
            "disconnected" or "not-connected" => "Агент EasyMesh без подключения",
            "searching" or "connecting" => "Агент EasyMesh устанавливает связь",
            _ => "Бэкхол EasyMesh не определён"
        };
        var iface = line.Ethernet?.Interfaces.GetValueOrDefault("port");
        var mapped = line.AutoPort && line.Port is { } name ? $"Путь к адресу AP через {name}" : "Порт бэкхола Flint не подтверждён";
        WireStatus.Text = $"{mesh}\n{mapped}" + (iface?.SpeedMbps is int speed && line.AutoPort ? $" · {speed} Мбит/с" : "");
        Feedback.Text = loading ? "Обновляем снимок…" : $"Линия и оборудование · {line.ReadAt.ToLocalTime():dd.MM HH:mm:ss} · чтение по запросу";
        string mtPort = line.Agent?.Port is { } agentPort
            ? $"{agentPort} · {(line.Agent.Link == "link-ok" ? "сигнал есть" : line.Agent.Link == "no-link" ? "нет сигнала" : "состояние не определено")}" +
              (line.Agent.Rate is { } rate ? $" · {rate}" : "") +
              (line.Agent.Duplex == "true" ? " · полный дуплекс" : line.Agent.Duplex == "false" ? " · полудуплекс" : "") +
              $"\nRX Errors · {line.Agent.RxErrors?.ToString("N0") ?? "нет данных"} · TX Errors · {line.Agent.TxErrors?.ToString("N0") ?? "нет данных"}" +
              "\nЕдинственный активный Ethernet MikroTik по RouterOS. Второй конец кабеля не определяется этим чтением."
            : "Однозначный активный Ethernet-порт MikroTik не определён.";
        LinkDetail.Text = $"{mapped}\n\nFlint 2 · {line.Port ?? "порт не определён"} · {Link(iface)}\n" +
            (line.AutoPort && line.Port != null ? "Привязка по IPv4-соседу и динамической записи моста. Возможны промежуточные коммутаторы.\n" :
                line.Port != null ? "Порт выбран вручную.\n" : "") +
            $"MikroTik · {mtPort}\n" +
            (line.Ethernet?.Interfaces.GetValueOrDefault("parent") is { } parent ? $"\nРодитель Flint · {parent.Name} · {Link(parent)}\n" : "") +
            (line.Ethernet?.Interfaces.GetValueOrDefault("bridge") is { } bridge ? $"Мост Flint · {bridge.Name} · {Link(bridge)}\n" : "") +
            (errors is { } report
                ? $"\n{report.Finding}\nLinux RX Dropped · {TopologyWire.CounterText(report, "rx_dropped", "linux")}" +
                  $"\nДрайвер RxDrop · {TopologyWire.CounterText(report, "RxDrop", "driver")}" +
                  $"\nДрайвер RxCrcErr · {TopologyWire.CounterText(report, "RxCrcErr", "driver")}" +
                  $"\nДрайвер RxIngressDrop · {TopologyWire.CounterText(report, "RxIngressDrop", "driver")}" +
                  "\nПолная статистика и проверка служебных кадров доступны в диагностике Ethernet."
                : "\nНет актуальных счётчиков линии.");

        Hardware.Text = $"{view.Flint}\n{(view.ActiveWan is { } wan ? $"Активный адрес WAN · {wan}" : "Адрес активного WAN не подтверждён.")}\n" +
            $"Режимы интерфейсов по UCI · LAN {line.Flint?.LanProto ?? "не определён"} · WAN {line.Flint?.WanProto ?? "не определён"}\n" +
            $"Роль Flint в EasyMesh по UCI · {line.Flint?.Role ?? "не определена"}\n\n" +
            $"{line.Agent?.Model ?? "Модель MikroTik не получена"} · RouterOS {line.Agent?.Firmware ?? "версия неизвестна"}\n{mesh}\n\n" +
            $"Bluetooth HCI · {Flag(line.Flint?.Bluetooth)}\nUSB-модем QMI/MBIM · {Flag(line.Flint?.Modem)}\n" +
            "SIM, eSIM и SMS · доступность службы не подтверждена\n" +
            $"Подключённый дисплей DRM · {Flag(line.Flint?.Display)}\n\n" +
            "Изменение режимов, настройка Mesh и управление аксессуарами недоступны в этом окне.";
    }

    internal static void CheckLayout(TopologyView view, TopologyLine line)
    {
        var window = new TopologyWindow((_, _) => throw new InvalidOperationException(), (_, _) => { }, default);
        try
        {
            window.Update(view);
            window.Accept(line);
            var layout = (FrameworkElement)window.Content;
            var size = new Size(736, 482);
            layout.Measure(size);
            layout.Arrange(new Rect(size));
            layout.UpdateLayout();
            if (window.Stations.Items.Count != 1 || window.Moves.Items.Count != 1 ||
                !window.WireStatus.Text.Contains("lan3", StringComparison.Ordinal) ||
                !window.Hardware.Text.Contains("Example AP · RouterOS 7.20.1", StringComparison.Ordinal) ||
                !window.LinkDetail.Text.Contains("ether2 · сигнал есть · 1Gbps · полный дуплекс", StringComparison.Ordinal) ||
                !window.LinkDetail.Text.Contains("Linux RX Dropped", StringComparison.Ordinal) || !window.OpenPort.IsEnabled)
                throw new InvalidOperationException("Не отображается подтверждённая топология.");
            var station = window.Stations.Items[0];
            var move = window.Moves.Items[0];
            var stations = window.Stations.ItemsSource;
            window.Stations.SelectedItem = station;
            window.Update(view with { Rows = [view.Rows.Single() with { Signal = "-65" }] });
            if (!ReferenceEquals(stations, window.Stations.ItemsSource) ||
                !ReferenceEquals(station, window.Stations.SelectedItem) || !ReferenceEquals(move, window.Moves.Items[0]) ||
                LiveRows.Selected<StationRow>(window.Stations)?.Signal != "-65 дБм")
                throw new InvalidOperationException("При обновлении топологии сброшена строка.");
            window.Update(view with { CanReadFlint = false, CanReadAgent = false, Paused = true });
            if (window.ReadButton.IsEnabled || window.OpenPort.IsEnabled || window.Stations.Items.Count != 0 ||
                window.Moves.Items.Count != 1 || window.WireStatus.Text != "Нет актуального снимка")
                throw new InvalidOperationException("Устаревший снимок топологии.");
        }
        finally { window.Close(); }
    }
}
