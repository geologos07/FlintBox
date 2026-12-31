// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Line=System.Windows.Shapes.Line;

namespace FlintBox;

public partial class MainWindow
{
    private readonly MemoryAlertTracker memoryAlerts=new();
    private MemoryThresholds memoryLimits=new();
    private Dictionary<string,long> memoryCounters=[];
    private MemoryHistory? memoryHistory;
    private List<MemorySample> memorySeries=[];
    private readonly HashSet<string> reportedOom=new(StringComparer.Ordinal);
    private MemorySample? memorySample;
    private MemoryWindow? memoryWindow;
    private bool memoryPolling, memoryLoaded;
    private DateTimeOffset memoryAttempt, memoryObserved;
    private string? memoryError, memoryStorageError;
    internal Action? MemoryChanged;

    internal void ObserveMemory(string raw)
    {
        var now=DateTimeOffset.UtcNow;
        memoryCounters=MemorySample.ReadCommon(raw);
        bool continuous=!failed && !paused && now-memoryObserved<=TimeSpan.FromSeconds(Math.Max(15,profile.Seconds*2+2));
        memoryObserved=now;
        var alert=memoryAlerts.Step(now,MemorySample.Usage(memoryCounters).Percent,continuous,memoryLimits);
        if(alert is not null)
        {
            string trend=alert.Rate is double rate ? $" · {rate:+0.0;-0.0;0.0} п.п./мин" : "";
            NotifyLocal($"Память · {MemoryWindow.LevelLabel(alert.Level)} · {alert.Percent:F1} % {trend}");
        }
        MemoryChanged?.Invoke();
    }

    void UpdateMemoryCard(TextBlock used, TextBlock detail)
    {
        var usage=MemorySample.Usage(memoryCounters);
        bool fresh=!failed && !paused && DateTimeOffset.UtcNow-memoryObserved<TimeSpan.FromSeconds(Math.Max(15,profile.Seconds*2+2));
        if(!fresh || usage.Percent is not double percent)
        {
            used.Text="Нет данных";
            used.Foreground=Muted;
        }
        else
        {
            used.Text=$"{MemoryWindow.Mib(usage.Used)} · {percent:F1} %";
            used.Foreground=ColorOf(MemoryWindow.LevelColor(memoryLimits.Level(percent)));
        }
        detail.Text=fresh
            ? $"{(usage.Percent is double p ? MemoryWindow.LevelLabel(memoryLimits.Level(p))+" · " : "")}Доступно {MemoryWindow.Mib(memoryCounters.GetValueOrDefault("MemAvailable"),memoryCounters.ContainsKey("MemAvailable"))} · Кэш {MemoryWindow.Mib(memoryCounters.GetValueOrDefault("Cached"),memoryCounters.ContainsKey("Cached"))} · Всего {MemoryWindow.Mib(memoryCounters.GetValueOrDefault("MemTotal"),memoryCounters.ContainsKey("MemTotal"))}"
            : "Данные недоступны или устарели.";
    }

    async void PollMemory()
    {
        if(memoryPolling || paused || failed || deviceOperation || lifetime.IsCancellationRequested || session==null ||
            DateTimeOffset.UtcNow-memoryAttempt<TimeSpan.FromSeconds(60)) return;
        if(profile.PasswordMode && profile.Secret==null)
        {
            memoryError="Подробный опрос в фоне требует сохранённого пароля SSH.";
            UpdateMemoryWindow();
            return;
        }
        await ReadMemorySample(profile.PasswordMode ? profile.ReadPassword() : null);
    }

    private async Task ReadMemorySample(string? password)
    {
        if(memoryPolling || paused || failed || deviceOperation || session==null || lifetime.IsCancellationRequested) return;
        memoryPolling=true;
        memoryAttempt=DateTimeOffset.UtcNow;
        try
        {
            memoryHistory??=new MemoryHistory(Router.DeviceId(profile));
            if(!memoryLoaded)
            {
                memoryLoaded=true;
                try
                {
                    var loaded=await Task.Run(()=>memoryHistory.Load(DateTimeOffset.UtcNow),lifetime.Token);
                    memorySeries=loaded.History;
                    memoryLimits=loaded.Settings;
                    memoryAlerts.Reset();
                    reportedOom.UnionWith(memorySeries.SelectMany(s=>s.Oom).Select(x=>x.Key));
                }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                { memoryStorageError="История на D: недоступна. Текущие показатели продолжают обновляться."; }
            }
            if(lifetime.IsCancellationRequested || paused || failed || deviceOperation) return;
            var sample=await Operations.ReadMemory(password,memorySample,lifetime.Token);
            if(lifetime.IsCancellationRequested || paused || failed || deviceOperation) return;
            memorySample=sample;
            memoryError=null;
            memorySeries.Add(sample);
            memorySeries.RemoveAll(s=>s.Time<sample.Time.AddHours(-49));
            foreach(var item in sample.Oom)
            {
                if(reportedOom.Add(item.Key) && item.Time>=sample.Time.AddMinutes(-3))
                    NotifyLocal($"OOM Killer · {item.Name} · PID {item.Pid}");
            }
            try
            {
                await Task.Run(()=>memoryHistory.Append(sample),lifetime.Token);
                memoryStorageError=null;
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { memoryStorageError="История на D: недоступна. Текущие показатели продолжают обновляться."; }
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested){}
        catch { memoryError="Подробный опрос не завершён. Показан последний сохранённый снимок."; }
        finally
        {
            memoryPolling=false;
            if(!lifetime.IsCancellationRequested) UpdateMemoryWindow();
        }
    }

    private void UpdateMemoryWindow() =>
        memoryWindow?.Update(memorySample,memorySeries,memoryLimits,memoryError,memoryStorageError);

    void OpenMemory(object sender,RoutedEventArgs e)
    {
        if(memoryWindow!=null) {memoryWindow.Activate();return;}
        var window=new MemoryWindow(profile.Name,async ()=>{
            if(GetOperationPassword(out var password)) await ReadMemorySample(password);
        }, SaveMemoryThresholds){Owner=this};
        memoryWindow=window;
        window.Closed+=(_,_)=>memoryWindow=null;
        ConfigureMemoryOperations(window,window.Operations);
        UpdateMemoryWindow();
        window.Show();
        PollMemory();
    }

    partial void ConfigureMemoryOperations(Window owner,StackPanel operations);

    private async Task<string?> SaveMemoryThresholds(MemoryThresholds thresholds)
    {
        memoryHistory??=new MemoryHistory(Router.DeviceId(profile));
        try
        {
            await Task.Run(()=>memoryHistory.SaveSettings(thresholds),lifetime.Token);
            memoryLimits=thresholds;
            memoryAlerts.Reset();
            MemoryChanged?.Invoke();
            return null;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return "Не удалось сохранить пороги на D:.";
        }
    }
}

internal sealed class MemoryWindow : Window
{
    private sealed record ProcessRow(MemoryProcess Process, string Boot, DateTimeOffset UnknownBootTime)
    {
        internal (string Boot, DateTimeOffset UnknownBootTime, int Pid, long Start) Key =>
            (Boot, UnknownBootTime, Process.Pid, Process.Start);
    }

    private readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock metrics=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock graphLegend=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock eventText=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock trendText=new(){TextWrapping=TextWrapping.Wrap};
    private readonly ComboBox period=new(){Width=110};
    private readonly Canvas graph=new(){Height=155,Background=Brushes.Black,ClipToBounds=true};
    private readonly DataGrid processes=new(){IsReadOnly=true,AutoGenerateColumns=false,Height=245,SelectionMode=DataGridSelectionMode.Single,
        CanUserAddRows=false,CanUserDeleteRows=false};
    private List<MemorySample> series=[];
    private MemorySample? current;
    private MemoryThresholds settings=new();
    internal StackPanel Operations { get; }=new(){Margin=new Thickness(0,0,0,8),Orientation=Orientation.Horizontal};

    internal MemoryWindow(string? device,Func<Task> refresh,Func<MemoryThresholds,Task<string?>> save)
    {
        Title="Система · Память · "+device;
        Width=930;Height=740;MinWidth=660;MinHeight=450;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        FontFamily=new FontFamily("Segoe UI");
        var panel=new StackPanel{Margin=new Thickness(16)};
        var controls=new StackPanel{Orientation=Orientation.Horizontal};
        var read=Button("Обновить");
        read.Click+=async (_,_)=>{read.IsEnabled=false;try {await refresh();} finally {read.IsEnabled=true;}};
        var thresholds=Button("Пороги");
        thresholds.Click+=(_,_)=>EditThresholds(save);
        foreach(int hour in new[]{1,6,24,48}) period.Items.Add(new ComboBoxItem{Content=$"{hour} ч",Tag=hour});
        period.SelectedIndex=0;
        period.SelectionChanged+=(_,_)=>Draw();
        controls.Children.Add(read);controls.Children.Add(thresholds);controls.Children.Add(period);
        panel.Children.Add(controls);
        panel.Children.Add(Operations);
        panel.Children.Add(status);
        panel.Children.Add(metrics);
        panel.Children.Add(graph);
        panel.Children.Add(graphLegend);
        Column("PID",nameof(MemoryProcess.Pid));
        Column("Процесс",nameof(MemoryProcess.Name));
        Column("RSS · МиБ",nameof(MemoryProcess.RssMiB),"F1");
        Column("CPU · %",nameof(MemoryProcess.Cpu),"F1");
        panel.Children.Add(processes);
        panel.Children.Add(trendText);
        panel.Children.Add(eventText);
        processes.SelectionChanged+=(_,_)=>Draw();
        graph.SizeChanged+=(_,_)=>Draw();
        Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    }

    internal static Button Button(string label)=>new(){Content=label,Margin=new Thickness(0,0,8,7),Padding=new Thickness(11,4,11,4)};
    internal static string Mib(long? kib,bool present=true)=>present && kib is long n ? $"{n/1024d:F1} МиБ" : "Нет данных";
    internal static string LevelLabel(MemoryLevel level)=>level switch
    {
        MemoryLevel.Elevated=>"Повышенное потребление",MemoryLevel.Warning=>"Предупреждение",MemoryLevel.High=>"Высокое потребление",
        MemoryLevel.Critical=>"Критическое состояние",_=>"Нормальное"
    };
    internal static string LevelColor(MemoryLevel level)=>level switch
    {
        MemoryLevel.Elevated=>"#EFE16D",MemoryLevel.Warning=>"#FFA261",MemoryLevel.High=>"#FF6C72",
        MemoryLevel.Critical=>"#DC5059",_=>"#73DDA9"
    };

    private void Column(string title,string property,string? format=null)
    {
        property="Value.Process."+property;
        var binding=new Binding(property){TargetNullValue="—"};
        if(format!=null) binding.StringFormat=format;
        processes.Columns.Add(new DataGridTextColumn{Header=title,Binding=binding,SortMemberPath=property});
    }

    internal void Update(MemorySample? sample,List<MemorySample> samples,MemoryThresholds limits,string? error,string? storage)
    {
        series=samples;settings=limits;
        current=sample??samples.LastOrDefault();
        status.Text=string.Join(" · ",new[]{current is not null ? $"Снимок {current.Time.LocalDateTime:dd.MM HH:mm:ss}" : "Ожидается снимок",error,storage}
            .Where(s=>!string.IsNullOrEmpty(s)));
        if(current is not { } m)
        {
            LiveRows.Sync(processes,Enumerable.Empty<ProcessRow>(),row=>row.Key);
            Draw();
            return;
        }
        string swap=m.Get("SwapTotal") switch
        {
            0=>"Отсутствует",
            long total when m.Get("SwapFree") is long free && total>=free =>$"{Mib(total-free)} из {Mib(total)}",
            _=>"Нет данных"
        };
        string zram=m.ZramPresent switch
        {
            true=>$"Данные {Mib(m.ZramLogical/1024)}, физическая RAM {Mib(m.ZramPhysical/1024)}",
            false=>"Отсутствует",_=>"Нет данных"
        };
        metrics.Text=$"RAM {Mib(m.Used)} из {Mib(m.Get("MemTotal"))} · Доступно {Mib(m.Get("MemAvailable"))} · Свободно {Mib(m.Get("MemFree"))}\n"+
            $"Кэш {Mib(m.Get("Cached"))} (включает страницы tmpfs) · Buffers {Mib(m.Get("Buffers"))} · Slab {Mib(m.Get("Slab"))}\n"+
            $"SReclaimable {Mib(m.Get("SReclaimable"))} · Shmem {Mib(m.Get("Shmem"))}\n"+
            $"/tmp {Mib(m.TmpUsed)} из {Mib(m.TmpTotal)} · Swap {swap} · ZRAM {zram}";
        var unknownBootTime=m.Boot.Length==0 ? m.Time : default;
        var rows=m.Processes.DistinctBy(row=>(row.Pid,row.Start)).OrderByDescending(row=>row.Rss)
            .Select(row=>new ProcessRow(row,m.Boot,unknownBootTime));
        LiveRows.Sync(processes,rows,row=>row.Key);
        var events=samples.SelectMany(x=>x.Oom).DistinctBy(x=>x.Key).OrderByDescending(x=>x.Time).Take(20).ToArray();
        eventText.Text=(m.HasOomLog ? "OOM Killer · наблюдение по последним строкам журнала ядра" : "OOM Killer · журнал ядра недоступен")+
            (events.Length>0 ? "\n"+string.Join("\n",events.Select(item=>$"{item.Time.LocalDateTime:dd.MM HH:mm:ss} · {item.Name} · PID {item.Pid}")) :
            "\nВ сохранённых снимках событий нет.");
        trendText.Text=SummaryTrend(m,samples);
        Draw();
    }

    internal static void CheckOffline()
    {
        var window=new MemoryWindow("Тест",()=>Task.CompletedTask,_=>Task.FromResult<string?>(null));
        try
        {
            var first=MemorySample.Parse("boot 12345678-1234-1234-1234-123456789012\nproc 32 100 1024 2 process\nmemory-end",
                DateTimeOffset.UtcNow,null);
            window.Update(first,[],new(),null,null);
            var source=window.processes.ItemsSource;
            var row=window.processes.Items[0];
            window.processes.SelectedItem=row;
            var process=first.Processes.Single() with { Rss=2048 };
            var second=first with { Processes=[process] };
            window.Update(second,[],new(),null,null);
            if(!ReferenceEquals(source,window.processes.ItemsSource) || !ReferenceEquals(row,window.processes.SelectedItem) ||
                LiveRows.Selected<ProcessRow>(window.processes)?.Process.Rss!=2048)
                throw new InvalidOperationException("При обновлении показателей сброшена строка процесса.");

            window.Update(second with { Processes=[process with { Start=101 }] },[],new(),null,null);
            if(window.processes.SelectedItem!=null || ReferenceEquals(row,window.processes.Items[0]))
                throw new InvalidOperationException("Выбор перенесён на процесс с повторно использованным PID.");
            row=window.processes.Items[0];
            window.processes.SelectedItem=row;
            window.Update(second with { Boot="new-boot", Processes=[process with { Start=101 }] },[],new(),null,null);
            if(window.processes.SelectedItem!=null || ReferenceEquals(row,window.processes.Items[0]))
                throw new InvalidOperationException("Выбор процесса перенесён после перезагрузки.");
            window.Update(null,[],new(),null,null);
            if(!ReferenceEquals(source,window.processes.ItemsSource) || window.processes.Items.Count!=0)
                throw new InvalidOperationException("При отсутствии снимка остались строки процессов.");
        }
        finally { window.Close(); }
    }

    private static string SummaryTrend(MemorySample sample,List<MemorySample> samples)
    {
        var window=samples.TakeLast(11).ToArray();
        string prefix=sample.ProcessLimit ? "Опрос процессов ограничен 1024 записями. " : "";
        if(window.Length<6 || window[^1].Time-window[0].Time<TimeSpan.FromMinutes(8) ||
            window.Any(x=>x.Boot.Length==0 || x.Boot!=sample.Boot) ||
            window.Zip(window.Skip(1)).Any(pair=>pair.Second.Time-pair.First.Time>TimeSpan.FromMinutes(2)) ||
            window[0].Get("MemAvailable") is not long before || sample.Get("MemAvailable") is not long after)
            return prefix+"Для оценки устойчивого роста нужно больше непрерывных измерений.";
        var findings=new List<string>();
        foreach(var process in sample.Processes)
        {
            var chain=window.Select(x=>x.Processes.FirstOrDefault(p=>p.Pid==process.Pid && p.Start==process.Start)).ToArray();
            if(chain.Any(p=>p==null)) continue;
            var old=chain[0]!.Rss;
            if(process.Rss-old<20*1024 || process.Rss<old*1.25 || before-after<8*1024) continue;
            int grows=chain.Zip(chain.Skip(1)).Count(pair=>pair.Second!.Rss-pair.First!.Rss>=1024);
            if(grows<(chain.Length-1)*0.7d) continue;
            findings.Add($"{process.Name} · PID {process.Pid} · RSS +{Mib(process.Rss-old)} за {(sample.Time-window[0].Time).TotalMinutes:F0} мин · доступно −{Mib(before-after)}");
            if(findings.Count>=5) break;
        }
        return prefix+(findings.Count==0 ? "Устойчивого роста RSS на фоне снижения доступной RAM не обнаружено." :
            "Возможная утечка памяти\n"+string.Join("\n",findings));
    }

    private void Draw()
    {
        graph.Children.Clear();
        if(graph.ActualWidth<10 || current==null) return;
        var selection=LiveRows.Selected<ProcessRow>(processes)?.Process;
        var end=DateTimeOffset.UtcNow;
        var start=end.AddHours(-(period.SelectedItem is ComboBoxItem item && item.Tag is int hours ? hours : 1));
        double maximum= Math.Max(1, (current.Get("MemTotal")??1024)/1024d);
        graphLegend.Text=$"От {start.LocalDateTime:dd.MM HH:mm} до {end.LocalDateTime:dd.MM HH:mm} · шкала до {maximum:F0} МиБ · зелёная линия RAM"+
            (selection==null ? " · выберите процесс для графика RSS" : $" · жёлтая линия RSS {selection.Name}, PID {selection.Pid}");
        Point? priorRam=null,priorRss=null;
        MemorySample? prior=null;
        foreach(var sample in series.Where(s=>s.Time>=start && s.Time<=end))
        {
            var begin=prior!=null && prior.Boot!="" && prior.Boot==sample.Boot && sample.Time-prior.Time<=TimeSpan.FromMinutes(2);
            double x=(sample.Time-start).TotalSeconds/(end-start).TotalSeconds*graph.ActualWidth;
            var row=selection!=null && current.Boot!="" && sample.Boot==current.Boot
                ? sample.Processes.FirstOrDefault(p=>p.Pid==selection.Pid && p.Start==selection.Start) : null;
            Point? ram=sample.Used is long kib ? At(kib) : null;
            Point? rss=row!=null ? At(row.Rss) : null;
            if(prior!=null && sample.Boot.Length>0 && prior.Boot.Length>0 && prior.Boot!=sample.Boot)
                graph.Children.Add(new Line{X1=x,X2=x,Y1=0,Y2=graph.Height,Stroke=Brushes.Gray,StrokeDashArray=new DoubleCollection{3,3}});
            Plot(begin?priorRam:null,ram,Brushes.MediumSpringGreen);
            Plot(begin?priorRss:null,rss,Brushes.Gold);
            priorRam=ram;priorRss=rss;prior=sample;

            Point At(long k)=>new(x,graph.Height-3-Math.Clamp(k/1024d/maximum,0,1)*(graph.Height-6));
        }
        void Plot(Point? previous,Point? point,Brush color)
        {
            if(point is not Point p) return;
            var first=previous??new Point(p.X+1.5,p.Y);
            graph.Children.Add(new Line{X1=first.X,Y1=first.Y,X2=p.X,Y2=p.Y,Stroke=color,StrokeThickness=1.5});
        }
    }

    private void EditThresholds(Func<MemoryThresholds,Task<string?>> save)
    {
        var dialog=new Window{Owner=this,Title="Пороги потребления RAM",Width=390,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var panel=new StackPanel{Margin=new Thickness(16)};
        var inputs=new List<TextBox>();
        foreach(var (label,value) in new (string,double)[]{
            ("Повышенное · %",settings.Elevated),("Предупреждение · %",settings.Warning),("Высокое · %",settings.High),
            ("Критическое · %",settings.Critical),("Длительность · секунды",settings.Duration)})
        {
            panel.Children.Add(new TextBlock{Text=label});
            var input=new TextBox{Text=value.ToString(CultureInfo.CurrentCulture),Margin=new Thickness(0,0,0,4)};
            panel.Children.Add(input); inputs.Add(input);
        }
        var result=new TextBlock{TextWrapping=TextWrapping.Wrap};
        panel.Children.Add(result);
        var apply=Button("Сохранить");
        panel.Children.Add(apply);dialog.Content=panel;
        apply.Click+=async (_,_)=>{
            if(!double.TryParse(inputs[0].Text,out double elevated)||!double.TryParse(inputs[1].Text,out double warning)||
               !double.TryParse(inputs[2].Text,out double high)||!double.TryParse(inputs[3].Text,out double critical)||
               !int.TryParse(inputs[4].Text,out int duration)||new MemoryThresholds(elevated,warning,high,critical,duration) is not {Valid:true} next)
            {
                result.Text="Укажите четыре возрастающих порога от 0 до 100 % и длительность от 30 до 3600 секунд.";
                return;
            }
            apply.IsEnabled=false;
            var failure=await save(next);
            apply.IsEnabled=true;
            if(failure is null) {settings=next;dialog.Close();}
            else result.Text=failure;
        };
        dialog.ShowDialog();
    }
}
