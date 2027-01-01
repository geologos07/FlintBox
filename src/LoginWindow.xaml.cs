// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace FlintBox;

public partial class LoginWindow : Window
{
    private void SelectLanguage(object sender,RoutedEventArgs e) { if(!busy)UiLanguage.Configure(this); }
    private void FirstSetup(object sender, RoutedEventArgs e)
    {
        if (!busy) new FirstSetupWindow { Owner = this }.ShowDialog();
    }

    Profiles store=new([],-1,false);
    readonly CancellationTokenSource closed=new();
    bool loading=true, busy, damaged;
    string? saved;
    static readonly int[] PollIntervals = [3, 5, 10, 30];
    public LoginWindow(bool allowAuto=true, string? notice=null) : this(allowAuto, notice, null) { }

    private LoginWindow(bool allowAuto, string? notice, Profiles? testStore)
    {
        InitializeComponent();
        Title = $"FlintBox {MainWindow.BuildNumber}   •   Подключение";
        BuildLabel.Text = $"v{MainWindow.BuildNumber}    /    Windows x64";
        Interval.ItemsSource=new[]{"3 секунды","5 секунд","10 секунд","30 секунд"};
        try { store=testStore ?? Profiles.Load(); }
        catch { damaged=true; notice="Профили не загружены. Проверьте profiles.json. Сохранение отключено."; }
        Bind(store.Selected);
        Feedback.Text=notice??"";
        Closed+=(_,_)=>{closed.Cancel(); Password.Clear();};
        UpdateCenter.Track(this,UpdateNotice,()=>busy);
        if(allowAuto && store.Auto && !damaged) ContentRendered+=AutoStart;
    }

    internal static void CheckOffline()
    {
        var window = new LoginWindow(false, null, new Profiles([], -1, false));
        try
        {
            if (window.Devices.SelectedIndex != -1 || window.ByPassword.IsChecked != true ||
                window.PasswordPanel.Visibility != Visibility.Visible || window.KeyBox.Visibility != Visibility.Collapsed ||
                window.Auto.IsEnabled || window.Host.Text.Length != 0 || window.User.Text.Length != 0 ||
                window.Remember.IsChecked == true || window.KeyPath.Text.Length != 0)
                throw new InvalidOperationException("Начальные параметры входа SSH не прошли проверку.");
            window.Host.Text = "192.0.2.1";
            _ = window.InspectionProfile();
            window.Password.Password = Guid.NewGuid().ToString();
            window.Remember.IsChecked = true;
            window.Auto.IsChecked = true;
            window.Port.Text = "2222";
            if (window.Password.Password.Length != 0 || window.Remember.IsChecked == true || window.Auto.IsChecked == true)
                throw new InvalidOperationException("После смены узла остались прежние данные входа.");
            window.ByKey.IsChecked = true;
            if (window.KeyBox.Visibility != Visibility.Visible || window.PasswordPanel.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Не переключился метод входа.");
        }
        finally { window.Close(); }
    }

    async void AutoStart(object? sender,EventArgs e)
    {
        ContentRendered-=AutoStart;
        await Connect(automatic: true);
    }

    void Bind(int selected)
    {
        loading=true;
        Devices.ItemsSource=store.Items.Select(p=>new{p.Name, Endpoint=$"{p.Login}@{p.Address}:{p.Port}", Method=p.PasswordMode?"Пароль":"SSH-ключ"}).ToList();
        Devices.SelectedIndex=selected;
        LoadFields();
    }

    void LoadFields()
    {
        loading=true;
        int i=Devices.SelectedIndex;
        var p=i<0?Profile.Default with { Name="Новый роутер",Address="",PasswordMode=true }:store.Items[i];
        Alias.Text=p.Name; Host.Text=p.Address; Port.Text=p.Port.ToString(); User.Text=p.Login;
        KeyPath.Text=p.Key; Interval.SelectedIndex=Array.IndexOf(PollIntervals,p.Seconds);
        Password.Clear(); saved=p.Secret;
        ByPassword.IsChecked=p.PasswordMode; ByKey.IsChecked=!p.PasswordMode;
        Remember.IsChecked=saved!=null; Auto.IsChecked=i==store.Selected && store.Auto;
        UseSudo.IsChecked=p.UseSudo;
        Delete.IsEnabled=i>=0&&!damaged;
        Feedback.Text=""; loading=false; UpdateMode(); Fingerprint.Text="";
    }

    void UpdateMode()
    {
        var pass=ByPassword.IsChecked==true;
        KeyBox.Visibility=pass?Visibility.Collapsed:Visibility.Visible;
        Remember.Visibility=PasswordPanel.Visibility=pass?Visibility.Visible:Visibility.Collapsed;
        PasswordLabel.Text=saved==null?"Пароль":"Пароль сохранён. Оставьте поле пустым или введите новый";
        Auto.IsEnabled=!pass || Remember.IsChecked==true;
        if(!Auto.IsEnabled)Auto.IsChecked=false;
    }

    void EndpointChanged(object sender,TextChangedEventArgs e)
    {
        if(loading)return;
        Password.Clear(); saved=null; Remember.IsChecked=false; Auto.IsChecked=false;
        UpdateMode(); Fingerprint.Text="";
    }

    async void CheckSsh(object sender, RoutedEventArgs e)
    {
        if (busy || closed.IsCancellationRequested) return;
        busy = true;
        LoginForm.IsEnabled = false;
        Fingerprint.Text = "";
        Feedback.Text = "Проверяем ключ SSH без входа…";
        try
        {
            var inspection = await SshTrust.InspectAsync(InspectionProfile(), null, closed.Token);
            closed.Token.ThrowIfCancellationRequested();
            Fingerprint.Text = HostTrustDialog.Describe(inspection);
            Feedback.Text = "";
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (Exception ex) { Feedback.Text = ex is IOException ? ex.Message : "Не удалось проверить ключ SSH."; }
        finally { busy = false; LoginForm.IsEnabled = true; }
    }

    Profile InspectionProfile()
    {
        if (!int.TryParse(Port.Text, out int port)) throw new IOException("Введите порт SSH.");
        var target = new Profile(Host.Text.Trim(), "", 5, Port: port, PasswordMode: true);
        if (Devices.SelectedIndex >= 0 && store.Items[Devices.SelectedIndex] is var original &&
            original.Address == target.Address && original.Port == target.Port)
        {
            target = target with { PinnedHostKey = original.PinnedHostKey, AccessPoint = original.AccessPoint };
        }
        if (!Profile.Valid(target.Address)) throw new IOException("Введите корректный IPv4-адрес роутера.");
        if (port is < 1 or > 65535) throw new IOException("Введите порт SSH от 1 до 65535.");
        return target;
    }

    Profile Candidate()
    {
        int interval = Interval.SelectedIndex;
        if (interval < 0 || interval >= PollIntervals.Length) throw new IOException("Выберите интервал опроса.");
        var p = InspectionProfile() with
        {
            Key = KeyPath.Text.Trim(),
            Seconds = PollIntervals[interval],
            Login = User.Text.Trim(),
            PasswordMode = ByPassword.IsChecked == true,
            Name = Alias.Text.Trim(),
            UseSudo = UseSudo.IsChecked == true
        };
        p.Validate();
        return p;
    }

    Profile WithRememberedPassword(Profile p, string entered)
    {
        if (!p.PasswordMode || Remember.IsChecked != true) return p;
        if (entered.Length != 0) return p.WithPassword(entered);
        return saved != null ? p with { Secret = saved } : throw new IOException("Введите пароль для сохранения.");
    }

    void Persist(Profile p)
    {
        if(damaged)throw new IOException("Сначала восстановите файл профилей.");
        var items=new List<Profile>(store.Items);
        int i=Devices.SelectedIndex;
        var stored = p.ForStorage();
        if(i<0){i=items.Count;items.Add(stored);}else items[i]=stored;
        var next=new Profiles(items,i,Auto.IsChecked==true);
        next.Save();store=next;
    }

    async void OpenWrtSettingsLogin(object sender, RoutedEventArgs e) => await Connect(manageOpenWrt: true);

    async Task Connect(bool automatic = false, bool manageOpenWrt = false)
    {
        if(busy||closed.IsCancellationRequested)return;
        busy=true;
        LoginForm.IsEnabled = false;
        DeviceMonitor? session=null;
        OpenWrtSession? settings=null;
        try
        {
            var p=Candidate();
            Fingerprint.Text = "";
            Feedback.Text = "Проверяем ключ SSH…";
            var inspection = await SshTrust.InspectAsync(p, null, closed.Token);
            closed.Token.ThrowIfCancellationRequested();
            Fingerprint.Text = HostTrustDialog.Describe(inspection);
            if (automatic && inspection.State != HostState.Known)
            {
                Feedback.Text = "Автоподключение остановлено. Нажмите «Подключиться», чтобы сверить ключ устройства.";
                return;
            }
            if (!HostTrustDialog.Authorize(this, inspection, p, out p))
            {
                Feedback.Text = "Подключение отменено.";
                return;
            }
            closed.Token.ThrowIfCancellationRequested();

            bool persist = p.SessionHostKey == null && !damaged;
            Profile? stored = Devices.SelectedIndex >= 0 ? store.Items[Devices.SelectedIndex] : null;
            if (stored != null && (stored.Address != p.Address || stored.Port != p.Port)) stored = null;
            string? secret=null;
            if(p.PasswordMode)
            {
                string entered = Password.Password;
                secret = entered.Length != 0 ? entered : saved != null ? (p with { Secret = saved }).ReadPassword() : null;
                if (persist) p = WithRememberedPassword(p, entered);
            }
            Feedback.Text="Входим по SSH и определяем платформу роутера…";
            if (manageOpenWrt)
            {
                var ready = await Router.OpenStandard(p, secret, closed.Token);
                secret = null;
                settings = ready.Session;
                closed.Token.ThrowIfCancellationRequested();
                if (persist) Persist(p.AfterSuccessfulLogin());
                var window = new OpenWrtWindow(settings, ready.Sample);
                Application.Current.MainWindow = window;
                window.Show();
                settings = null;
                Close();
                return;
            }
            var result=await DeviceOperations.For(p).OpenMonitor(secret,closed.Token,allowBasic: true);
            session=result.Session;
            if (session.BasicOnly)
            {
                secret = null;
                closed.Token.ThrowIfCancellationRequested();
                var sample = PlatformSample.Parse(result.Raw);
                if (persist) Persist(p.AfterSuccessfulLogin());
                var basic = new BasicMonitorWindow(p, session, sample);
                Application.Current.MainWindow = basic;
                basic.Show();
                session = null;
                Close();
                return;
            }
            // Keep a protected copy for polling this window only. Persist() still receives the original profile.
            var transientSecret=p.PasswordMode && p.Secret==null && secret!=null ? p.WithPassword(secret).Secret : null;
            secret=null;
            closed.Token.ThrowIfCancellationRequested();
            var parser=new Telemetry();
            var first=parser.Parse(result.Raw);
            if (persist)
            {
                p = p.AfterSuccessfulLogin();
                Persist(p);
                stored = p.ForStorage();
            }
            var main = new MainWindow(p, session, parser, first)
            {
                PanelSessionSecret = transientSecret,
                PersistedProfile = stored
            };
            main.ObserveMemory(result.Raw);
            Application.Current.MainWindow=main;
            main.Show(); session=null; Close();
        }
        catch(OperationCanceledException) when(closed.IsCancellationRequested){}
        catch(Exception ex)
        {
            Feedback.Text=ex switch {
                IOException=>ex.Message,
                FormatException=>"SSH ответил, но состояние Flint прочитать не удалось.",
                UnauthorizedAccessException=>"Нет прав доступа к профилю или файлу ключа.",
                _=>"Подключение не выполнено. Проверьте OpenSSH и параметры профиля."};
        }
        finally {settings?.Dispose();session?.Dispose();busy=false;LoginForm.IsEnabled=true;}
    }
    void SaveProfile(object sender,RoutedEventArgs e)
    {
        if (busy) return;
        try {Persist(WithRememberedPassword(Candidate(), Password.Password));Bind(store.Selected); Feedback.Text="Профиль сохранён на этом ПК.";}
        catch(Exception ex){ Feedback.Text=ex is IOException?ex.Message:"Не удалось сохранить профиль."; }
    }
    void DeleteProfile(object sender,RoutedEventArgs e)
    {
        int i=Devices.SelectedIndex;
        if(i<0||damaged||MessageBox.Show(this,"Удалить профиль и его сохранённый пароль с ПК? Файл ключа останется.","FlintBox",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        var items=new List<Profile>(store.Items);items.RemoveAt(i);
        var next=new Profiles(items,items.Count==0?-1:0,false);
        try{next.Save();store=next;Bind(next.Selected);}
        catch{Feedback.Text="Не удалось удалить профиль.";}
    }
    void NewProfile(object sender,RoutedEventArgs e){Devices.SelectedIndex=-1;LoadFields();Alias.Focus();Alias.SelectAll();}
    void SelectProfile(object sender,SelectionChangedEventArgs e){if(!loading)LoadFields();}
    void RememberChanged(object sender,RoutedEventArgs e){if(!loading)UpdateMode();}
    void ModeChanged(object sender,RoutedEventArgs e){if(!loading){Password.Clear();Auto.IsChecked=false;UpdateMode();}}
    async void Login(object sender,RoutedEventArgs e)=>await Connect();
    async void QuickLogin(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {if(Devices.SelectedIndex>=0 && ItemsControl.ContainerFromElement(Devices,e.OriginalSource as DependencyObject) is ListBoxItem)await Connect();}
    void Browse(object sender,RoutedEventArgs e)
    {
        var dlg=new OpenFileDialog{Title="Закрытый ключ OpenSSH"};
        if(dlg.ShowDialog(this)==true)KeyPath.Text=dlg.FileName;
    }
}
