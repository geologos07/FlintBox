// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FlintBox;

public partial class MainWindow
{
    private void OpenEthernet(object sender, RoutedEventArgs e)
    {
        if (page != 1 || failed || session == null) return;
        var name = Rows.SelectedValue as string;
        if (!EthernetSample.ValidPort(name) || data?.Interfaces.Any(i => i.Name == name) != true)
        {
            MessageBox.Show(this, "Выберите интерфейс в таблице.", "Диагностика Ethernet");
            return;
        }
        var dialog = new EthernetWindow(this, name!, async ct =>
        {
            if (failed || session == null) throw new InvalidOperationException();
            if (!GetOperationPassword(out var password)) throw new OperationCanceledException();
            return await Operations.Ethernet(password, name!, ct);
        }, lifetime.Token);
        dialog.Owner = this;
        dialog.Show();
    }
}

internal partial class EthernetWindow : Window
{
    private readonly CancellationTokenSource lifetime;
    private readonly Func<CancellationToken,Task<EthernetSample>> read;
    private EthernetSample? previous, current, displayed;
    private EthernetReport? report;
    private bool closed;
    private sealed record Row(string Device, string Role, string Source, string Origin, string Name,
        ulong Total, ulong? Delta, double? Rate);
    private static readonly Brush Gold = new SolidColorBrush(Color.FromRgb(246,196,112));
    private static readonly Brush Aqua = new SolidColorBrush(Color.FromRgb(88,227,194));

    internal EthernetWindow(MainWindow owner, string port, Func<CancellationToken,Task<EthernetSample>> read,
        CancellationToken token)
    {
        InitializeComponent();
        foreach (var type in new[] { typeof(Button), typeof(TextBox), typeof(DataGrid), typeof(DataGridCell), typeof(DataGridColumnHeader) })
            Resources[type] = owner.Resources[type];
        Language = System.Windows.Markup.XmlLanguage.GetLanguage("ru-RU");
        this.read = read;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Title = $"FlintBox · Ethernet · {port}";
        PortTitle.Text = $"{port}   /   Диагностика Ethernet";
        Ieee.TextChanged += InvalidateObservation;
        Lldp.TextChanged += InvalidateObservation;
        Impaired.Click += InvalidateObservation;
        Loaded += ReadNow;
        Closed += (_,_) => { closed = true; lifetime.Cancel(); lifetime.Dispose(); };
    }

    private async void ReadNow(object sender, RoutedEventArgs e)
    {
        if (closed || !ReadButton.IsEnabled) return;
        ReadButton.IsEnabled = false;
        Evidence.IsEnabled = false;
        Note.Text = "Читаем счётчики интерфейса…";
        try
        {
            var next = await read(lifetime.Token);
            if (closed) return;
            Accept(next);
        }
        catch (Exception ex)
        {
            if (closed) return;
            Note.Text = ex is OperationCanceledException ? "Чтение отменено или истекло время ожидания." :
                "Не удалось получить полный снимок. Проверьте подключение и доступность порта.";
            if (current != null) Note.Text += " Показаны предыдущие данные. Следующий снимок начнёт новый отсчёт.";
            previous = current = null;
            Finding.Text = "Нет актуальных данных";
            Finding.Foreground = Gold;
        }
        finally { if (!closed) ReadButton.IsEnabled = true; }
    }

    private void Accept(EthernetSample next)
    {
        previous = current;
        displayed = current = next;
        Ieee.Clear();
        Lldp.Clear();
        Impaired.IsChecked = null;
        ReadButton.Content = "Обновить";
        string Describe(string role, string label)
        {
            if (!next.Interfaces.TryGetValue(role, out var item)) return $"{label} — не определён";
            string carrier = item.Carrier switch { true => "сигнал есть", false => "нет сигнала", _ => "сигнал неизвестен" };
            string speed = item.SpeedMbps is int mb ? $"{mb} Мбит/с" : "—";
            return $"{label}   {item.Name}   ·   {item.OperState ?? "—"}   ·   {carrier}   ·   {speed}   ·   {item.Duplex ?? "—"}";
        }
        LinkState.Text = string.Join("\n",Describe("port","Порт"),Describe("parent","Родитель"),Describe("bridge","Мост"));
        string Source(string name) => next.Sources.GetValueOrDefault(("port",name)) ? "есть" : "нет данных";
        Available.Text = $"Linux — {Source("linux")}   ·   Драйвер — {Source("driver")}   ·   Очереди — {Source("queue")}";
        ShowReport(null);
    }

    private void InvalidateObservation(object sender, RoutedEventArgs e)
    {
        if (Evidence.IsEnabled) ShowReport(null);
    }

    private void Correlate(object sender, RoutedEventArgs e)
    {
        if (current == null || previous == null) return;
        static ulong? ReadCount(string value) => string.IsNullOrWhiteSpace(value) ? null :
            ulong.Parse(value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture);
        try
        {
            ShowReport(new(previous.Time,current.Time,ReadCount(Ieee.Text),ReadCount(Lldp.Text),Impaired.IsChecked));
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            ShowReport(null);
            Note.Text = "Укажите целое неотрицательное количество кадров либо оставьте поле пустым.";
        }
    }

    private void ShowReport(EthernetObservation? observation)
    {
        if (current == null) return;
        report = EthernetReport.Compare(previous,current,observation);
        Evidence.IsEnabled = report.IntervalSeconds != null;
        if (!Evidence.IsEnabled) Evidence.IsExpanded = false;
        Finding.Text = report.Finding;
        Finding.Foreground = report.Warning || report.Finding.StartsWith("Растут", StringComparison.Ordinal)
            ? Gold : report.Finding == "Причина не определена" ? Foreground : Aqua;
        Changes.Text = string.Join("  ·  ", report.LinkChanges);
        Timing.Text = report.IntervalSeconds is double seconds
            ? $"{previous!.Time:HH:mm:ss} — {current.Time:HH:mm:ss}   ·   {seconds:N2} с по времени работы роутера" +
                (report.NewBaseline ? "   ·   Часть счётчиков начала новый отсчёт" : "")
            : $"{current.Time:HH:mm:ss}   ·   Исходный снимок. Обновите показания для сравнения.";
        Note.Text = observation != null ? "Учтены ручные наблюдения только за показанный интервал. Совпадение не доказывает причину." :
            "Только чтение по запросу. Счётчики разных источников могут пересекаться. Прочерк означает отсутствие данных для сравнения.";
        if (observation is { LinkImpaired: null })
            Note.Text="Качество связи не указано. Для вывода о служебном трафике подтвердите отсутствие сбоев за этот интервал.";
        Filter(this,new RoutedEventArgs());
    }

    private void Filter(object sender, RoutedEventArgs e)
    {
        if (report == null) return;
        static bool Important(string name) => new[] { "drop","error","err","crc","miss","discard","carrier","overlimit","requeue","fault" }
            .Any(s => name.Contains(s,StringComparison.OrdinalIgnoreCase));
        var query = Query.Text.Trim();
        var rows = report.Counters.Select(counter => new Row(
            displayed?.Interfaces[counter.Role].Name ?? counter.Role,
            counter.Role, counter.Source,
            counter.Source switch { "linux" => "Linux", "driver" => "Драйвер", _ => "Очередь" },
            counter.Name,counter.Total,counter.Delta,counter.PerSecond))
            .Where(x => (ErrorsOnly.IsChecked != true || Important(x.Name)) &&
                $"{x.Device} {x.Origin} {x.Name}".Contains(query,StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Name switch { "rx_dropped" => 0, "RxDrop" => 1, "RxCrcErr" => 2, "RxIngressDrop" => 3, _ => 4 })
            .ThenByDescending(x => x.Delta > 0).ThenBy(x => x.Device).ThenBy(x => x.Name).ToArray();
        LiveRows.Sync(MetricsGrid, rows, row => (row.Device, row.Role, row.Source, row.Name));
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static bool CheckLayout(MainWindow owner)
    {
        var window = new EthernetWindow(owner,"lan3",_ => throw new InvalidOperationException(),default);
        var first = DateTimeOffset.UtcNow;
        EthernetSample Snapshot(int i) => EthernetSample.Parse($"ethernet lan3\nboot 12345678-1234-1234-1234-123456789012\nuptime {100+i}\niface port lan3 5\ncounter port linux rx_dropped {i}\nethernet-end","lan3",first.AddSeconds(i));
        window.Accept(Snapshot(0));
        var source = window.MetricsGrid.ItemsSource;
        var row = window.MetricsGrid.Items[0];
        window.MetricsGrid.SelectedItem = row;
        window.Accept(Snapshot(1));
        window.Evidence.IsExpanded = true;
        window.Ieee.Text = "1";
        window.Lldp.Text = "0";
        window.Correlate(window, new RoutedEventArgs());
        window.Query.Text = "rx_dropped";
        var layout = (FrameworkElement)window.Content;
        var viewport = new Size(window.MinWidth - 24,window.MinHeight - 60);
        layout.Measure(viewport);
        layout.Arrange(new Rect(viewport));
        layout.UpdateLayout();
        bool ok = window.Evidence.IsEnabled && window.MetricsGrid.Items.Count == 1 &&
            window.MetricsGrid.ActualHeight >= 110 && window.report?.Counters[0].Delta == 1 &&
            ReferenceEquals(source, window.MetricsGrid.ItemsSource) && ReferenceEquals(row, window.MetricsGrid.SelectedItem) &&
            LiveRows.Selected<Row>(window.MetricsGrid) is { Total: 1, Delta: 1 };
        if (!ok) Console.WriteLine($"Ethernet layout: evidence={window.Evidence.IsEnabled}, rows={window.MetricsGrid.Items.Count}, height={window.MetricsGrid.ActualHeight}, delta={window.report?.Counters[0].Delta}");
        window.Close();
        return ok;
    }
}
