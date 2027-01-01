// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace FlintBox;

public partial class MainWindow
{
    TelemetryJournal? trafficJournal;
    TrendWindow? trends;
    DeviceBook.Session? book;
    DeviceBook? bookWindow;
    RadioView? radioView;
    WorkspaceHub? hub;
    DateTimeOffset? panelTime;
    string? telemetryIssue;
    const string JournalEdition="public";
    string JournalProfile=>WorkspaceScope.For(profile,JournalEdition);
    void InitWorkspace()
    {
        if(session==null)return;
        try{trafficJournal=new TelemetryJournal(JournalEdition,JournalProfile);}
        catch{telemetryIssue="Нет доступа к локальной истории.";}
        if(trafficJournal!=null){book=DeviceBook.Track(profile); Closed+=(_,_)=>book?.Dispose();}
        Loaded+=(_,_)=>InitWorkspaceLayout();
        Chart.MouseLeftButtonUp+=(_,_)=>ShowTrends();
        Chart.Cursor=System.Windows.Input.Cursors.Hand;
        Chart.ToolTip="Графики, сравнение клиентов и экспорт";
    }
    void ShowTrends()
    {
        if(trafficJournal==null){WorkspaceButton.ToolTip=telemetryIssue;return;}
        if(trends!=null){trends.Activate();return;}
        trends=new TrendWindow(trafficJournal,()=>merged){Owner=this};
        trends.Closed+=(_,_)=>trends=null;
        trends.Show();
        trends.ShowClients+=()=>Navigate(2);
    }
    void OpenRadioHistory()
    {
        if(trafficJournal==null)return;
        if(radioView!=null){radioView.Activate();return;}
        radioView=new RadioView(merged,trafficJournal){Owner=this};
        radioView.Closed+=(_,_)=>radioView=null;
        if(failed||data is null)radioView.Gap();
        radioView.Show();
    }
    void OpenRevisionBook()
    {
        if(session==null || failed)return;
        new RevisionWindow(profile,async (package,ct)=>{
            if (!GetOperationPassword(out var password)) throw new OperationCanceledException();
            return await Operations.ReadConfig(password,package,ct);
        }){Owner=this}.ShowDialog();
    }
    void WorkspaceMenu(object sender,RoutedEventArgs e)
    {
        var menu=new ContextMenu{PlacementTarget=WorkspaceButton,Placement=PlacementMode.Bottom};
        void Item(string name,Action action,bool enabled=true){
            var row=new MenuItem{Header=name,IsEnabled=enabled};row.Click+=(_,_)=>action();menu.Items.Add(row);
        }
        Item("Сводка сети",()=>{
            if(hub!=null){hub.Activate();return;}
            var links=new Dictionary<string,Action>{
                [WorkspaceHub.MapAction]=OpenTopology,
                [WorkspaceHub.HistoryAction]=ShowTrends,
                [WorkspaceHub.ClientsAction]=()=>Navigate(2),
                [WorkspaceHub.DiagnosticsAction]=()=>{if(data!=null&&!failed)new NetworkTools(profile,data,merged,()=>OpenJournal(this,new RoutedEventArgs()),ShowTrends){Owner=this}.Show();},
                [WorkspaceHub.PlatformsAction]=()=>OpenWrtWindow.ShowOperations(this),
                [WorkspaceHub.FleetAction]=FleetWindow,
                [WorkspaceHub.WifiAction]=OpenRadioHistory,
                [WorkspaceHub.RevisionsAction]=OpenRevisionBook,
                [WorkspaceHub.ReportsAction]=()=>OpenJournal(this,new RoutedEventArgs())
            };
            hub=new WorkspaceHub(()=>failed?null!:data!,()=>merged,links){Owner=this};
            hub.Closed+=(_,_)=>hub=null;
            hub.Show();
        },session!=null);
        Item("История и трафик",ShowTrends,trafficJournal!=null);
        if(telemetryIssue!=null)Item(telemetryIssue,()=>{},false);
        Item("Карточки и группы клиентов",()=>{
            if(book==null||trafficJournal==null)return;
            if(bookWindow!=null){bookWindow.Activate();return;}
            bookWindow=new DeviceBook(book,trafficJournal){Owner=this};
            bookWindow.Closed+=(_,_)=>bookWindow=null;
            bookWindow.Show();
        },book!=null);
        Item("Wi-Fi и качество связи",OpenRadioHistory,trafficJournal!=null);
        Item("Сетевые инструменты",()=>{if(data!=null&&!failed)new NetworkTools(profile,data,merged,()=>OpenJournal(this,new RoutedEventArgs()),ShowTrends){Owner=this}.Show();},data!=null&&!failed);
        Item("Возможности платформ",()=>OpenWrtWindow.ShowOperations(this));
        Item("Несколько устройств",FleetWindow);
        Item("История конфигурации",OpenRevisionBook,session!=null && !failed);
        Item("Раскладка рабочего окна…",WorkspaceLayoutWindow,layoutManager!=null);
        AddWorkspaceLayoutFavorites(menu);
        Item("Язык интерфейса…",()=>UiLanguage.Configure(this));
        Item("Версия и обновления",()=>UpdateCenter.ShowFor(this));
        Item(trafficJournal?.LimitsDamaged==true?"Исправить настройки истории…":"Хранение истории…",()=>trafficJournal?.EditLimits(this),trafficJournal!=null);
        menu.IsOpen=true;
    }
    async void StoreTrend(Snapshot? sample)
    {
        if(trafficJournal==null)return;
        try{
            if(sample==null)book?.Gap();else book?.Observe(merged);
            if(sample==null)radioView?.Gap();else radioView?.Observe(merged);
            if(sample==null)await trafficJournal.MarkGapAsync();
            else await trafficJournal.RecordAsync(sample,TimeSpan.FromSeconds(profile.Seconds),clients:merged,
                clientPanel:panelSnapshot,clientPanelAt:panelTime);
            telemetryIssue=null;
            trends?.OnSample();
        }
        catch(Exception){telemetryIssue="Не удалось сохранить данные на ПК. Проверьте диск и права.";WorkspaceButton.ToolTip=telemetryIssue;}
    }
    static void CheckWorkspace()
    {
        LocalData.CheckOffline();
        WorkspaceScope.CheckOffline();
        TelemetryJournal.CheckLimits();
        TelemetryJournal.CheckOffline();
        TrendWindow.CheckOffline();
        DeviceBook.CheckOffline();
        RadioView.CheckOffline();
        NetworkTools.CheckOffline();
        FleetDashboard.CheckOffline();
        RevisionWindow.CheckOffline();
        WorkspaceLayout.CheckOffline();
        UiLanguage.CheckOffline();
        UpdateCenter.CheckOffline();
        WorkspaceHub.CheckOffline();
        Console.WriteLine("PASS network workspace");
    }
}
