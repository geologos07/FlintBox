// SPDX-License-Identifier: MPL-2.0
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FlintBox;

internal sealed class WorkspaceHub : Window
{
    internal const string MapAction = "map";
    internal const string HistoryAction = "history";
    internal const string ClientsAction = "clients";
    internal const string DiagnosticsAction = "diagnostics";
    internal const string PlatformsAction = "platforms";
    internal const string WifiAction = "wifi";
    internal const string FleetAction = "fleet";
    internal const string RevisionsAction = "revisions";
    internal const string ReportsAction = "reports";

    private const string Unavailable = "Нет данных";
    private readonly Func<Snapshot> snapshot;
    private readonly Func<IReadOnlyList<Client>> clients;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly TextBlock routerIdentity = Label(Unavailable);
    private readonly TextBlock routerMetrics = Label(Unavailable);
    private readonly TextBlock clientMetrics = Label(Unavailable);
    private readonly TextBlock processMetrics = Label(Unavailable);
    private readonly TextBlock navigationStatus = Label("");
    private (long Timestamp, TimeSpan Cpu)? previousProcess;

    internal WorkspaceHub(Func<Snapshot> snapshot, Func<IReadOnlyList<Client>> clients,
        IReadOnlyDictionary<string, Action> actions)
    {
        this.snapshot = snapshot;
        this.clients = clients;
        Title = "Центр управления сетью";
        Width = 900;
        Height = 620;
        MinWidth = 540;
        MinHeight = 430;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var refresh = new Button { Content = "Обновить сводку", Margin = new(0, 0, 0, 8) };
        refresh.Click += (_, _) => RefreshSummary();
        var header = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(refresh, Dock.Right);
        header.Children.Add(refresh);
        header.Children.Add(Heading(Title, 28, AutomationHeadingLevel.Level1));

        var navigation = new WrapPanel { Margin = new(0, 7, 0, 0) };
        AddAction(MapAction, "Карта сети");
        AddAction(HistoryAction, "История сети");
        AddAction(ClientsAction, "Клиенты");
        AddAction(DiagnosticsAction, "Диагностика");
        AddAction(PlatformsAction, "Возможности платформ", optional: true);
        AddAction(WifiAction, "Wi-Fi и качество связи", optional: true);
        AddAction(FleetAction, "Роутеры", optional: true);
        AddAction(RevisionsAction, "Версии конфигурации", optional: true);
        AddAction(ReportsAction, "Отчёты", optional: true);
        AutomationProperties.SetLiveSetting(navigationStatus, AutomationLiveSetting.Polite);

        var body = new StackPanel
        {
            MaxWidth = 1040, Margin = new(20),
            Children =
            {
                header,
                Section("Сеть", routerIdentity, routerMetrics, clientMetrics),
                Section("Инструменты", navigation, navigationStatus),
                Section("Процесс FlintBox", processMetrics)
            }
        };
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        Loaded += (_, _) =>
        {
            RefreshSummary();
            SampleProcess();
            timer.Start();
        };
        timer.Tick += (_, _) => SampleProcess();
        Closed += (_, _) =>
        {
            timer.Stop();
            previousProcess = null;
        };

        void AddAction(string key, string title, bool optional = false)
        {
            actions.TryGetValue(key, out var open);
            if (open is null && optional) return;
            var button = new Button { Content = title, Margin = new(0, 0, 8, 8), IsEnabled = open is not null };
            if (open is not null) button.Click += (_, _) => Navigate(open, title);
            else
            {
                string reason = UiLanguage.Text("В этом сеансе раздел недоступен.");
                button.ToolTip = reason;
                ToolTipService.SetShowOnDisabled(button, true);
                AutomationProperties.SetHelpText(button, reason);
            }
            navigation.Children.Add(button);
        }
    }

    private static TextBlock Label(string text) => new() { Text = UiLanguage.Text(text), TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) };

    private static TextBlock Heading(string text, double size, AutomationHeadingLevel level)
    {
        var heading = Label(text);
        heading.FontSize = size;
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, level);
        return heading;
    }

    private static Border Section(string title, params UIElement[] elements)
    {
        var children = new StackPanel();
        children.Children.Add(Heading(title, 18, AutomationHeadingLevel.Level2));
        foreach (var element in elements) children.Children.Add(element);
        return new Border
        {
            Margin = new(0, 12, 0, 0), Padding = new(16), CornerRadius = new(10),
            BorderThickness = new(1), BorderBrush = FlintAppearance.ColorBrush("Border"),
            Background = FlintAppearance.ColorBrush("Panel"), Child = children
        };
    }

    private void Navigate(Action open, string title)
    {
        navigationStatus.Text = "";
        try { open(); }
        catch (Exception) { navigationStatus.Text = UiLanguage.IsEnglish ? $"Could not open {UiLanguage.Text(title)}." : $"Не удалось открыть «{title}»."; }
    }

    private void RefreshSummary()
    {
        Snapshot? current;
        try { current = snapshot(); }
        catch (Exception) { current = null; }
        if (current is null)
        {
            routerIdentity.Text = UiLanguage.Text("Показатели роутера недоступны.");
            routerMetrics.Text = "";
        }
        else
        {
            routerIdentity.Text = UiLanguage.IsEnglish ?
                $"{ShowValue(current.Model)} · firmware {ShowValue(current.Firmware)} · kernel {ShowValue(current.Kernel)}" :
                $"{ShowValue(current.Model)} · прошивка {ShowValue(current.Firmware)} · ядро {ShowValue(current.Kernel)}";
            routerMetrics.Text = UiLanguage.IsEnglish ?
                $"Router CPU — {FormatCpu(current.Cpu)} · RAM — {RouterRam(current.RamUsed, current.RamTotal)} · interfaces — {current.Interfaces.Count}" :
                $"CPU роутера — {FormatCpu(current.Cpu)} · RAM — {RouterRam(current.RamUsed, current.RamTotal)} · интерфейсы — {current.Interfaces.Count}";
        }

        try { clientMetrics.Text = ClientSummary(clients()); }
        catch (Exception) { clientMetrics.Text = UiLanguage.Text("Данные о клиентах недоступны."); }
    }

    private static string ShowValue(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string ClientSummary(IReadOnlyList<Client>? list)
    {
        if (list is null || list.Count == 0) return UiLanguage.Text("Нет наблюдений о клиентах.");
        int confirmed = list.Count(client => client.Status is "В сети" or "Подключён по Wi-Fi");
        if (UiLanguage.IsEnglish) return $"Clients — {list.Count} · confirmed — {confirmed}";
        return $"Клиенты в сводке — {list.Count} · подтверждены — {confirmed}";
    }

    private static string FormatCpu(double? percent) => percent is >= 0 and <= 100 ? $"{percent:N1} %" : "—";

    private static string RouterRam(double used, double total) =>
        double.IsFinite(total) && total > 0 && used >= 0 && used <= total ? (UiLanguage.IsEnglish ? $"{used:N0} of {total:N0} MiB" : $"{used:N0} из {total:N0} МиБ") : "—";

    private static double? ProcessCpu(TimeSpan cpu, TimeSpan elapsed, int processors) =>
        cpu >= TimeSpan.Zero && elapsed > TimeSpan.Zero && processors > 0
            ? Math.Min(100, 100 * cpu.TotalSeconds / elapsed.TotalSeconds / processors) : null;

    private void SampleProcess()
    {
        if (WindowState == WindowState.Minimized)
        {
            previousProcess = null;
            return;
        }
        try
        {
            using var process = Process.GetCurrentProcess();
            TimeSpan cpu = process.TotalProcessorTime;
            long now = Stopwatch.GetTimestamp();
            double? percent = previousProcess is { } previous
                ? ProcessCpu(cpu - previous.Cpu, Stopwatch.GetElapsedTime(previous.Timestamp, now), Environment.ProcessorCount) : null;
            processMetrics.Text = UiLanguage.IsEnglish ?
                $"CPU — {FormatCpu(percent)} · RAM, working set — {process.WorkingSet64 / 1048576d:N1} MiB" :
                $"CPU — {FormatCpu(percent)} · RAM, рабочий набор — {process.WorkingSet64 / 1048576d:N1} МиБ";
            previousProcess = (now, cpu);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            previousProcess = null;
            processMetrics.Text = UiLanguage.Text("Метрики процесса недоступны.");
        }
    }

    internal static void CheckOffline()
    {
        CheckProfileRoundTrip();
        int map = 0, clientsOpened = 0;
        bool clientsMissing = false;
        var known = new Client("Клиент", "192.0.2.4", "02:00:00:00:00:01", "В сети", "—", "—", "—",
            null, null, null, null, null, false);
        var lease = known with { Mac = "02:00:00:00:00:02", Status = "Аренда DHCP" };
        var routes = new Dictionary<string, Action>
        {
            [MapAction] = () => map++,
            [ClientsAction] = () => clientsOpened++,
            [DiagnosticsAction] = () => throw new InvalidOperationException("private error details")
        };
        bool routerMissing = true;
        var sample = new Snapshot("Test board", "test", "test", 100, 25, 50, 100, 10, 100,
            false, "—", "—", "—", [], [known, lease]);
        var hub = new WorkspaceHub(() => routerMissing ? throw new InvalidOperationException("private source details") : sample,
            () => clientsMissing ? throw new InvalidOperationException() : [known, lease], routes);
        try
        {
            var content = (ScrollViewer)hub.Content;
            var body = (StackPanel)content.Content;
            var navigation = (WrapPanel)((StackPanel)((Border)body.Children[2]).Child).Children[1];
            var buttons = navigation.Children.OfType<Button>().ToArray();
            Check(buttons.Length == 4 && !buttons[1].IsEnabled, "missing route is disabled");
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            buttons[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            buttons[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(map == 1 && clientsOpened == 1 && hub.navigationStatus.Text == "Не удалось открыть «Диагностика».",
                "route dispatch and failure");
            hub.RefreshSummary();
            Check(hub.routerIdentity.Text == "Показатели роутера недоступны." && hub.routerMetrics.Text.Length == 0 &&
                hub.clientMetrics.Text.EndsWith("подтверждены — 1", StringComparison.Ordinal), "independent data and DHCP lease");
            clientsMissing = true;
            hub.RefreshSummary();
            Check(hub.clientMetrics.Text == "Данные о клиентах недоступны.", "stale client count cleared");
            Check(ProcessCpu(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), 2) == 25 &&
                ProcessCpu(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), 2) == 100 &&
                ProcessCpu(TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(1), 2) is null &&
                ProcessCpu(TimeSpan.Zero, TimeSpan.Zero, 1) is null && FormatCpu(double.NaN) == "—" &&
                RouterRam(1024, 512) == "—", "CPU and RAM validity");
            using(var process=System.Diagnostics.Process.GetCurrentProcess())
            {
                var timer=System.Diagnostics.Stopwatch.StartNew();
                var initial=process.TotalProcessorTime;
                long start=process.WorkingSet64;
                int count=Environment.GetEnvironmentVariable("FLINTBOX_EXTENDED_QA")=="1" ? 131072 : 4096;
                for(int i=0;i<count;i++)
                {
                    clientsMissing=i%16==0;
                    routerMissing=i%13==0;
                    hub.RefreshSummary();
                    Check(routerMissing ? hub.routerMetrics.Text.Length==0 :
                        hub.routerIdentity.Text.StartsWith("Test board", StringComparison.Ordinal) &&
                        hub.routerMetrics.Text.Contains("RAM",StringComparison.Ordinal), "router outage or recovery");
                    Check(clientsMissing ? hub.clientMetrics.Text=="Данные о клиентах недоступны." :
                        hub.clientMetrics.Text.EndsWith("подтверждены — 1",StringComparison.Ordinal), "client outage or recovery");
                    if((i%64)==0)hub.SampleProcess();
                }
                process.Refresh();
                Check(hub.clientMetrics.Text.EndsWith("подтверждены — 1",StringComparison.Ordinal),"recovery after client source failure");
                Console.WriteLine($"NW10 iterations={count} elapsedMs={timer.ElapsedMilliseconds} cpuMs={(long)(process.TotalProcessorTime-initial).TotalMilliseconds} workingSetStart={start} workingSetEnd={process.WorkingSet64}");
            }
            hub.SampleProcess();
            Check(hub.previousProcess is null || hub.processMetrics.Text.Contains("МиБ", StringComparison.Ordinal), "process sample");
            content.Measure(new Size(740, 520));
            content.Arrange(new Rect(0, 0, 740, 520));
        }
        finally { hub.Close(); }
        Check(!hub.timer.IsEnabled && hub.previousProcess is null, "sampler released on close");
    }

    private static void CheckProfileRoundTrip()
    {
        var temp=System.IO.Directory.CreateTempSubdirectory("FlintBox-Migration-");
        var file=System.IO.Path.Combine(temp.FullName,"profiles.json");
        try
        {
            // Previous schema. No real login, secret, host key or device data.
            var fixture=new { Items=new[]{new {Address="192.0.2.1",Login="fixture",Key="",Seconds=5,
                Name="Fixture",PasswordMode=true,Port=22}},Selected=0,Auto=false };
            System.IO.File.WriteAllText(file,System.Text.Json.JsonSerializer.Serialize(fixture));
            var before=Profiles.Load(temp.FullName);
            Check(before.Items.Count==1 && !before.Auto && before.Selected==0 && before.Items[0].AccessPoint==null &&
                before.Items[0].PinnedHostKey==null && before.Items[0].Secret==null,"single-router migration");
            before.Save(temp.FullName);
            var after=Profiles.Load(temp.FullName);
            Check(after.Items.Single()==before.Items.Single()&&!after.Auto,"profile round trip");
            System.IO.File.WriteAllText(file,"{");
            try{Profiles.Load(temp.FullName);throw new InvalidOperationException("Damaged profile accepted");}
            catch(System.IO.IOException){}
        }
        finally { System.IO.File.Delete(file);temp.Delete(false); }
    }

    private static void Check(bool success, string scenario)
    {
        if (!success) throw new InvalidOperationException("Workspace hub fixture failed: " + scenario);
    }
}
