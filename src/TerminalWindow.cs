// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace FlintBox;

public partial class MainWindow
{
    JournalWindow? journal;
    int terminalId,openShells;
    void OpenJournal(object sender,RoutedEventArgs e)
    {
        if(journal!=null)
        {
            if(journal.WindowState==WindowState.Minimized)journal.WindowState=WindowState.Normal;
            journal.Activate();
            return;
        }
        if(session==null)return;
        journal=new JournalWindow(profile,()=>GetOperationPassword(out var value)?value:null,lifetime.Token){Owner=this};
        journal.Closed+=(_,_)=>journal=null;
        journal.Show();
    }
    void NewTerminal(object sender,RoutedEventArgs e)
    {
        if(session==null)return;
        var terminal=new TerminalWindow(profile,++terminalId,lifetime.Token,Authorize,n=>{
            openShells+=n;
            SetChangeMode();
        }){Owner=this};
        terminal.Show();

        (bool Allowed,string? Password) Authorize(Window terminal)
        {
            if(failed||deviceOperation||Observation||lifetime.IsCancellationRequested)
            {
                MessageBox.Show(terminal,"Проверьте связь и дождитесь завершения операции или наблюдения.","Терминал");
                return (false,null);
            }
            var answer=MessageBox.Show(terminal,
                $"Разрешить управление в этом сеансе SSH?\n\n{profile.Login}@{profile.Address}:{profile.Port}\n\n"+
                "Команды могут изменить конфигурацию и отключить сеть. Разрешение действует до отключения этого терминала.",
                "Разрешение на сеанс",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No);
            if(answer!=MessageBoxResult.Yes || !GetOperationPassword(out var pw))return (false,null);
            return (true,pw);
        }
    }
}

internal sealed class TerminalWindow : Window
{
    readonly VtView view=new();
    readonly TextBlock status=new(){VerticalAlignment=VerticalAlignment.Center};
    readonly TextBlock size=new(){VerticalAlignment=VerticalAlignment.Center};
    readonly Button connect=new(){Content="Подключить",Padding=new Thickness(14,5,14,5),Margin=new Thickness(10,0,0,0)};
    readonly DispatcherTimer resize=new(){Interval=TimeSpan.FromMilliseconds(140)};
    readonly Profile profile;
    readonly CancellationToken lifetime;
    readonly Func<Window,(bool Allowed,string? Password)> authorize;
    readonly Action<int> count;
    CancellationTokenSource? active;
    TerminalSession? session;
    bool ready,closed;
    string prefix="";
    string readyStatus="";
    internal TerminalWindow(Profile profile,int id,CancellationToken lifetime,
        Func<Window,(bool Allowed,string? Password)> authorize,Action<int> count)
    {
        this.profile=profile;this.authorize=authorize;this.lifetime=lifetime;this.count=count;
        Title=$"FlintBox · Терминал {id}   ·   {profile.Name}   ·   {profile.Login}@{profile.Address}";
        Width=942;Height=570;MinWidth=560;MinHeight=310;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        FontFamily=new FontFamily("Segoe UI");FontSize=14;
        var layout=new DockPanel();
        var bar=new DockPanel{Margin=new Thickness(13,8,13,8)};
        DockPanel.SetDock(bar,Dock.Bottom);layout.Children.Add(bar);
        DockPanel.SetDock(connect,Dock.Right);bar.Children.Add(connect);
        DockPanel.SetDock(size,Dock.Right);bar.Children.Add(size);
        bar.Children.Add(status);status.Text="Отключено";
        status.Foreground=new SolidColorBrush(Color.FromRgb(99,224,193));
        size.Foreground=Brushes.LightSteelBlue;
        bar.ToolTip="Ctrl+C — прервать команду   ·   Ctrl+Shift+C — копировать   ·   Ctrl+V — вставить   ·   Ctrl+D — завершить оболочку";
        layout.Children.Add(view);Content=layout;
        connect.Click+=(_,_)=>{if(active==null)Start();else Disconnect();};
        view.Input += text =>
        {
            if (!ready || session == null)
                return;
            if (session.Send(text))
                status.Text = readyStatus;
            else if (text.Length > TerminalSession.MaximumInputLength)
                status.Text = "Текст слишком длинный. Разделите его на части.";
            else
                status.Text = "Ввод не принят. Очередь заполнена или сеанс завершается.";
        };
        view.Resized+=(cols,rows)=>{
            size.Text=$"{cols} × {rows}";
            resize.Stop();resize.Start();
        };
        resize.Tick+=(_,_)=>{
            resize.Stop();
            try{session?.Resize(view.Columns,view.Rows);}
            catch{Disconnect("Не удалось изменить размер PTY.");}
        };
        Closed+=(_,_)=>{closed=true;resize.Stop();Disconnect();};
        Loaded+=(_,_)=>Start();
    }

    void Disconnect(string reason="Сеанс отключён")
    {
        ready=false;
        status.Text=reason;
        active?.Cancel();
    }

    void Output(string part)
    {
        if(closed||active?.IsCancellationRequested!=false)return;
        view.Feed(part);
        if(ready)return;
        prefix+=part;
        bool bash=prefix.Contains("FlintBox | Bash | PTY");
        if(bash||prefix.Contains("FlintBox | sh | PTY"))
        {
            ready=true;prefix="";
            readyStatus=(bash?"Bash":"sh · Bash недоступен")+"   /   SSH PTY   /   Управление разрешено";
            status.Text=readyStatus;
            view.Focus();
        }
        else if(prefix.Length>160) prefix=prefix[^160..];
    }

    async void Start()
    {
        if(closed||active!=null)return;
        connect.IsEnabled=false;
        (bool allowed,string? secret) permission;
        try{permission=authorize(this);}
        catch{status.Text="Не удалось получить данные профиля.";connect.IsEnabled=true;return;}
        if(!permission.allowed||closed||lifetime.IsCancellationRequested)
        {
            connect.IsEnabled=true;
            if(!closed)Close();
            return;
        }
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        active=cts;count(1);
        try
        {
            view.Reset();prefix="";ready=false;
            session=new TerminalSession(view.Columns,view.Rows);
            var connection=session;
            status.Text="Подключение по SSH…";
            connect.Content="Отключить";connect.IsEnabled=true;
            var operations = DeviceOperations.For(profile);
            await Task.Run(()=>operations.RunTerminal(connection,permission.secret,
                text=>Dispatcher.Invoke(()=>Output(text),DispatcherPriority.Background,cts.Token),cts.Token));
            if(!cts.IsCancellationRequested)status.Text="Сеанс завершён";
        }
        catch(Exception) when(cts.IsCancellationRequested){ }
        catch{status.Text="Сбой SSH. Проверьте подключение, ключ хоста и доступность PTY.";}
        finally
        {
            ready=false;active=null;session=null;count(-1);
            connect.Content="Подключить снова";connect.IsEnabled=true;
        }
    }
}
