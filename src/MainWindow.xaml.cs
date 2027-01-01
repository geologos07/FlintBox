// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Globalization;
using System.Reflection;


namespace FlintBox;

public partial class MainWindow : Window
{
    internal static string BuildNumber { get; } = typeof(MainWindow).Assembly.GetName().Version!.ToString(3) +
        (typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Contains("-dev", StringComparison.Ordinal) == true ? "-dev" : "") + " Public";
    static Brush ColorOf(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
    static readonly Brush Aqua=ColorOf("#58E3C2"), Muted=ColorOf("#A0B1C9"), Gold=ColorOf("#F6C470");
    readonly string[] pages=["Обзор","Интерфейсы","Клиенты","Система","Подключение"];
    readonly DispatcherTimer timer=new();
    readonly CancellationTokenSource lifetime=new();
    readonly List<(TextBlock Value,TextBlock Detail,Border Bar)> cards=[];
    readonly Dictionary<string,TextBlock> factValues=[];
    readonly List<(double Rx,double Tx)> samples=[];
    Profile profile; DeviceMonitor? session;
    bool reconnect;
    Snapshot? data;
    Telemetry parser=new();
    bool busy,paused,failed,deviceOperation;
    static bool Observation => LocalObservation.BlockReason() is not null;
    int page;

    [STAThread]
    public static int Main(string[] args)
    {
        if(Environment.GetEnvironmentVariable(AskPass.Variable) is string pipe)return AskPass.Reply(pipe,args);
        CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("ru-RU");
        if (UpdateCenter.RunSwitch(args)) return Environment.ExitCode;
        var app=new Application();
        FlintAppearance.Install(app);
        if (args is ["--verify-offline"]) return VerifyOffline();
        bool pairCheck=args.Length==2 && args[0]=="--verify-pair";
        if(pairCheck || (args.Length>0 && args[0]=="--verify"))
        {
            try
            {
                if(args.Length==2 && !pairCheck)
                {
                    var login=new LoginWindow(false);
                    foreach(var method in new[]{"ByKey","ByPassword"})
                    {
                        ((RadioButton)login.FindName(method)).IsChecked=true;
                        var form=(FrameworkElement)login.Content;
                        form.Measure(new Size(854,625));form.Arrange(new Rect(0,0,854,625));
                        login.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));
                        form.UpdateLayout();
                        var shot=new RenderTargetBitmap(854,625,96,96,PixelFormats.Pbgra32);
                        shot.Render(form);
                        var image=new PngBitmapEncoder();image.Frames.Add(BitmapFrame.Create(shot));
                        using var preview=File.Create(Path.Combine(args[1],method+".png"));
                        image.Save(preview);
                    }
                }
                var prefs=Profiles.Load(pairCheck ? args[1] : null);
                var p=prefs.Selected<0?Profile.Default:prefs.Items[prefs.Selected];
                var ready=Task.Run(()=>DeviceOperations.For(p).OpenMonitor(p.PasswordMode?p.ReadPassword():null,CancellationToken.None)).GetAwaiter().GetResult();
                using var monitor=ready.Session;
                var parser=new Telemetry();
                var window=new MainWindow(p,monitor,parser,parser.Parse(ready.Raw));
                window.ObserveMemory(ready.Raw);
                if(pairCheck && p.AccessPoint==null) throw new IOException("Не задан профиль MikroTik.");
                for(int i=1;i<(args.Length==2 && !pairCheck?7:2);i++)
                {
                    Thread.Sleep(1100);
                    var sample=window.parser.Parse(Task.Run(()=>monitor.Read(CancellationToken.None)).GetAwaiter().GetResult());
                    if(p.AccessPoint is { } ap)
                    {
                        var mt = ap.Connection;
                        window.stations = Task.Run(() => DeviceOperations.ReadAccessPoint(ap, mt.PasswordMode ? mt.ReadPassword() : null,
                            CancellationToken.None)).GetAwaiter().GetResult();
                    }
                    window.Display(sample);
                }
                var d=window.data!;
                if(d.Cpu==null || d.Interfaces.All(l=>l.Rx==null)) return 2;
                for(int i=0;i<window.pages.Length;i++)
                {
                    window.Navigate(i);
                    var root=(FrameworkElement)window.Content;
                    root.Measure(new Size(1190,755)); root.Arrange(new Rect(0,0,1190,755)); root.UpdateLayout();
                    window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));
                    root.UpdateLayout();
                    if(args.Length==2 && !pairCheck)
                    {
                        var bitmap=new RenderTargetBitmap(1190,755,96,96,PixelFormats.Pbgra32);
                        bitmap.Render(root);
                        var png=new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
                        using var file=File.Create(Path.Combine(args[1],$"view-{i}.png")); png.Save(file);
                    }
                }
                if (window.merged.Select(c=>c.Mac).Distinct().Count()!=window.merged.Count) return 3;
                window.Navigate(2);
                foreach(var c in window.merged)
                {
                    window.Dashboard.Query.Text=c.Name;
                    if(window.Dashboard.RowCount==0) return 4;
                }
                window.Dashboard.Query.Text="";
                if(window.Dashboard.RowCount!=window.Summary.Items.Count || window.Dashboard.RowCount!=window.merged.Count) return 5;
                if(pairCheck)
                {
                    var current = window.stations!;
                    window.stations = null;
                    window.RenderClients();
                    if(window.merged.Any(c => c.AccessPoint=="MikroTik AP" ||
                        (!Registered(c) && (c.Signal!="—" || c.RxMbps!=null || c.TxMbps!=null)))) return 6;
                    window.stations = current;
                    window.failed = true;
                    window.RenderClients();
                    if(window.merged.Count!=current.Count || window.merged.Any(c=>c.AccessPoint=="Flint 2")) return 7;
                    window.failed = false;
                    window.RenderClients();
                    foreach(var apClient in current)
                    {
                        var row=window.merged.Single(c=>c.Mac==apClient.Mac);
                        if(row.AccessPoint=="MikroTik AP" &&
                            (row.Signal!=apClient.Signal || row.RxMbps!=apClient.RxMbps || row.TxMbps!=apClient.TxMbps)) return 8;
                    }
                    Console.WriteLine("Simulated source loss and recovery OK");
                }
                Console.WriteLine($"Merged={window.merged.Count}, aliases={d.Aliases.Count}, Flint Wi-Fi={window.merged.Count(c=>c.AccessPoint=="Flint 2")}, MikroTik={window.stations?.Count}, complete AP metrics={window.stations?.Count(c=>c.Signal!="—" && c.RxMbps!=null && c.TxMbps!=null)}");
                Console.WriteLine($"OK {d.Model}, {d.Firmware}, CPU {d.Cpu:F1}%, {d.Interfaces.Count} interfaces, {d.Clients.Count} clients");
                return 0;
            }
            catch(Exception e){Console.Error.WriteLine(e.ToString()); return 1;}
        }
        UiLanguage.Install();
        UpdateCenter.StartAutomatic(app);
        int code=app.Run(new LoginWindow(allowAuto: !args.Contains("--no-auto")));
        UpdateCenter.FinishAutomatic(code);
        return code;
    }

    private static int VerifyOffline()
    {
        // Tests pump the dispatcher after disposing hidden windows.
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        PlatformChecks.CheckOffline();
        Router.CheckPlatformTransport();
        BasicMonitorWindow.CheckOffline();
        Console.WriteLine("PASS GL.iNet profiles, isolation, service data and hardware gates");
        OpenWrtSettings.CheckOffline();
        OpenWrtChecks.CheckOffline();
        OpenWrtWindow.CheckOffline();
        // The helper has already verified the full inventory. Avoid a second backup,
        // performance benchmarks and test-only stress workloads during real installation.
        if (!UpdateCenter.IsSwitchProbe) CheckWorkspace();
        Console.WriteLine("PASS OpenWrt settings and WPF approval flow");
        Console.WriteLine("PASS platform selection, transport and basic dashboard");
        LoginWindow.CheckOffline();
        HostTrustDialog.CheckOffline();
        CheckClientKindPicker();
        var parser = new Telemetry();
        var sample = parser.Parse("""
            model GL-MT6000
            firmware offline
            kernel test
            uptime 500
            cpu 2 3 4 5
            ram 1024 512
            disk 1024 300
            ipv6 0
            wan -
            lan -
            ssid test
            """);
        // No Show(), Loaded handlers, credentials or SSH sessions in this mode.
        var setup = new FirstSetupWindow();
        var setupRoot = (FrameworkElement)setup.Content;
        setupRoot.Measure(new Size(580,620));
        setupRoot.Arrange(new Rect(0,0,580,620));
        setupRoot.UpdateLayout();
        if (setup.Probe.IsEnabled || setup.PasswordForm.Visibility != Visibility.Collapsed ||
            setup.Https.IsChecked != true || setup.ZoneChoice.SelectedIndex != -1 || setup.LanguageChoice.SelectedValue as string != "ru") return 45;
        setup.Trust.IsChecked=true;
        if(!setup.Probe.IsEnabled) return 46;
        setup.Close();
        Console.WriteLine("First setup WPF defaults and consent OK");
        var window = new MainWindow(Profile.Default,(DeviceMonitor?)null,parser,sample);
        if (window.OptionalPoint.IsExpanded || window.ApByPassword.IsChecked != true ||
            window.ApIp.Text.Length != 0 || window.ApLogin.Text.Length != 0) return 85;
        if (UpdateCenter.IsSwitchProbe)
        {
            try
            {
                var view = (FrameworkElement)window.Content;
                var area = new Size(1280, 800);
                view.Measure(area);
                view.Arrange(new Rect(area));
                return view.ActualWidth > 0 && view.ActualHeight > 0 ? 0 : 33;
            }
            finally { window.Close(); }
        }
        DesktopNotification.CheckOffline();
        window.CheckStorageOffline();
        AdminBackup.CheckOffline();
        MemoryWindow.CheckOffline();
        LiveRowChecks.Check();
        if (sample.FlintRegistrationsVerified) return 81;
        const string radios = "model GL-MT6000\nfirmware offline\nkernel test\nuptime 500\ncpu 2 3 4 5\nram 1024 512\ndisk 1024 300\nipv6 0\nwan -\nlan -\nssid test\ntopology_assoc_ra0 ok\n";
        var radioParser = new Telemetry();
        if (radioParser.Parse(radios).FlintRegistrationsVerified ||
            !radioParser.Parse(radios+"topology_assoc_rax0 ok\n").FlintRegistrationsVerified ||
            radioParser.Parse(radios).FlintRegistrationsVerified) return 82;
        window.CheckTopologyOffline();
        window.CheckAccessAuditOffline();
        if(window.WindowState!=WindowState.Maximized) throw new InvalidOperationException("Main window must start maximized");
        window.Dashboard.CheckOffline();
        var root=(FrameworkElement)window.Content;
        root.Measure(new Size(1000,690));
        root.Arrange(new Rect(0,0,1000,690));
        root.UpdateLayout();
        if (window.Nav.Children.Count != 5 || window.Metrics.Children.Count != 3 ||
            window.Home.Visibility != Visibility.Visible || window.Summary.ActualHeight <= 0)
            throw new InvalidOperationException("Обзор должен показывать показатели устройства и клиентов.");
        var aboutBounds = window.AboutButton.TransformToAncestor(root)
            .TransformBounds(new Rect(window.AboutButton.RenderSize));
        if (!window.AboutButton.IsEnabled || !window.AboutButton.Focusable || aboutBounds.Width <= 0 || aboutBounds.Height <= 0 ||
            aboutBounds.Bottom > window.SidebarFooter.TransformToAncestor(root).Transform(new Point(0, 0)).Y)
            throw new InvalidOperationException("Кнопка «О программе» недоступна.");
        AboutWindow.CheckOffline();
        foreach(var page in new Window[]{
            new AdminWindow(Profile.Default,(out string? secret)=>{secret=null;return true;},()=>false,()=>false),
            new WifiQr("offline"),
            new JournalWindow(Profile.Default,()=>null,CancellationToken.None,true),
            new TerminalWindow(Profile.Default,1,CancellationToken.None,_=>(false,null),_=>{})})
        {
            var content=(FrameworkElement)page.Content;
            content.Measure(new Size(page.Width,page.Height));
            content.Arrange(new Rect(0,0,page.Width,page.Height));
            content.UpdateLayout();
            if(content.ActualWidth<=0) return 33;
        }
        if(!WifiQr.Check())return 41;
        FamilyWindow.CheckOffline();
        FlintMessageBox.CheckOffline();
        FlintAppearance.CheckOffline();
        if(!JournalWindow.Check())return 42;
        if(!VtView.Check())return 43;
        window.Navigate(1);
        if (!EthernetWindow.CheckLayout(window)) return 44;
        Console.WriteLine("Ethernet WPF OK");
        var testProfile=Profile.Default;
        var testCaps=DeviceCapabilities.Unknown with
        {
            Discovered=true, Firmware="4.11.5", Board="glinet,gl-mt6000", Uid=0,
            VendorRead=true, VendorObjects="gl-mesh", ConfigReadable=true
        };
        DeviceOperations.Remember(testProfile,testCaps);
        if (!DeviceOperations.For(testProfile).Features.SupportedPlatform ||
            DeviceOperations.For(testProfile with { }).Features.Discovered) return 45;
        window.Navigate(4);
        window.Display(sample with { Capabilities=testCaps });
        root.UpdateLayout();
        if (window.ServicePanel.Visibility!=Visibility.Visible || !window.DeviceMethods.Text.Contains("gl-mesh")) return 46;
        window.Display(sample);
        if (window.ServicePanel.Visibility!=Visibility.Collapsed) return 47;
        Console.WriteLine("Hybrid profile isolation and service visibility OK");
        Console.WriteLine("Offline WPF layout, journal and terminal OK");
        return 0;
    }

    public MainWindow(Profile p,Router? router,Telemetry telemetry,Snapshot initial)
        : this(p, router is null ? null : new DeviceMonitor(router), telemetry, initial) { }

    internal MainWindow(Profile p,DeviceMonitor? monitor,Telemetry telemetry,Snapshot initial)
    {
        InitializeComponent();
        Title = $"FlintBox   •   {BuildNumber}";
        profile=p;session=monitor;parser=telemetry;
        Address.Text=p.Address;
        SessionInfo.Text=$"{p.Name}\n{p.Login}@{p.Address}:{p.Port}\n{(p.PasswordMode?"Пароль":"SSH-ключ")}\nИнтервал опроса   {p.Seconds} с";
        var glyphs=new[]{"\uE80F","\uE839","\uE716","\uE950","\uE713"};
        for(var i=0;i<pages.Length;i++)
        {
            var n=i;
            var line=new StackPanel{Orientation=Orientation.Horizontal};
            line.Children.Add(new TextBlock{Text=glyphs[i],FontFamily=new FontFamily("Segoe MDL2 Assets"),FontSize=17,Margin=new Thickness(0,1,13,0)});
            line.Children.Add(new TextBlock{Text=pages[i],FontWeight=FontWeights.SemiBold});
            var btn=new Button{Content=line,Margin=new Thickness(0,3,0,3),Padding=new Thickness(13,9,4,9),HorizontalContentAlignment=HorizontalAlignment.Left};
            btn.Click+=(_,_)=>Navigate(n); Nav.Children.Add(btn);
        }
        foreach(var label in new[]{"Процессор","Память","Хранилище"})
        {
            var box=new StackPanel();
            box.Children.Add(new TextBlock{Text=label,Foreground=Muted,FontSize=13});
            var v=new TextBlock{Text="—",FontSize=23,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,1,0,1)};
            var detail=new TextBlock{Text="Ожидание",Foreground=Muted,FontSize=12};
            var bar=new Border{Background=Aqua,CornerRadius=new CornerRadius(2),RenderTransform=new ScaleTransform(0,1)};
            box.Children.Add(v); box.Children.Add(detail);
            box.Children.Add(new Border{Height=4,Background=ColorOf("#29384C"),CornerRadius=new CornerRadius(2),Margin=new Thickness(0,10,0,0),Child=bar});
            Metrics.Children.Add(new Border{Style=(Style)FindResource("Panel"),Padding=new Thickness(15,13,15,10),Margin=new Thickness(5,0,5,0),Child=box});
            cards.Add((v,detail,bar));
        }
        ((FrameworkElement)Content).SizeChanged+=(_,e)=>
        {
            bool compact=e.NewSize.Width<1100;
            SidebarWidth.Width=new GridLength(compact?188:212);
            MainPanel.Margin=compact?new Thickness(14,18,14,12):new Thickness(26,22,26,16);
            ResizeClients(Summary,compact);
        };
        ClientCols(Summary);
        Summary.SelectedValuePath="Value.Mac";
        Closing += (_,e) => { if (deviceOperation) e.Cancel=true; };
        UpdateCenter.Track(this,UpdateNotice,()=>deviceOperation);
        InitActivity(); InitDashboard(); InitStorage(); InitPoint(); InitWorkspace(); Navigate(0); Display(initial);
        timer.Interval=TimeSpan.FromSeconds(profile.Seconds);
        timer.Tick+=async (_,_)=>await Poll();
        Loaded+=(_,_)=>timer.Start();
        Closed+=(_,_)=>{timer.Stop();lifetime.Cancel();session?.Dispose();LanHostPin.ClearSessionFiles();};
    }

    void Navigate(int n)
    {
        page=n;
        Heading.Text=pages[n];
        for(int i=0;i<Nav.Children.Count;i++)
        {
            var b=(Button)Nav.Children[i];
            b.Background=i==n?(Brush)FindResource("Flint.Selection"):Brushes.Transparent;
            b.Foreground=i==n?Aqua:Muted;
        }
        Home.Visibility=ShowIf(n==0);
        ListPage.Visibility=ShowIf(n==1);
        Dashboard.Visibility=ShowIf(n==2);
        if(n!=2)ClearDashboard();
        Details.Visibility=ShowIf(n==3); Options.Visibility=ShowIf(n==4);
        Rows.RowHeight=39;
        Rows.SelectedValuePath="Value.Name";
        PortButton.Visibility=ShowIf(n==1);
        Search.Text="";
        if(n==1 && Rows.Columns.Count==0)
        {
            Cols(Rows,("Интерфейс","Name",1.15),("Состояние","State",1.1),("Адрес","Address",1.65),("Вход","Rx",1.2),("Выход","Tx",1.2),("Принято","TotalIn",1.12),("Передано","TotalOut",1.12));
            Hint.Text="Двойной щелчок по строке открывает диагностику. Скорость рассчитана между опросами, объёмы — с момента запуска интерфейса.";
        }
        if(n==2) PollDashboard();
        FillRows();
    }

    static Visibility ShowIf(bool condition)=> condition?Visibility.Visible:Visibility.Collapsed;
    static void Cols(DataGrid grid,params (string Title,string Key,double Size)[] columns)
    {
        foreach(var c in columns)
        {
            double min=c.Key switch {"Mac"=>155,"Ip"=>119,"Address"=>148,"Status"=>157,"Band" or "Signal"=>85,"Rx" or "Tx"=>111,_=>96};
            grid.Columns.Add(new DataGridTextColumn{Header=c.Title,Binding=new Binding("Value."+c.Key),Width=new DataGridLength(c.Size,DataGridLengthUnitType.Star),MinWidth=min});
        }
    }
    void ClientCols(DataGrid grid)
    {
        grid.RowHeight=grid==Summary?50:56;
        void Pair(string header,string template,string sort,int min,double weight)
        {
            grid.Columns.Add(new DataGridTemplateColumn {
                Header=header,CellTemplate=(DataTemplate)FindResource(template+"Cell"),
                SortMemberPath="Value."+sort,MinWidth=min,Width=new DataGridLength(weight,DataGridLengthUnitType.Star)
            });
        }
        Pair("Устройство / MAC","Device","Name",144,1.9);
        Pair("IPv4 / Статус","Network","Ip",132,1.5);
        Pair("Точка доступа","Point","AccessPoint",119,1.35);
        Pair("Стандарт","Standard","Standard",78,1);
        Pair("Частота","Frequency","FrequencyMHz",84,1.05);
        grid.Columns.Add(new DataGridTextColumn{Header="Канал",Binding=new Binding("Value.ChannelText"),
            SortMemberPath="Value.Channel",MinWidth=56,Width=new DataGridLength(.7,DataGridLengthUnitType.Star)});
        Pair("Ширина","Width","WidthMHz",80,1);
        Pair("RX, Мбит/с","Rx","RxMbps",86,1);
        Pair("TX, Мбит/с","Tx","TxMbps",86,1);
        ResizeClients(grid,SidebarWidth.Width.Value<200);
    }
    static void ResizeClients(DataGrid grid,bool compact)
    {
        if(grid.Columns.Count!=9)return;
        for(int i=7;i<9;i++)
        {
            grid.Columns[i].MinWidth=compact?56:86;
            grid.Columns[i].Header=(i==7?"RX":"TX")+(compact?"":", Мбит/с");
        }
    }
    string Rate(double? v)=>v==null?"—":bytesMode?$"{v/1048576:N3} МиБ/с":v>=125000?$"{v*8/1e6:N2} Мбит/с":$"{v*8/1000:N1} Кбит/с";
    string SizeText(double mib)=>!bytesMode?$"{mib/1024:N1} ГиБ":$"{mib:N0} МиБ";
    static string UptimeText(double seconds)
    {
        var t=TimeSpan.FromSeconds(seconds);
        return $"{t.Days} д {t.Hours:00} ч {t.Minutes:00} мин";
    }
    void RefreshSummary()=>LiveRows.Sync(Summary, merged.Select(c=>new {
        c.Name,c.Ip,c.Mac,c.Status,c.AccessPoint,c.Standard,c.FrequencyMHz,c.Channel,c.WidthMHz,c.RxMbps,c.TxMbps,
        Band=c.Band=="—"?"":c.Band.Replace('.',',')+" ГГц",
        Signal=c.Signal=="—"?"":c.Signal+" dBm",
        Frequency=c.FrequencyMHz is int f?$"{f} МГц":"—",
        ChannelText=c.Channel?.ToString()??"—",
        WidthText=c.WidthMHz is int w?$"{w} МГц"+(c.RadioWidthOnly?"*":""):"—",
        WidthTip=c.RadioWidthOnly?"Ширина радиоканала точки доступа":c.WidthMHz!=null?"Ширина по данным RX/TX клиента":null,
        RadioRx=c.RxMbps?.ToString("0.#")??"—",RadioTx=c.TxMbps?.ToString("0.#")??"—",
        Tone=Registered(c)||c.Status=="В сети"?Aqua:Muted,
        Explanation=c.Status switch {
            "Только DHCP"=>"Адрес выдан. Сейчас подключение устройства не подтверждено.",
            "Сосед"=>"Устройство есть в кэше соседей. Активность не подтверждена.",
            "В сети"=>"Устройство доступно по IPv4.",
            _=>c.Status
        }
    }),row=>row.Mac);
    static string State(string s)=>s switch {"up"=>"Активен","down"=>"Отключён","lowerlayerdown"=>"Нет связи","unknown"=>"Неизвестно",_=>s};
    void FillRows()
    {
        if(page==2){ DrawDashboard(); return; }
        if(page!=1)return;
        var q=Search.Text.Trim();
        bool Match(string s)=>s.Contains(q,StringComparison.OrdinalIgnoreCase);
        var links=data?.Interfaces??[];
        var list=links.Where(l=>Match($"{l.Name} {l.Address} {State(l.Status)}")).OrderByDescending(l=>l.Status=="up").ThenBy(l=>l.Name,StringComparer.Ordinal).Select(l=>new{l.Name,State=State(l.Status),l.Address,Rx=Rate(l.Rx),Tx=Rate(l.Tx),TotalIn=SizeText(l.Received/1048576d),TotalOut=SizeText(l.Sent/1048576d)}).ToArray();
        LiveRows.Sync(Rows,list,row=>row.Name);
        Count.Text=$"Записей  {list.Length}";
        NoRows.Visibility=ShowIf(list.Length==0);
    }
    void Card(int i,string text,string sub,double level,Brush color)
    {
        var c=cards[i]; c.Value.Text=text;c.Detail.Text=sub;c.Bar.Background=color;
        c.Bar.RenderTransform=new ScaleTransform(Math.Clamp(level,0,1),1);
    }
    void Display(Snapshot d)
    {
        if(data!=null && d.Uptime<data.Uptime) samples.Clear();
        data=d;
        if (session != null) DeviceOperations.Remember(profile, d.Capabilities);
        DeviceMethods.Text=ConnectionMethods(d.Capabilities);
        ServicePanel.Visibility=ShowIf(d.Capabilities.Route(DeviceOperation.Vendor)==DeviceAccess.VendorUbus);
        Model.Text=d.Model; Version.Text=$"FlintBox {BuildNumber}   /   GL {d.Firmware}";
        Sub.Text=$"{d.Ssid}    ·    В работе {UptimeText(d.Uptime)}";
        var blue=ColorOf("#7CA9FF");
        Card(0,d.Cpu.HasValue?$"{d.Cpu:N1} %":"—",d.Cpu.HasValue?"Загрузка CPU":"Нужен второй опрос",(d.Cpu??0)/100,Aqua);
        Card(1,$"{100*d.RamUsed/d.RamTotal:N0} %",$"{d.RamUsed:N0} из {d.RamTotal:N0} МиБ",d.RamUsed/d.RamTotal,blue);
        Card(2,$"{100*d.DiskUsed/d.DiskTotal:N0} %",$"{d.DiskUsed/1024:N2} из {d.DiskTotal/1024:N1} ГиБ",d.DiskUsed/d.DiskTotal,ColorOf("#BEA1FF"));
        failed=false;
        var wan=d.Interfaces.FirstOrDefault(l=>l.Address.Split('/')[0]==d.Wan&&d.Wan!="-");
        if(wan is {Rx:double rx, Tx:double tx})
        {
            samples.Add((rx,tx)); if(samples.Count>60)samples.RemoveAt(0);
        }
        else samples.Clear();
        Chart.Samples=samples; Chart.InvalidateVisual();
        Speed.Text=$"↓ {Rate(wan?.Rx)}     ↑ {Rate(wan?.Tx)}";
        Period.Text=$"{wan?.Name??"Нет WAN"}    ·    {samples.Count} из 60 замеров";
        RenderClients();
        StoreTrend(d);
        PollDashboard();
        if(Facts.Children.Count==0) SetupTools();
        DisplayUnits(d);UpdateMemoryCard(cards[1].Value,cards[1].Detail);if(session!=null && IsLoaded)PollMemory();
        foreach(var pair in new (string,string)[]{("Устройство",d.Model),("Прошивка GL.iNet",d.Firmware),("Ядро Linux",d.Kernel),("Время работы",UptimeText(d.Uptime)),("WAN",d.Wan),("LAN",d.Lan),("Wi-Fi 5 ГГц",d.Ssid),("IPv6",d.Ipv6?"Включён":"Отключён"),("Клиенты Wi-Fi","")})
        {
            if(factValues.TryGetValue(pair.Item1,out var value))
            {
                if(value!=WifiCount) value.Text=pair.Item2;
                continue;
            }
            var row=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(3,8,3,8)};
            row.Children.Add(new TextBlock{Text=pair.Item1,Width=205,Foreground=Muted});
            value=pair.Item1=="Клиенты Wi-Fi" ? WifiCount : new TextBlock{Text=pair.Item2,FontWeight=FontWeights.SemiBold};
            factValues.Add(pair.Item1,value);
            row.Children.Add(value);
            Facts.Children.Add(row);
        }
        Last.Text=$"Последний опрос   {DateTime.Now:HH:mm:ss}     /     {profile.Seconds} с";
        Alert.Visibility=Visibility.Collapsed; failed=false;
        SetStatus();
    }

    bool GetOperationPassword(out string? password)
    {
        password = null;
        if (!profile.PasswordMode)
            return true;
        if (profile.Secret != null)
        {
            password = profile.ReadPassword();
            return true;
        }

        var input = new PasswordBox { Padding = new Thickness(8), MaxLength = 512 };
        var submit = new Button { Content = "Продолжить", IsDefault = true, Margin = new Thickness(0, 12, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(input);
        panel.Children.Add(submit);
        var prompt = new Window
        {
            Owner = this,
            Title = "Пароль SSH · " + profile.Address,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            Content = panel,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        submit.Click += (_, _) => prompt.DialogResult = true;
        if (prompt.ShowDialog() != true || input.Password.Length == 0)
            return false;
        password = input.Password;
        input.Clear();
        return true;
    }

    void SetChangeMode() => ModeLabel.Text = openShells > 0
        ? $"SSH   /   Терминалы с управлением · {openShells}"
        : "SSH   /   Мониторинг";

    void SetStatus()
    {
        Connection.Text=paused?"Ⅱ   Пауза":failed?"●   Flint недоступен":data==null?"●   Подключение":"●   На связи";
        Connection.Foreground=paused||failed||data==null?Gold:Aqua;
        Pause.Content=paused?"Продолжить":"Пауза";
    }
    void Warn(string message)
    {
        if(!offline && baseline)NotifyLocal("Связь с Flint потеряна");offline=true;
        ServiceResultText.Text="";
        ServicePanel.Visibility=Visibility.Collapsed;
        failed=true; ClearDashboard(); InvalidateStorage("Связь с Flint потеряна."); Error.Text=message+(data!=null?" Показатели Flint устарели. Клиенты показаны по доступным источникам.":""); Alert.Visibility=Visibility.Visible;SetStatus();
    }
    bool reconnectBlocked;
    async Task Poll()
    {
        if (reconnectBlocked) return;
        if(session==null||deviceOperation||busy||lifetime.IsCancellationRequested)return;
        busy=true; timer.Stop(); Refresh.IsEnabled=false;
        try
        {
            string raw;
            if (reconnect)
            {
                if (profile.PasswordMode && profile.Secret==null) return;
                var ready = await Operations.OpenMonitor(profile.PasswordMode ? profile.ReadPassword() : null, lifetime.Token);
                if (lifetime.IsCancellationRequested) { ready.Session.Dispose(); return; }
                session = ready.Session;
                parser = new Telemetry();
                reconnect = false;
                raw = ready.Raw;
            }
            else raw=await session.Read(lifetime.Token);
            if(!lifetime.IsCancellationRequested) ObserveMemory(raw);
            if(!lifetime.IsCancellationRequested) Display(parser.Parse(raw));
        }
        catch(Exception ex)
        {
            if(lifetime.IsCancellationRequested)return;
            StoreTrend(null);
            if (ex is PlatformRejected)
            {
                session.Dispose();
                reconnectBlocked = true;
                Disconnect(ex.Message);
                return;
            }
            if (ex is SshLoginRejected)
            {
                session.Dispose();
                reconnectBlocked = true;
                Warn(ex.Message + " Перейдите в «Подключение» и откройте профиль заново.");
            }
            else if(ex is FormatException)Warn("Неполный ответ Flint. Проверьте прошивку.");
            else if (point == null) { Disconnect("Связь потеряна. Подключитесь повторно."); return; }
            else
            {
                session.Dispose();
                reconnect = true;
                Warn(profile.PasswordMode && profile.Secret == null
                    ? "Flint недоступен. Для повторного входа с паролем откройте «Подключение»."
                    : "Flint недоступен. Повторяем подключение.");
            }
            RenderClients();
        }
        finally
        {
            busy=false; Refresh.IsEnabled=!reconnectBlocked;
            if(!paused&&!reconnectBlocked&&!lifetime.IsCancellationRequested)timer.Start();
        }
    }
    void Logout(object sender,RoutedEventArgs e)=>Disconnect(null);
    void Disconnect(string? message)
    {
        if (deviceOperation) return;
        var login=new LoginWindow(false,message);
        Application.Current.MainWindow=login;
        login.Show();
        Close();
    }
    void Filter(object sender,TextChangedEventArgs e){if(Rows!=null)FillRows();}
    async void Toggle(object sender,RoutedEventArgs e)
    {
        paused=!paused;
        if(paused)StoreTrend(null);
        SetStatus();
        ObserveTopology();
        if (paused)
        {
            timer.Stop();
            apTimer.Stop();
            ClearDashboard();
            InvalidateStorage("Опрос приостановлен.");
        }
        else
        {
            await Task.WhenAll(Poll(), PollPoint());
            if (!paused && !failed) PollStorage(false);
        }
    }
    async void RefreshNow(object sender,RoutedEventArgs e)=>await Task.WhenAll(Poll(),PollPoint());
    void AllClients(object sender,RoutedEventArgs e)=>Navigate(2);
}
