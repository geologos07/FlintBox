// SPDX-License-Identifier: MPL-2.0
using System.IO;

using System.Windows;
using System.Windows.Controls;

using System.Windows.Media;
using System.Text.Json;
namespace FlintBox;
public partial class MainWindow
{
    readonly HashSet<string> seenClients=new(StringComparer.OrdinalIgnoreCase);
    bool baseline,offline,bytesMode;
    record Notice(DateTime When,string Text,bool Read);
    List<Notice> notices=[];
    string NoticeFile=>Path.Combine(LocalData.Child("History"),Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Router.DeviceId(profile))))+".notifications.json");
    DesktopNotification? notification;

    void OpenAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    void InitActivity(){
        if(session!=null)try{if(File.Exists(NoticeFile)) notices=JsonSerializer.Deserialize<List<Notice>>(File.ReadAllText(NoticeFile))??[];}catch{Inbox.ToolTip="Не удалось прочитать историю";}
        UpdateInbox();
        Closed+=(_,_)=>notification?.Dispose();
        Summary.MouseDoubleClick+=(_,_)=>ClientDetails(Summary);
        Rows.MouseDoubleClick+=(s,e)=>{if(page==1 && ItemsControl.ContainerFromElement(Rows,e.OriginalSource as DependencyObject) is DataGridRow)OpenEthernet(s,e);};
        var card=(Border)Metrics.Children[1];card.Cursor=System.Windows.Input.Cursors.Hand;card.MouseLeftButtonUp+=(s,e)=>OpenMemory(s,e);card.ToolTip="Система → Память";
        MemoryChanged=()=>UpdateMemoryCard(cards[1].Value,cards[1].Detail);
    }
    void UpdateInbox(bool save=false){
        Inbox.Content="События · "+notices.Count(n=>!n.Read);
        if(!save)return;
        try{Directory.CreateDirectory(Path.GetDirectoryName(NoticeFile)!); File.WriteAllText(NoticeFile+".tmp",JsonSerializer.Serialize(notices));File.Move(NoticeFile+".tmp",NoticeFile,true);}
        catch{Inbox.ToolTip="История на ПК недоступна";}
    }

    void NotifyLocal(string text){
        if(!Dispatcher.CheckAccess()){Dispatcher.InvokeAsync(()=>NotifyLocal(text));return;}
        if(!IsLoaded)return;
        notices.Insert(0,new(DateTime.Now,text,false));if(notices.Count>500)notices.RemoveAt(500);
        UpdateInbox(true);
        (notification ??= new DesktopNotification(this)).Show(text);
    }
    void ObserveClients(){
        if(failed||session==null || (point!=null && stations==null && !baseline))return;
        foreach(var c in merged.Where(c=>Registered(c)||c.Status=="В сети"))
            if(seenClients.Add(c.Mac)&&baseline&&!offline)NotifyLocal($"Новое устройство · {c.Name} · {c.Mac}");
        if(offline)NotifyLocal("Связь с Flint восстановлена");
        offline=false;baseline=true;
    }
    Window ToolDialog(string title,Panel content,int width=640,int height=470)=>new(){Owner=this,Title=title,Width=width,Height=height,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=new ScrollViewer{Content=content,Padding=new Thickness(18)}};
    static Button ToolButton(string text,Action click){
        var b=new Button{Content=text,Margin=new Thickness(3),Padding=new Thickness(12,7,12,7)};b.Click+=(_,_)=>click();return b;
    }
    void ShowInbox(object sender,RoutedEventArgs e){
        var panel=new StackPanel();var list=new ListBox{Height=305,SelectionMode=SelectionMode.Extended};
        void Show(){list.ItemsSource=notices.Select(n=>$"{(n.Read?"  ":"●")} {n.When:g}   {n.Text}").ToArray();}
        panel.Children.Add(list);var buttons=new WrapPanel();panel.Children.Add(buttons);
        buttons.Children.Add(ToolButton("Прочитать все",()=>{notices=notices.Select(n=>n with{Read=true}).ToList();UpdateInbox(true);Show();}));
        buttons.Children.Add(ToolButton("Удалить выбранные",()=>{var chosen=list.SelectedItems.Cast<string>().ToHashSet();notices=notices.Where((n,i)=>i>=list.Items.Count||!chosen.Contains((string)list.Items[i])).ToList();UpdateInbox(true);Show();}));
        Show();ToolDialog("История уведомлений",panel).ShowDialog();
    }
    void ToggleUnits(object sender,RoutedEventArgs e){
        bytesMode=!bytesMode;Units.Content=bytesMode?"МиБ/с · МиБ":"Мбит/с · ГиБ";
        if(data!=null)DisplayUnits(data); FillRows();
    }
    void DisplayUnits(Snapshot d){
        var w=d.Interfaces.FirstOrDefault(l=>l.Address.Split('/')[0]==d.Wan&&d.Wan!="-");
        Speed.Text=$"↓ {Rate(w?.Rx)}     ↑ {Rate(w?.Tx)}";
        Speed.ToolTip=w==null?"Нет WAN":$"Получено {SizeText(w.Received/1048576d)} · отправлено {SizeText(w.Sent/1048576d)}";
    }
    void ClientDetails(DataGrid grid){
        if(grid.SelectedItem==null)return;
        var mac=grid.SelectedValue as string;
        if(merged.FirstOrDefault(x=>x.Mac==mac) is {} client) ClientDetails(client);
    }
    void ClientDetails(Client c){
        var mac=c.Mac;
        var stack=new StackPanel();var dialog=ToolDialog("Карточка клиента",stack);
        var line=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=16,LineHeight=28};
        var traffic=new TextBlock{Margin=new Thickness(0,12,0,12),TextWrapping=TextWrapping.Wrap};
        stack.Children.Add(line);stack.Children.Add(traffic);
        void Draw(){
            var now=CurrentClient(mac);
            if(now==null||failed){line.Text="Нет свежей регистрации";traffic.Text="";return;}
            line.Text=$"{now.Name}   ·   {now.Status}\n{now.Mac}   ·   {now.Ip}\n{now.AccessPoint}   ·   {now.Standard}   ·   {now.Signal} dBm\nРадиолиния точки RX {now.RxMbps?.ToString()??"—"} / TX {now.TxMbps?.ToString()??"—"} Мбит/с";
            if(now.Ip!=c.Ip)traffic.Text="IP изменился. Откройте карточку заново.";
        }
        stack.Children.Add(ToolButton("Переключить единицы",()=>{ToggleUnits(this,new());Draw();}));
        AddClientActions(stack,dialog,c);
        dialog.Loaded+=async (_,_)=>{
            if(c.Status=="Отключён" || !System.Net.IPAddress.TryParse(c.Ip,out var ip)||!GetOperationPassword(out var password))return;
            traffic.Text="Измеряем трафик активных соединений…";
            try{
                var (rx,tx,rxRate,txRate)=await Operations.MeasureClient(password,ip.ToString(),lifetime.Token);
                void Update()=>traffic.Text=$"Активные сессии · входящий {SizeText(rx/1048576d)} · исходящий {SizeText(tx/1048576d)}\nЗа интервал · ↓ {Rate(rxRate)}   ↑ {Rate(txRate)}";
                Update();dialog.AddHandler(Button.ClickEvent,new RoutedEventHandler((_,_)=>Update()),true);
            }catch{traffic.Text="Счётчики conntrack недоступны или нет общих сессий.";}
        };
        var tick=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(2)};tick.Tick+=(_,_)=>Draw();tick.Start();Draw();
        try{dialog.ShowDialog();}finally{tick.Stop();}
    }
    partial void AddClientActions(StackPanel panel,Window dialog,Client client);
    partial void AddExtraTools(WrapPanel tools);
    void SetupTools(){
        var tools=new WrapPanel();
        tools.Children.Add(ToolButton("Память",()=>OpenMemory(this,new())));
        tools.Children.Add(ToolButton("Обновление FlintBox",()=>UpdateCenter.ShowFor(this)));
        tools.Children.Add(ToolButton("Накопители и копии",OpenStorage));
        tools.Children.Add(ToolButton("Топология и Mesh",OpenTopology));
        tools.Children.Add(ToolButton("Доступ и безопасность",OpenAccessAudit));
        AddExtraTools(tools);Facts.Children.Add(tools);
    }
}
