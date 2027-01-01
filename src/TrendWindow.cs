// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace FlintBox;

internal sealed class TrendPlot : FrameworkElement
{
    internal sealed record Trace(string Name, Brush Ink, double?[] Values);
    internal DateTimeOffset Start, End;
    internal TelemetryJournalPoint[] Points = [];
    internal Trace[] Traces = [];
    internal string Unit = "";
    internal event Action<double,double>? Zoom;
    internal event Action<string>? Hover;
    const int Right = 72;
    internal TrendPlot()
    {
        MinHeight=130;
        MouseWheel+=(_,e)=>{Zoom?.Invoke(Math.Clamp(e.GetPosition(this).X/Math.Max(1,ActualWidth-Right),0,1),e.Delta>0?.5:2);e.Handled=true;};
        MouseMove+=(_,e)=>{
            if(Points.Length==0)return;
            var t=Start+(End-Start)*Math.Clamp(e.GetPosition(this).X/Math.Max(1,ActualWidth-Right),0,1);
            int l=0,r=Points.Length-1;
            while(l<r){int m=(l+r)/2;if(Points[m].At<t)l=m+1;else r=m;}
            if(l>0 && (t-Points[l-1].At).Duration()<(Points[l].At-t).Duration())l--;
            var row=Points[l];
            Hover?.Invoke($"{row.At.LocalDateTime:dd.MM HH:mm:ss}   ·   "+string.Join("    ",Traces.Select(s=>s.Name+" "+(s.Values[l]?.ToString("0.###")??"—")))+" "+Unit+
                (row.Samples>1?$"   ·   {row.Samples} замеров":"")+(row.BreakBefore?"   ·   начало участка":""));
        };
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w=ActualWidth-Right,h=ActualHeight-34;
        if(w<20||h<15||End<=Start)return;
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(14,24,39)),null,new Rect(RenderSize));
        var grid=new Pen(new SolidColorBrush(Color.FromRgb(43,60,78)),1);
        void Label(string str,double x,double y)=>dc.DrawText(new FormattedText(str,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),12,Brushes.LightSteelBlue,VisualTreeHelper.GetDpi(this).PixelsPerDip),new Point(x,y));
        double max=Math.Max(0.01,Traces.SelectMany(s=>s.Values).Max()??1);
        for(int i=0;i<=4;i++){
            double y=9+h*i/4;
            dc.DrawLine(grid,new Point(0,y),new Point(w,y));
            Label((max*(4-i)/4).ToString("0.###"),w+6,y-8);
            Label((Start+(End-Start)*(i/4d)).LocalDateTime.ToString((End-Start).TotalHours>=12?"dd.MM HH:mm":"HH:mm:ss"),i*w/4-Math.Min(i*6,24),h+13);
        }
        foreach(var trace in Traces){
            var pen=new Pen(trace.Ink,1.8);
            var line=new StreamGeometry();
            using(var ctx=line.Open()){
                bool newLine=true;
                for(int i=0;i<Points.Length;i++){
                    if(trace.Values[i] is not double v){newLine=true;continue;}
                    var p=new Point(w*(Points[i].At-Start).TotalSeconds/(End-Start).TotalSeconds,9+h*(1-v/max));
                    if(newLine||Points[i].BreakBefore){ctx.BeginFigure(p,false,false);dc.DrawEllipse(trace.Ink,null,p,2,2);}
                    else ctx.LineTo(p,true,false);
                    newLine=false;
                }
            }
            dc.DrawGeometry(null,pen,line);
        }
        if(!Traces.Any(t=>t.Values.Any(v=>v!=null))) Label("Нет подтверждённых измерений за период",20,h/2);
    }
}

internal sealed class TrendWindow : Window
{
    readonly TrendPlot plot=new();
    readonly TelemetryJournal journal;
    readonly ComboBox period=new(){MinWidth=100},metric=new(){MinWidth=130};
    readonly TextBox begin=new(){Width=153},end=new(){Width=153};
    readonly TextBlock info=new(){TextWrapping=TextWrapping.Wrap},summary=new(){TextWrapping=TextWrapping.Wrap},hint=new(){TextWrapping=TextWrapping.Wrap};
    readonly DataGrid ranking=new(){IsReadOnly=true,AutoGenerateColumns=true,SelectionMode=DataGridSelectionMode.Extended,CanUserAddRows=false};
    readonly Dictionary<string,string> labels=new();
    readonly CancellationTokenSource lifetime=new();
    readonly Func<IReadOnlyList<Client>> devices;
    static readonly int[] Minutes=[1,5,15,60,360,1440,10080,43200];
    sealed record Row(string Key,string Клиент,double? Принято_МиБ,double? Передано_МиБ,double? Доля_процентов,double? Пик_Мбит);
    DateTimeOffset from,to;
    bool fixedRange,updating,again,setting;
    internal static Button ActionButton(string text,Action call){
        var b=new Button{Content=text,Padding=new Thickness(10,6,10,6),Margin=new Thickness(4,2,4,2)};
        b.Click+=(_,_)=>call();return b;
    }
    internal event Action? ShowClients;
    internal TrendWindow(TelemetryJournal journal,Func<IReadOnlyList<Client>> devices)
    {
        this.journal=journal;this.devices=devices;
        Title="История и трафик";Width=1080;Height=755;MinWidth=790;MinHeight=590;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var grid=new Grid{Margin=new Thickness(18)};
        Content=grid;
        void Add(UIElement el,GridLength? h=null){
            grid.RowDefinitions.Add(new RowDefinition{Height=h??GridLength.Auto});
            Grid.SetRow(el,grid.RowDefinitions.Count-1);grid.Children.Add(el);
        }
        period.ItemsSource=new[]{"1 мин","5 минут","15 минут","1 час","6 часов","24 часа","7 дней","30 дней","Интервал"};
        period.SelectedIndex=2;
        metric.ItemsSource=new[]{"WAN, Мбит/с","CPU и RAM, %","Клиенты, Мбит/с","В сети, шт."};metric.SelectedIndex=0;
        var bar=new WrapPanel();
        foreach(var el in new Control[]{metric,period,begin,end,ActionButton("Показать",Apply),ActionButton("Сейчас",Live),ActionButton("Клиенты",()=>{ShowClients?.Invoke();Owner?.Activate();}),ActionButton("CSV",Export)}){
            el.Margin=new Thickness(3);bar.Children.Add(el);
        }
        begin.ToolTip=end.ToolTip="дд.мм.гггг чч:мм · местное время";
        Add(bar);Add(summary);Add(plot,new GridLength(1.25,GridUnitType.Star));Add(hint);
        Add(new TextBlock{Text="Клиенты по объёму  ·  выделите до двух строк для сравнения  ·  доля среди измеренных клиентов",Margin=new Thickness(0,9,0,4)});
        Add(ranking,new GridLength(1,GridUnitType.Star));Add(info);
        ranking.AutoGeneratingColumn+=(_,e)=>{if(e.PropertyName=="Key")e.Cancel=true;else e.Column.Header=e.PropertyName.Replace('_',' ');};
        ranking.SelectionChanged+=(_,_)=>{if(!setting){metric.SelectedIndex=2;Draw();}};
        period.SelectionChanged+=(_,_)=>{if(!setting && period.SelectedIndex<Minutes.Length)Live();};
        metric.SelectionChanged+=(_,_)=>Draw();
        plot.Hover+=s=>hint.Text=s;
        plot.Zoom+=(x,factor)=>{
            double length=(to-from).TotalSeconds;if(length<=0)return;
            var span=TimeSpan.FromSeconds(Math.Clamp(length*factor,60,2592000));
            var cursor=from+(to-from)*x;
            to=cursor+span*(1-x);
            if(to>DateTimeOffset.Now)to=DateTimeOffset.Now;
            from=to-span;fixedRange=true;period.SelectedIndex=Minutes.Length;UpdateRange();Refresh();
        };
        Closed+=(_,_)=>lifetime.Cancel();
        Loaded+=(_,_)=>Live();
    }
    void Live(){
        fixedRange=false;
        if(period.SelectedIndex==Minutes.Length){period.SelectedIndex=2;return;}
        Refresh();
    }
    void Apply(){
        if(!DateTime.TryParse(begin.Text,out var a)||!DateTime.TryParse(end.Text,out var b)||a>=b||b-a>TimeSpan.FromDays(30)||b>DateTime.Now.AddMinutes(1)){
            info.Text="Нужен корректный интервал до 30 дней. Формат дд.мм.гггг чч:мм.";return;
        }
        from=a;to=b;fixedRange=true;period.SelectedIndex=Minutes.Length;Refresh();
    }
    void UpdateRange(){
        if(!begin.IsKeyboardFocusWithin&&!end.IsKeyboardFocusWithin){
            begin.Text=from.LocalDateTime.ToString("dd.MM.yyyy HH:mm:ss");end.Text=to.LocalDateTime.ToString("dd.MM.yyyy HH:mm:ss");
        }
    }
    internal void OnSample(){if(!fixedRange&&IsVisible)Refresh();}
    internal async void Refresh()
    {
        if(updating){again=true;return;}
        updating=true;
        try{
            if(!fixedRange){to=DateTimeOffset.Now;from=to.AddMinutes(-Minutes[Math.Clamp(period.SelectedIndex,0,7)]);UpdateRange();}
            var start=from;var stop=to;
            var points=await journal.ReadAsync(start,lifetime.Token);
            if(lifetime.IsCancellationRequested||start!=from||stop!=to)return;
            plot.Points=points.Where(p=>p.At>=start&&p.At<=stop).ToArray();
            plot.Start=start;plot.End=stop;
            foreach(var d in devices())if(journal.ClientKey(d.Mac) is string id)labels[id]=d.Name+" · "+d.Mac;
            var selected=ranking.SelectedItems.Cast<Row>().Select(r=>r.Key).Take(2).ToHashSet();
            var totals=plot.Points.Where(p=>p.From>=start).SelectMany(p=>p.Clients).GroupBy(c=>c.Key)
                .Select(g=>(Key:g.Key,Rx:Sum(g.Select(c=>c.ReceivedBytes)),Tx:Sum(g.Select(c=>c.SentBytes)),Peak:g.Max(c=>c.TrafficRxMbps))).ToArray();
            double total=totals.Sum(t=>(t.Rx??0)+(t.Tx??0));
            setting=true;
            var rows=totals.OrderByDescending(t=>(t.Rx??0)+(t.Tx??0)).Select(t=>new Row(t.Key,
                labels.GetValueOrDefault(t.Key,"Устройство "+t.Key[..Math.Min(t.Key.Length,8)]),MiB(t.Rx),MiB(t.Tx),
                total>0&&t.Rx!=null&&t.Tx!=null?Math.Round(100*(t.Rx.Value+t.Tx.Value)/total,2):null,t.Peak is double p?Math.Round(p,3):null)).ToArray();
            if(ranking.ItemsSource is not Row[] old||!old.SequenceEqual(rows)){
                ranking.ItemsSource=rows;foreach(var row in rows.Where(row=>selected.Contains(row.Key)))ranking.SelectedItems.Add(row);
            }
            setting=false;Draw();
            info.Text=$"{plot.Points.Length} точек · колесо мыши меняет масштаб · пропуски не заполняются. Для сбора трафика клиентов откройте «Клиенты». Доступность зависит от GL.iNet.";
        }catch(OperationCanceledException){}catch{info.Text="История недоступна. Проверьте доступ к каталогу данных.";}
        finally{setting=false;updating=false;if(again&&!lifetime.IsCancellationRequested){again=false;Refresh();}}
    }
    static double? Sum(IEnumerable<ulong?> input){double? sum=null;foreach(var n in input)if(n.HasValue)sum=(sum??0)+n.Value;return sum;}
    static double? MiB(double? n)=>n.HasValue?Math.Round(n.Value/1048576d,3):null;
    void Draw()
    {
        var traces=new List<TrendPlot.Trace>();
        void Line(string name,Brush ink,Func<TelemetryJournalPoint,double?> fn)=>traces.Add(new(name,ink,plot.Points.Select(fn).ToArray()));
        plot.Unit="Мбит/с";
        switch(metric.SelectedIndex){
            case 1:plot.Unit="%";Line("CPU",Brushes.Turquoise,p=>p.CpuPercent);Line("RAM",Brushes.CornflowerBlue,p=>p.RamPercent);break;
            case 2:
                int i=0;
                foreach(var row in ranking.SelectedItems.Cast<Row>().Take(2)){
                    var key=row.Key;
                    Line($"{i+1} ↓",i==0?Brushes.Turquoise:Brushes.Orange,p=>p.Clients.FirstOrDefault(c=>c.Key==key&&!c.BreakBefore)?.TrafficRxMbps);
                    Line($"{i+1} ↑",i==0?Brushes.CornflowerBlue:Brushes.Orchid,p=>p.Clients.FirstOrDefault(c=>c.Key==key&&!c.BreakBefore)?.TrafficTxMbps);i++;
                }
                break;
            case 3:plot.Unit="шт.";Line("В сети",Brushes.Turquoise,p=>p.ConfirmedClients);break;
            default:Line("WAN ↓",Brushes.Turquoise,p=>p.WanRxMbps);Line("WAN ↑",Brushes.CornflowerBlue,p=>p.WanTxMbps);break;
        }
        plot.Traces=traces.ToArray();plot.InvalidateVisual();
        summary.Inlines.Clear();
        foreach(var t in traces){
            var vals=t.Values;
            string Number(double? x)=>x?.ToString("0.###")??"—";
            summary.Inlines.Add(new System.Windows.Documents.Run($"{t.Name}   мин {Number(vals.Min())}   сред {Number(vals.Average())}   макс {Number(vals.Max())}   последнее {Number(vals.LastOrDefault())} {plot.Unit}     "){Foreground=t.Ink});
        }
        if(traces.Count==0)summary.Text="Выберите строки в таблице для сравнения.";
        hint.Text="Наведите указатель на график, чтобы увидеть значения.";
    }
    void Export(){
        var dialog=new SaveFileDialog{FileName="FlintBox-history.csv",Filter="CSV (*.csv)|*.csv",DefaultExt=".csv"};
        if(dialog.ShowDialog(this)!=true)return;
        try{
            using var writer=new StreamWriter(AdminBackup.SafeDestination(dialog.FileName),false,new UTF8Encoding(true));
            writer.WriteLine("time;break;samples;"+string.Join(";",plot.Traces.Select(t=>SafeHeading(t.Name+" "+plot.Unit))));
            for(int i=0;i<plot.Points.Length;i++){
                var p=plot.Points[i];
                writer.WriteLine($"{p.At:O};{(p.BreakBefore?1:0)};{p.Samples};"+string.Join(";",plot.Traces.Select(t=>t.Values[i]?.ToString("R",CultureInfo.InvariantCulture)??"")));
            }
            info.Text="Сохранены временные ряды текущего графика без адресов и имён клиентов.";
        }catch{info.Text="Не удалось сохранить CSV.";}
    }
    static string SafeHeading(string value)
    {
        string text=value.Replace('\r',' ').Replace('\n',' ').TrimStart();
        if(text.Length>0 && "=+-@".Contains(text[0]))text="'"+text;
        return "\""+text.Replace("\"","\"\"")+"\"";
    }
    internal static void CheckOffline(){
        if(!SafeHeading(" =SUM(1;1)").StartsWith("\"'=",StringComparison.Ordinal))throw new InvalidDataException("CSV");
        if(Sum([null,null])!=null || Sum([1,null,4])!=5 || MiB(1048576)!=1)throw new InvalidDataException("Trend summary");
        var w=new TrendWindow(new TelemetryJournal("test","offline"),()=>[]);
        for(int k=0;k<4;k++){w.metric.SelectedIndex=k;w.Draw();}
        w.Close();
    }
}
