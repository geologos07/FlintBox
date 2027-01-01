// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace FlintBox;

internal sealed class NetworkTools : Window
{
    private const int TraceLimit = 12;
    private const int LookupLimit = 24;
    private const int OperationSeconds = 15;
    private const int BandwidthBytes = 8 * 1024 * 1024;
    private const int ConnectionLimit = 4096;
    private static readonly TimeSpan EchoTimeout = TimeSpan.FromMilliseconds(850);
    private readonly TextBox target = new() { MinWidth = 210, MaxLength = 254, Margin = new(0, 0, 14, 0) };
    private readonly TextBox port = new() { Width = 60, MaxLength = 5, Margin = new(0, 0, 14, 0) };
    private readonly TextBox download = new() { MinWidth = 340, MaxLength = 2048 };
    private readonly TextBox output = new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Margin = new(0, 8, 0, 0)
    };
    private readonly WrapPanel actions = new() { Margin = new(0, 7, 0, 0) };
    private readonly Button cancel = new() { Content = "Отменить", IsEnabled = false, Padding = new(10, 4, 10, 4) };
    private CancellationTokenSource? active;
    private bool cancelled;
    private bool closed;

    internal NetworkTools(Profile profile, Snapshot data, IReadOnlyList<Client> clients,
        Action? openJournal = null, Action? openTraffic = null)
    {
        Title = "Сетевые инструменты";
        Width = 940;
        Height = 620;
        MinWidth = 620;
        MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var tabs = new TabControl { Margin = new(12) };
        tabs.Items.Add(new TabItem { Header = "Диагностика с ПК", Content = BuildProbePanel() });
        tabs.Items.Add(new TabItem { Header = "Соединения ПК", Content = BuildConnectionsPanel() });
        tabs.Items.Add(new TabItem
        {
            Header = "Интерфейсы",
            Content = SnapshotTable(profile, data.Interfaces, "В снимке нет данных об интерфейсах.",
                ("Интерфейс", nameof(Link.Name)), ("Состояние", nameof(Link.Status)), ("Адрес", nameof(Link.Address)),
                ("Принято, байт", nameof(Link.Received)), ("Отправлено, байт", nameof(Link.Sent)),
                ("Приём, байт/с", nameof(Link.Rx)), ("Отправка, байт/с", nameof(Link.Tx)))
        });
        var history = new StackPanel { Margin = new(10) };
        history.Children.Add(Notice("Источники — журнал текущего сеанса и локальная история этого профиля. Запуск проб с роутера или точки через это окно недоступен."));
        foreach (var (label, action) in new[] { ("Журнал сеанса", openJournal), ("История трафика", openTraffic) })
        {
            var button = new Button { Content = label, IsEnabled = action is not null,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 0, 0, 8), Padding = new(10, 4, 10, 4) };
            button.Click += (_, _) => action?.Invoke();
            history.Children.Add(button);
        }
        tabs.Items.Add(new TabItem { Header = "Журнал и трафик", Content = history });
        tabs.Items.Add(new TabItem
        {
            Header = "DHCP и соседи",
            Content = SnapshotTable(profile, ClientRows(data.Clients),
                "В снимке нет отдельных наблюдений DHCP и соседей. Снимок содержит сводные состояния, где аренда может быть объединена с другими наблюдениями.",
                ("Устройство", nameof(Client.Name)), ("IP", nameof(Client.Ip)), ("MAC", nameof(Client.Mac)),
                ("Наблюдение", nameof(Client.Status)))
        });
        tabs.Items.Add(new TabItem
        {
            Header = "Клиенты и точки",
            Content = SnapshotTable(profile, clients,
                "В снимке нет данных о клиентах. Имя точки отображается при наличии наблюдения.",
                ("Устройство", nameof(Client.Name)), ("IP", nameof(Client.Ip)), ("MAC", nameof(Client.Mac)),
                ("Состояние", nameof(Client.Status)), ("Точка", nameof(Client.AccessPoint)))
        });
        Content = tabs;
        Closed += (_, _) =>
        {
            closed = true;
            active?.Cancel();
        };
    }

    private FrameworkElement BuildProbePanel()
    {
        var root = new DockPanel { Margin = new(10) };
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(Notice($"Источник — этот ПК. Введите одно имя узла или IP-адрес. " +
            $"Для TCP укажите один порт. Трасса выполняет до {TraceLimit} шагов, общий предел — {OperationSeconds} с. " +
            "Поиск маршрута читает выбор Windows для данного IP. Диапазоны и сканирование недоступны."));
        var fields = new WrapPanel();
        header.Children.Add(fields);
        fields.Children.Add(new Label { Content = "_Узел", Target = target });
        fields.Children.Add(target);
        fields.Children.Add(new Label { Content = "П_орт TCP", Target = port });
        fields.Children.Add(port);
        var downloadFields = new WrapPanel();
        header.Children.Add(downloadFields);
        downloadFields.Children.Add(new Label { Content = "_URL тестового файла HTTPS", Target = download });
        downloadFields.Children.Add(download);

        var commands = new DockPanel();
        DockPanel.SetDock(cancel, Dock.Right);
        cancel.VerticalAlignment = VerticalAlignment.Bottom;
        cancel.Click += (_, _) =>
        {
            cancelled = true;
            cancel.IsEnabled = false;
            active?.Cancel();
        };
        commands.Children.Add(cancel);
        commands.Children.Add(actions);
        header.Children.Add(commands);

        foreach (var (caption, kind) in new[]
        {
            ("Ping", Probe.Ping), ("Трасса", Probe.Trace), ("DNS", Probe.Dns), ("TCP", Probe.Tcp),
            ("Маршрут Windows", Probe.Route), ("Измерить загрузку…", Probe.Download)
        })
        {
            var button = new Button { Content = caption, Padding = new(10, 4, 10, 4), Margin = new(0, 0, 8, 0) };
            button.Click += async (_, _) => await RunAsync(caption, kind);
            actions.Children.Add(button);
        }
        root.Children.Add(output);
        return root;
    }

    private async Task RunAsync(string caption, Probe kind)
    {
        if (active is not null || closed) return;
        Uri? location = null;
        string host = "";
        IPAddress? literal = null;
        if (kind == Probe.Download)
        {
            if (!TryDownload(download.Text, out location, out host, out literal))
            {
                output.Text = "Введите один HTTPS-адрес тестового файла без данных входа и фрагмента.";
                download.Focus();
                return;
            }
            if (MessageBox.Show(this,
                $"Подтвердите, что вы согласовали тест загрузки с владельцем узла {host}. " +
                $"С этого ПК будет отправлен один HTTPS-запрос напрямую (без прокси и переадресации). " +
                $"Предел чтения — 8 МиБ за {OperationSeconds} с. Файл сохраняться не будет.",
                "Согласование теста полосы", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        else if (!TryTarget(target.Text, out host, out literal))
        {
            output.Text = "Введите одно корректное имя узла или IP-адрес.";
            target.Focus();
            return;
        }
        int tcpPort = 0;
        if (kind == Probe.Tcp && !TryPort(port.Text, out tcpPort))
        {
            output.Text = "Введите один номер порта от 1 до 65535.";
            port.Focus();
            return;
        }

        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(OperationSeconds));
        CancellationToken token = operation.Token;
        active = operation;
        cancelled = false;
        target.IsEnabled = port.IsEnabled = download.IsEnabled = actions.IsEnabled = false;
        cancel.IsEnabled = true;
        output.Text = $"ПК · {caption} · {host}{Environment.NewLine}";
        try
        {
            if (kind == Probe.Dns)
            {
                if (literal is null)
                {
                    var addresses = await Dns.GetHostAddressesAsync(host, token).WaitAsync(token);
                    var shown = addresses.Distinct().Take(LookupLimit + 1).ToArray();
                    foreach (var address in shown.Take(LookupLimit)) Append(address.ToString());
                    if (shown.Length == 0) Append("Адреса отсутствуют.");
                    if (shown.Length > LookupLimit) Append($"Показаны первые {LookupLimit} адресов.");
                }
                else
                {
                    var entry = await Dns.GetHostEntryAsync(host, token).WaitAsync(token);
                    Append($"Имя по адресу: {entry.HostName}");
                }
                return;
            }

            var resolved = literal ?? SelectAddress(await Dns.GetHostAddressesAsync(host, token).WaitAsync(token));
            if (resolved is null)
            {
                Append("Системный резолвер не вернул подходящий адрес.");
                return;
            }
            token.ThrowIfCancellationRequested();
            Append($"Адрес назначения: {resolved}");
            if (kind == Probe.Route)
            {
                Append(DescribeRoute(resolved));
                return;
            }
            if (location is not null)
            {
                Append(await MeasureDownload(location, resolved, token));
                return;
            }
            if (kind == Probe.Tcp)
            {
                using var socket = new TcpClient(resolved.AddressFamily);
                var elapsed = Stopwatch.StartNew();
                await socket.ConnectAsync(resolved, tcpPort, token);
                Append($"TCP {tcpPort}: соединение установлено за {elapsed.ElapsedMilliseconds} мс.");
                return;
            }

            using var ping = new Ping();
            async Task<EchoResult> Echo(int ttl, CancellationToken cancellation)
            {
                var reply = await ping.SendPingAsync(resolved, EchoTimeout, [], new PingOptions(ttl, false), cancellation);
                return new(reply.Status, reply.Address, reply.RoundtripTime);
            }

            if (kind == Probe.Trace)
            {
                if (!await TraceAsync(Echo, Append, token))
                    Append($"Ответ цели в пределах {TraceLimit} шагов не получен.");
            }
            else
            {
                var reply = await Echo(128, token);
                Append(reply.Status == IPStatus.Success
                    ? $"Ответ за {reply.Milliseconds} мс."
                    : Describe(reply.Status));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or PingException or HttpRequestException or IOException)
        {
            if (token.IsCancellationRequested)
                Append(cancelled ? "Операция отменена." : "Истекло время операции.");
            else if (ex is SocketException socket)
                Append($"Сетевая ошибка ПК: {socket.SocketErrorCode}.");
            else if (ex is PingException { InnerException: SocketException icmp })
                Append($"Ошибка ICMP на ПК: {icmp.SocketErrorCode}.");
            else if (ex is HttpRequestException http)
                Append($"Ошибка HTTPS на ПК: {http.HttpRequestError}.");
            else
                Append("ПК не смог выполнить сетевую операцию.");
        }
        finally
        {
            active = null;
            if (!closed)
            {
                cancel.IsEnabled = false;
                target.IsEnabled = port.IsEnabled = download.IsEnabled = actions.IsEnabled = true;
            }
        }
    }

    private void Append(string line)
    {
        if (closed) return;
        output.AppendText(line + Environment.NewLine);
        output.ScrollToEnd();
    }

    private static async Task<bool> TraceAsync(
        Func<int, CancellationToken, Task<EchoResult>> echo, Action<string> write, CancellationToken token)
    {
        for (int ttl = 1; ttl <= TraceLimit; ttl++)
        {
            token.ThrowIfCancellationRequested();
            var reply = await echo(ttl, token);
            token.ThrowIfCancellationRequested();
            string detail = reply.Status switch
            {
                IPStatus.Success => $"{reply.Address} · {reply.Milliseconds} мс.",
                IPStatus.TtlExpired or IPStatus.TimeExceeded when reply.Address is not null =>
                    reply.Address.ToString(),
                _ => Describe(reply.Status)
            };
            write($"{ttl}. {detail}");
            if (reply.Status == IPStatus.Success) return true;
        }
        return false;
    }

    private static string Describe(IPStatus status) => status switch
    {
        IPStatus.TimedOut => "Ответ не получен за отведённое время.",
        IPStatus.DestinationHostUnreachable or IPStatus.DestinationNetworkUnreachable or
            IPStatus.DestinationUnreachable => "Узел или сеть недоступны.",
        IPStatus.TtlExpired or IPStatus.TimeExceeded => "Исчерпан предел переходов.",
        _ => $"ICMP: {status}."
    };

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPAddress? SelectAddress(IEnumerable<IPAddress> addresses) =>
        addresses.Select(Normalize).FirstOrDefault(IsSingleAddress);

    private static bool IsSingleAddress(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return address.GetAddressBytes()[0] is > 0 and < 224;
        return !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6Multicast &&
            (!address.IsIPv6LinkLocal || address.ScopeId > 0);
    }

    private static bool TryTarget(string text, out string host, out IPAddress? literal)
    {
        host = text.Trim();
        literal = null;
        if (host.Length is 0 or > 254) return false;
        if (IPAddress.TryParse(host, out var address))
        {
            if (address.AddressFamily == AddressFamily.InterNetwork && host != address.ToString()) return false;
            int scope = host.IndexOf('%');
            if (scope >= 0 && !uint.TryParse(host.AsSpan(scope + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                return false;
            if (host.Contains('[') || host.Contains(']')) return false;
            literal = Normalize(address);
            host = literal.ToString();
            return IsSingleAddress(literal);
        }

        try { host = new IdnMapping().GetAscii(host); }
        catch (ArgumentException) { return false; }

        string name = host.EndsWith('.') ? host[..^1] : host;
        if (name.All(c => char.IsAsciiDigit(c) || c is '.' or '-')) return false;
        return name.Length <= 253 && name.Split('.').All(label =>
            label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    private static bool TryPort(string text, out int number) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
        number is >= 1 and <= 65535;

    private static bool TryDownload(string text, out Uri? uri, out string host, out IPAddress? literal)
    {
        host = "";
        literal = null;
        var value = text.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.Any(char.IsWhiteSpace) ||
            value.Contains('\\') || value.Contains('#') || uri.Port <= 0 || uri.UserInfo.Length != 0) return false;
        var authority = value.AsSpan(8);
        int delimiter = authority.IndexOfAny('/', '?');
        if (delimiter >= 0) authority = authority[..delimiter];
        return !authority.Contains('@') && TryTarget(uri.IdnHost.Trim('[', ']'), out host, out literal);
    }

    private static async Task<string> MeasureDownload(Uri location, IPAddress address, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            MaxResponseDrainSize = 0, MaxResponseHeadersLength = 16,
            ConnectCallback = async (_, cancellation) =>
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(address, location.Port, cancellation);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, location);
        request.Headers.Range = new RangeHeaderValue(0, BandwidthBytes - 1);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            return $"Тестовый узел вернул HTTP {(int)response.StatusCode}. Переадресация отключена.";
        if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange is not { From: 0 })
            return "Тестовый узел вернул неожиданный диапазон.";
        using var stream = await response.Content.ReadAsStreamAsync(token);
        var elapsed = Stopwatch.StartNew();
        int bytes = await CountDownload(stream, token);
        double seconds = elapsed.Elapsed.TotalSeconds;
        return bytes == 0 ? "Тестовый узел вернул пустой ответ." :
            $"Получено {bytes:N0} байт за {seconds:0.000} с. Средняя скорость HTTPS — {bytes * 8d / Math.Max(seconds, 0.000001) / 1_000_000:0.00} Мбит/с.";
    }

    private static async Task<int> CountDownload(Stream stream, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        int bytes = 0;
        while (bytes < BandwidthBytes)
        {
            token.ThrowIfCancellationRequested();
            int count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, BandwidthBytes - bytes)), token);
            if (count == 0) break;
            bytes += count;
        }
        return bytes;
    }

    private static FrameworkElement BuildConnectionsPanel()
    {
        var panel = new DockPanel { Margin = new(10) };
        var header = new StackPanel();
        header.Children.Add(Notice("Источник — локальные таблицы Windows. TCP показывает соединения и слушатели, UDP — локальные сокеты. Таблица обновляется по нажатию кнопки."));
        var status = Notice("");
        var refresh = new Button { Content = "Обновить", HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new(0, 0, 0, 8), Padding = new(10, 4, 10, 4) };
        header.Children.Add(refresh);
        header.Children.Add(status);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        var table = CreateTable(("Протокол", nameof(Connection.Protocol)), ("Локальный адрес", nameof(Connection.Local)),
            ("Удалённый адрес", nameof(Connection.Remote)), ("Состояние", nameof(Connection.State)));
        table.ClipboardCopyMode = DataGridClipboardCopyMode.None;
        panel.Children.Add(table);
        refresh.Click += (_, _) =>
        {
            try
            {
                var properties = IPGlobalProperties.GetIPGlobalProperties();
                var connections = ReadConnections(properties.GetActiveTcpConnections(), properties.GetActiveTcpListeners(),
                    properties.GetActiveUdpListeners());
                table.ItemsSource = connections.Take(ConnectionLimit).ToArray();
                status.Text = connections.Length > ConnectionLimit ? $"Показаны первые {ConnectionLimit} строк." :
                    $"Строк: {connections.Length}. Снимок на {DateTime.Now:T}.";
            }
            catch (NetworkInformationException ex)
            {
                table.ItemsSource = null;
                status.Text = $"Таблицы Windows недоступны. Код ошибки {ex.ErrorCode}.";
            }
        };
        return panel;
    }

    private static Connection[] ReadConnections(IEnumerable<TcpConnectionInformation> tcp,
        IEnumerable<IPEndPoint> tcpListeners, IEnumerable<IPEndPoint> udpListeners) =>
        tcp.Where(item => item.State != TcpState.Listen)
            .Select(item => new Connection("TCP", item.LocalEndPoint.ToString(), item.RemoteEndPoint.ToString(), item.State.ToString()))
            .Concat(tcpListeners.Select(item => new Connection("TCP", item.ToString(), "—", "Listen")))
            .Concat(udpListeners.Select(item => new Connection("UDP", item.ToString(), "—", "—")))
            .Distinct().Take(ConnectionLimit + 1).ToArray();

    private static string DescribeRoute(IPAddress ip)
    {
        var destination = NativeAddress.From(ip);
        uint error = GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, in destination, 0, out var route, out var source);
        if (error != 0) return $"Windows не вернула маршрут. Код ошибки {error}.";
        var nextHop = route.NextHop.ToAddress();
        string gateway = nextHop is null ? "не указан" :
            nextHop.Equals(IPAddress.Any) || nextHop.Equals(IPAddress.IPv6Any) ? "напрямую (on-link)" : nextHop.ToString();
        return $"Префикс {route.Prefix.ToAddress()}/{route.PrefixLength} · интерфейс Windows #{route.InterfaceIndex} · " +
            $"исходный адрес {source.ToAddress()} · следующий переход {gateway}.";
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestRoute2(IntPtr interfaceLuid, uint interfaceIndex, IntPtr sourceAddress,
        in NativeAddress destinationAddress, uint addressSortOptions, out NativeRoute bestRoute, out NativeAddress bestSourceAddress);

    // Windows SOCKADDR_INET is a union of SOCKADDR_IN and SOCKADDR_IN6.
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct NativeAddress
    {
        [FieldOffset(0)] private ushort family;
        [FieldOffset(4)] private uint ipv4;
        [FieldOffset(8)] private ulong ipv6Low;
        [FieldOffset(16)] private ulong ipv6High;
        [FieldOffset(24)] private uint scope;

        internal static NativeAddress From(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            return address.AddressFamily == AddressFamily.InterNetwork
                ? new() { family = (ushort)AddressFamily.InterNetwork, ipv4 = BitConverter.ToUInt32(bytes) }
                : new() { family = (ushort)AddressFamily.InterNetworkV6, ipv6Low = BitConverter.ToUInt64(bytes),
                    ipv6High = BitConverter.ToUInt64(bytes.AsSpan(8)), scope = (uint)address.ScopeId };
        }

        internal readonly IPAddress? ToAddress()
        {
            if (family == (ushort)AddressFamily.InterNetwork) return new IPAddress(BitConverter.GetBytes(ipv4));
            if (family != (ushort)AddressFamily.InterNetworkV6) return null;
            Span<byte> bytes = stackalloc byte[16];
            BitConverter.TryWriteBytes(bytes, ipv6Low);
            BitConverter.TryWriteBytes(bytes[8..], ipv6High);
            return new IPAddress(bytes, scope);
        }
    }

    // MIB_IPFORWARD_ROW2 includes fields beyond the route details shown here.
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct NativeRoute
    {
        [FieldOffset(8)] internal uint InterfaceIndex;
        [FieldOffset(12)] internal NativeAddress Prefix;
        [FieldOffset(40)] internal byte PrefixLength;
        [FieldOffset(44)] internal NativeAddress NextHop;
    }

    private static Client[] ClientRows(IEnumerable<Client> clients) =>
        clients.Where(client => client.Status is "Только DHCP" or "В сети" or "Сосед").ToArray();

    private static FrameworkElement SnapshotTable<T>(
        Profile profile, IReadOnlyList<T> rows, string empty, params (string Header, string Member)[] columns)
    {
        var panel = new DockPanel { Margin = new(10) };
        var note = Notice($"Источник — снимок профиля «{profile.Name}» на момент открытия окна. " +
            (rows.Count == 0 ? empty : "Для нового снимка откройте окно повторно."));
        DockPanel.SetDock(note, Dock.Top);
        panel.Children.Add(note);
        var table = CreateTable(columns);
        table.ItemsSource = rows;
        panel.Children.Add(table);
        return panel;
    }

    private static DataGrid CreateTable(params (string Header, string Member)[] columns)
    {
        var table = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true,
            CanUserAddRows = false, CanUserDeleteRows = false, EnableRowVirtualization = true
        };
        foreach (var (header, member) in columns)
            table.Columns.Add(new DataGridTextColumn
            {
                Header = header, Binding = new Binding(member), Width = new(1, DataGridLengthUnitType.Star)
            });
        return table;
    }

    private static TextBlock Notice(string message) =>
        new() { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) };

    private enum Probe { Ping, Trace, Dns, Tcp, Route, Download }
    private sealed record EchoResult(IPStatus Status, IPAddress? Address = null, long Milliseconds = 0);
    private sealed record Connection(string Protocol, string Local, string Remote, string State);

    internal static void CheckOffline()
    {
        static void Require(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException($"NW04: {name}");
        }

        Require(TryTarget(" node.example. ", out var host, out var ip) && host == "node.example." && ip is null,
            "Одна цель DNS");
        Require(TryTarget("узел.example", out host, out _) && host.StartsWith("xn--", StringComparison.Ordinal),
            "Интернациональное имя");
        Require(TryTarget("::1", out _, out ip) && Equals(ip, IPAddress.IPv6Loopback), "Один IPv6-адрес");
        Require(TryTarget(IPAddress.Loopback.ToString(), out _, out ip) && Equals(ip, IPAddress.Loopback),
            "Один IPv4-адрес");
        foreach (string input in new[]
        {
            "", "one.example two.example", "one.example,two.example", "*.example", "example/24",
            "https://node.example", "node.example:443", "[::1]", "1.2.3", "192.0.2.4-9", "::", "ff02::1",
            "fe80::1", "fe80::1%text", "-bad.example", "a..example", new string('a', 64) + ".example"
        })
            Require(!TryTarget(input, out _, out _), $"Отказ для ввода «{input}»");
        Require(TryPort("1", out int number) && number == 1 && TryPort("65535", out number) && number == 65535,
            "Границы порта");
        Require(!TryPort("0", out _) && !TryPort("65536", out _) && !TryPort("+443", out _) &&
            !TryPort("22-25", out _) && !TryPort("22,25", out _), "Один допустимый порт");
        Require(Equals(SelectAddress([IPAddress.Any, IPAddress.IPv6Any, IPAddress.Loopback, IPAddress.IPv6Loopback]),
            IPAddress.Loopback) && SelectAddress([]) is null, "Один адрес из ответа резолвера");
        foreach (var address in new[] { IPAddress.Parse("192.0.2.1"), IPAddress.Parse("2001:db8::1"), new IPAddress(IPAddress.IPv6Loopback.GetAddressBytes(),12) })
            Require(Equals(NativeAddress.From(address).ToAddress(), address), "Адрес Windows и зона интерфейса");
        Require(Marshal.SizeOf<NativeRoute>() == 104 && Marshal.SizeOf<NativeAddress>() == 28, "Структуры Windows");

        Require(TryDownload("https://node.example:8443/blob?file=test", out var uri, out host, out _) &&
            uri?.Port == 8443 && host == "node.example", "Один явный HTTPS-узел и порт");
        foreach (string input in new[] { "http://node.example/file", new UriBuilder("https","node.example"){ UserName="fixture" }.ToString(),
            "https://@node.example/file", "https://node.example/file#extra", "https://node.example:0/file",
            "https://node.example https://second.example", "https://node.example\\second.example/file" })
            Require(!TryDownload(input, out _, out _, out _), "Недопустимый HTTPS-адрес");
        using var sample = new MemoryStream(new byte[BandwidthBytes + 1]);
        Require(CountDownload(sample, CancellationToken.None).GetAwaiter().GetResult() == BandwidthBytes &&
            sample.Position == BandwidthBytes, "Предел чтения тестового файла");
        using var cancelledDownload = new CancellationTokenSource();
        cancelledDownload.Cancel();
        try
        {
            CountDownload(sample, cancelledDownload.Token).GetAwaiter().GetResult();
            throw new InvalidOperationException("NW04: загрузка продолжилась после отмены.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancelledDownload.Token) { }

        var local = new IPEndPoint(IPAddress.IPv6Loopback, 443);
        Require(ReadConnections([], [local, local], [local]) is
            [{ Protocol: "TCP", Local: "[::1]:443", Remote: "—", State: "Listen" }, { Protocol: "UDP", Remote: "—" }],
            "Слушатели Windows и UDP без удалённого адреса");

        Client lease = new("Узел", "—", "—", "Только DHCP", "—", "—", "—", null, null, null, null, null, false);
        Require(ClientRows([]).Length == 0 &&
            ClientRows([lease, lease with { Status = "Подключён по Wi-Fi" }]) is [{ Status: "Только DHCP" }],
            "Неполный снимок и происхождение клиента");

        var lines = new List<string>();
        static Task<EchoResult> NoReply(int _, CancellationToken __) => Task.FromResult(new EchoResult(IPStatus.TimedOut));
        Require(!TraceAsync(NoReply, lines.Add, CancellationToken.None).GetAwaiter().GetResult() &&
            lines.Count == TraceLimit && lines[0].StartsWith("1.", StringComparison.Ordinal), "Лимит трассы");
        lines.Clear();
        Require(TraceAsync((hop, _) => hop == 1 ? NoReply(hop, default) :
                Task.FromResult(new EchoResult(IPStatus.Success, IPAddress.Loopback, 1)),
            lines.Add, CancellationToken.None).GetAwaiter().GetResult() && lines.Count == 2, "Остановка на ответе цели");
        using var stopped = new CancellationTokenSource();
        try
        {
            TraceAsync(NoReply, _ => stopped.Cancel(), stopped.Token).GetAwaiter().GetResult();
            throw new InvalidOperationException("NW04: трасса продолжилась после отмены.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == stopped.Token) { }
    }
}
