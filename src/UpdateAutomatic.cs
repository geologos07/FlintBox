// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FlintBox;
internal sealed partial class UpdateCenter
{
    private static string AutoEdition => "public";
    private static string AutoMode => Directory.Exists(Path.Combine(SwitchRoot,"runtime")) ? "offline" : "portable";
    private static string AutoRoot => SafePath(Path.Combine(Profiles.DirectoryPath,"Updates",AutoMode));
    private const string PublisherSpki="MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEfSmlTkS4plSyuoQ4W/Iz1ol7bN2nj9vQigHxv5roI4nR/kNOAvMy+qKQ4FNlz0UXFAMf/SVkj7bg3MkyC5q/sw==";
    private static Version Running => ParseVersion(typeof(UpdateCenter).Assembly.GetName().Version!.ToString(3));
    private static string Translate(string ru,string en) => UiLanguage.IsEnglish ? en : ru;
    private static Release VerifyAutoManifest(byte[] manifest,byte[] signature)
    {
        byte[] key=Convert.FromBase64String(PublisherSpki);
        if (!VerifySignature(manifest, signature, PemEncoding.WriteString("PUBLIC KEY",key), Digest(key)))
            throw new InvalidDataException("Update signature rejected.");
        var release=ReadRelease(manifest,AutoEdition);
        if(release.Mode!=AutoMode || (release.Mode=="offline" && !BundledComplete(release.Files.Select(x=>x.Name).ToHashSet(StringComparer.Ordinal))))
            throw new InvalidDataException("Wrong runtime layout.");
        if(release.Files.Any(x=>ReleaseDocument(x.Name) &&
            (x.Name.StartsWith("docs/",StringComparison.Ordinal) && x.Name!=$"docs/{release.Version}.md" ||
             x.Name.EndsWith(".pdf",StringComparison.Ordinal) && x.Name!=$"FlintBox-{release.Version}-Guide.ru.pdf")))
            throw new InvalidDataException("Release documentation mismatch.");
        return release;
    }
    private static Release VerifyAutoBundle(string folder,CancellationToken token,bool rollback=false)
    {
        var release=VerifyAutoManifest(SmallFile(Path.Combine(folder,"manifest.json"),ManifestLimit),
            SmallFile(Path.Combine(folder,"manifest.sig"),128));
        if(!rollback && ParseVersion(release.Version)<=Running)throw new InvalidDataException("Upgrade required.");
        using var file=OpenLocal(Path.Combine(folder,"package.zip"));
        if(file.Length!=release.PackageBytes||!Matches(release.PackageSha256,HashStream(file,file.Length,token)))throw new InvalidDataException();
        file.Position=0;
        using var zip=new ZipArchive(file,ZipArchiveMode.Read);
        VerifyEntries(zip,release.Files,token);
        VerifyIdentity(zip.GetEntry("FlintBox.dll")!,release.Version,AutoEdition);
        return release;
    }

    private sealed record Options(int Mode=1,bool Startup=true,int Hours=24,bool Preview=false,
        DateTimeOffset Last=default,string Skip="",DateTimeOffset Snooze=default);
    private static Options preferences=new();
    private static readonly int[] Periods=[6,12,24,168];
    private static Options Decode(byte[] data)
    {
        var o=JsonSerializer.Deserialize<Options>(data,Json);
        if(o is not { Mode:>=0 and <=3, Skip.Length:<=32 } || !Periods.Contains(o.Hours))throw new InvalidDataException();
        return o;
    }
    private static string SettingFile => SafePath(Path.Combine(AutoRoot,"preferences.json"));
    private static void SaveOptions(Options next)
    {
        Directory.CreateDirectory(AutoRoot);
        string temp=SafePath(Path.Combine(AutoRoot,Guid.NewGuid().ToString("N")+".tmp"));
        try{
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                JsonSerializer.Serialize(f,next,Json);
                f.Flush(true);
            }
            File.Move(temp,SettingFile,true);
            preferences=next;
        }finally{if(File.Exists(temp)) File.Delete(temp);}
    }
    private static readonly object LogLock=new();
    private static string LogFile => SafePath(Path.Combine(AutoRoot,"history.log"));
    private static void AutoLog(string message)
    {
        try{
            lock(LogLock){
                Directory.CreateDirectory(AutoRoot);
                if(File.Exists(LogFile)&&new FileInfo(LogFile).Length>65536)File.Move(LogFile,SafePath(LogFile+".old"),true);
                File.AppendAllText(LogFile,$"{DateTimeOffset.Now:yyyy-MM-dd HH:mm}  {Running}  {message.ReplaceLineEndings(" ")}\n",Encoding.UTF8);
            }
        }catch(Exception){ /* Logging failure must not block recovery. */ }
    }
    private static readonly CancellationTokenSource Stopping=new();
    private static DispatcherTimer? clock;
    private static bool checking,authorizedExit,requested,returning,sessionEnding;
    private static bool replacing;
    private static readonly Dictionary<Window,(Button Notice,Func<bool> Busy)> Hosts=[];
    private static Release? offer;
    private static string? prepared;
    private static string lastStatus="";
    private static DateTimeOffset nextTick;
    private static bool Due(Options o,DateTimeOffset now,bool initial)=>
        o.Mode>0 && o.Snooze<=now && ((initial&&o.Startup) || (!initial && (o.Last>now || now-o.Last>=TimeSpan.FromHours(o.Hours))));
    private static bool Eligible(Options o,string version,DateTimeOffset now)=>o.Skip!=version && o.Snooze<=now;
    private static bool InstallAtExit=>prepared!=null && offer!=null && preferences.Mode==3 &&
        Eligible(preferences,offer.Version,DateTimeOffset.UtcNow);
    private static void NotifyHosts()
    {
        foreach(var (owner,info) in Hosts){
            bool alert=offer!=null && Eligible(preferences,offer.Version,DateTimeOffset.UtcNow);
            info.Notice.Visibility=alert||owner is LoginWindow ? Visibility.Visible:Visibility.Collapsed;
            info.Notice.Content=new TextBlock{TextWrapping=TextWrapping.Wrap,Text=alert?
                (prepared==null?Translate("Доступна ","Available "):Translate("Загружена ","Downloaded "))+offer!.Version:
                Translate("Обновление FlintBox","FlintBox updates")};
            info.Notice.ToolTip=Translate("Что нового и параметры обновления","Release notes and update settings");
        }
    }
    internal static void StartAutomatic(Application app)
    {
        try{if(File.Exists(SettingFile))preferences=Decode(SmallFile(SettingFile,8192));}
        catch(Exception){preferences=new(0);lastStatus=Translate("Проверьте настройки обновления.","Check update preferences.");}
        app.SessionEnding+=(_,_)=>sessionEnding=true;
        clock=new DispatcherTimer{Interval=TimeSpan.FromSeconds(10)};
        bool first=true;
        clock.Tick+=async (_,_)=>{
            bool initial=first;first=false;
            clock.Interval=TimeSpan.FromMinutes(1);
            var now=DateTimeOffset.UtcNow;
            if(Hosts.Count==0||checking||replacing||now<nextTick||!Due(preferences,now,initial)||Stopping.IsCancellationRequested)return;
            nextTick=now.AddMinutes(15);
            await Probe(false,false);
        };
        clock.Start();
    }
    private static bool SafeExit(Window window,Window? dialog=null) =>
        !sessionEnding && !checking && Hosts.TryGetValue(window,out var item) && !item.Busy() &&
        Hosts.Count==1 && !Application.Current.Windows.OfType<Window>().Any(w=>w!=window && w!=dialog && w.IsLoaded);
    internal static void Track(Window window,Button notice,Func<bool> busy)
    {
        if(clock==null)return;
        Hosts[window]=(notice,busy);
        notice.Click+=(_,_)=>ShowFor(window);
        window.ContentRendered+=(_,_)=>ConfirmStartup();
        window.Closing+=(_,e)=>{
            authorizedExit=!e.Cancel && SafeExit(window) && (requested||InstallAtExit);
            if(requested&&!authorizedExit){requested=returning=false;e.Cancel=true;}
        };
        window.Closed+=(_,_)=>Hosts.Remove(window);
        NotifyHosts();
    }
    internal static void ShowFor(Window owner)=>new UpdateCenter(AutoEdition){Owner=owner}.ShowDialog();
    internal static void FinishAutomatic(int exitCode)
    {
        clock?.Stop();Stopping.Cancel();
        if(exitCode!=0||!authorizedExit||sessionEnding||Hosts.Count!=0||checking)return;
        try{
            if(returning)ScheduleReturn(true);
            else if(prepared!=null && (requested||InstallAtExit))ScheduleSwitch(prepared,requested);
        }catch(Exception){
            AutoLog("Update deferred");
            if(requested)MessageBox.Show(Translate("Установка не началась. Прежняя версия сохранена.","The update could not start. The current version was kept."),"FlintBox");
        }
    }

    private static async Task Probe(bool manual,bool fetch)
    {
        if(checking||replacing)return;
        checking=true;
        try{
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(Stopping.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var o=preferences;
            foreach(var dialog in Application.Current.Windows.OfType<UpdateCenter>().ToArray())dialog.DrawOffer();
            var checkedFeed=await Task.Run(()=>ReadFeed(o.Preview,false,timeout.Token));
            if(o.Mode!=preferences.Mode||o.Preview!=preferences.Preview)return;
            var release=checkedFeed.Release;
            if(offer!=release && (release==null || release.Version!=offer?.Version||release.PackageSha256!=offer.PackageSha256))prepared=null;
            offer=release;
            if(manual && fetch && release!=null && (o.Skip==release.Version || o.Snooze>DateTimeOffset.UtcNow))
                SaveOptions(preferences with{Skip="",Snooze=default});
            if(release!=null && prepared==null && (fetch || !manual && o.Mode>=2 && Eligible(preferences,release.Version,DateTimeOffset.UtcNow))){
                var downloaded=await Task.Run(()=>ReadFeed(o.Preview,true,timeout.Token));
                if(downloaded.Release?.PackageSha256!=release.PackageSha256||downloaded.Folder==null)
                    throw new InvalidDataException();
                prepared=downloaded.Folder;
            }
            lastStatus=release==null?Translate("Новых версий нет.","Up to date."):
                prepared!=null?Translate("Подпись и файлы проверены.","Signature and files verified."):Translate("Доступна новая версия.","An update is available.");
            AutoLog(release==null?"Up to date":(prepared==null?"Available ":"Ready ")+release.Version);
        }catch(Exception){
            lastStatus=Translate("Проверка не удалась. Проверьте источник, подпись, доступ и место на диске.",
                "Check failed. Verify the source, signature, permissions and free space.");
            AutoLog("Check failed");
        }finally{
            try{SaveOptions(preferences with{Last=DateTimeOffset.UtcNow});}catch(Exception){AutoLog("Cannot save preferences");}
            checking=false;
            if(Stopping.IsCancellationRequested==false)NotifyHosts();
            if(!Stopping.IsCancellationRequested) foreach(var dialog in Application.Current.Windows.OfType<UpdateCenter>().ToArray())dialog.DrawOffer();
        }
    }

    private TextBlock? autoDetails;
    private void DrawOffer()
    {
        if(closed||autoDetails==null)return;
        var last=preferences.Last==default?"—":preferences.Last.ToLocalTime().ToString("g");
        string status=checking?L("Проверка…","Checking…"):lastStatus;
        autoDetails.Text=L("Последняя проверка","Last check")+" · "+last+"\n"+status;
        if(offer!=null)autoDetails.Text+=$"\n{offer.Version} · {offer.PackageBytes/1048576d:N1} MiB\n{offer.Notes}\n{offer.Source}";
        if(prepared!=null)autoDetails.Text+="\n"+(InstallAtExit?L("Установка при безопасном закрытии.","Install on safe exit."):L("Готово к установке.","Ready to install."));
    }
    private void RenderAutomatic()
    {
        var o=preferences;
        form.Children.Add(new TextBlock{Text=AutoMode+" · "+"GitHub Releases",TextWrapping=TextWrapping.Wrap});
        autoDetails=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,8)};
        form.Children.Add(autoDetails);
        DrawOffer();
        var mode=new ComboBox{ItemsSource=new[]{L("Вручную","Manual"),L("Уведомлять","Notify"),L("Скачивать автоматически","Download automatically"),
            L("Скачивать и устанавливать при выходе","Download and install on exit")},SelectedIndex=o.Mode,MinWidth=200};
        var hours=new ComboBox{ItemsSource=Periods.Select(x=>x+L(" ч"," h")).ToArray(),SelectedIndex=Array.IndexOf(Periods,o.Hours),MinWidth=84};
        var startup=new CheckBox{Content=L("При запуске","At startup"),IsChecked=o.Startup,VerticalAlignment=VerticalAlignment.Center};
        var preview=new CheckBox{Content=L("Предварительные версии","Prereleases"),IsChecked=o.Preview,VerticalAlignment=VerticalAlignment.Center};
        var settings=new WrapPanel();
        foreach(var ctrl in new Control[]{mode,hours,startup,preview}){
            if(ctrl==preview&&AutoEdition!="public")continue;
            ctrl.Margin=new(0,0,10,6);settings.Children.Add(ctrl);
        }
        form.Children.Add(settings);
        var actions=new WrapPanel{Margin=new(0,6,0,0)};
        form.Children.Add(actions);
        void ActionButton(string ru,string en,Func<Task> run){
            AddAction(actions,L(ru,en),async ()=>{
                if(checking){result.Text=L("Дождитесь окончания проверки.","Please wait for the check.");return;}
                try{await run();}
                catch(Exception){if(!closed)result.Text=L("Операция недоступна. Проверьте каталог данных.","Action unavailable. Check your data directory.");}
            });
        }
        Task Set(Options value){
            SaveOptions(value);NotifyHosts();DrawOffer();
            result.Text=L("Настройки сохранены.","Settings saved.");
            return Task.CompletedTask;
        }
        ActionButton("Сохранить настройки","Save settings",()=>{
            var next=preferences with{ Mode=mode.SelectedIndex,Hours=Periods[hours.SelectedIndex],Startup=startup.IsChecked==true,Preview=preview.IsChecked==true};
            if(preferences.Preview!=next.Preview){prepared=null;offer=null;}
            return Set(next);
        });
        ActionButton("Проверить обновления","Check for updates",()=>Probe(true,false));
        ActionButton("Скачать и проверить пакет","Download verified package",()=>Probe(true,true));
        ActionButton("Обновить сейчас","Update now",async ()=>{
            if(prepared==null || offer==null || !Eligible(preferences,offer.Version,DateTimeOffset.UtcNow))await Probe(true,true);
            if(!closed && prepared!=null)RequestExit(false);
        });
        ActionButton("Напомнить через сутки","Remind me tomorrow",()=>Set(preferences with{Snooze=DateTimeOffset.UtcNow.AddDays(1)}));
        ActionButton("Пропустить версию","Skip version",()=>offer==null?Task.CompletedTask:Set(preferences with{Skip=offer.Version}));
        ActionButton("Снять отсрочку","Clear reminder and skip",()=>Set(preferences with{Snooze=default,Skip=""}));
        ActionButton("История","History",()=>{
            result.Text=File.Exists(LogFile)?Encoding.UTF8.GetString(SmallFile(LogFile,131072)):L("Пока нет записей.","No events yet.");
            result.ScrollToEnd();return Task.CompletedTask;
        });
        ActionButton("Вернуть предыдущую версию","Restore previous version",()=>{RequestExit(true);return Task.CompletedTask;});
    }
    private void RequestExit(bool rollback)
    {
        var owner=Owner;
        if(owner==null||replacing||!SafeExit(owner,this)){
            result.Text=L("Завершите операции, закройте другие окна и сохраните изменения.","Finish active operations, save changes and close other windows.");
            return;
        }
        if(rollback&&!CanReturn){result.Text=L("Нет предыдущей копии.","No previous copy.");return;}
        if(MessageBox.Show(this,rollback?L("Закрыть приложение и вернуть предыдущую версию?","Close and restore the previous version?"):
            L("Закрыть FlintBox, установить проверенное обновление и перезапустить?","Close FlintBox, install the verified update and restart?"),
            "FlintBox",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        if(!SafeExit(owner,this))return;
        if(rollback)SaveOptions(preferences with{Skip=Running.ToString(3)});
        replacing=true;requested=true;returning=rollback;
        Close();
        owner.Dispatcher.BeginInvoke(new Action(()=>{owner.Close();if(owner.IsLoaded)replacing=requested=returning=false;}));
    }
    private static void CheckAutomaticOffline()
    {
        var now=DateTimeOffset.UtcNow;
        var o=new Options(Last:now);
        if(!Due(o,now,true)||Due(o,now,false)||Due(o with{Mode=0},now,true)||
            Due(o with{Startup=false},now,true)||Eligible(o with{Skip="2.0.0"},"2.0.0",now)||
            Due(o with{Snooze=now.AddDays(1)},now,true))throw new InvalidDataException("Schedule");
        foreach(int h in Periods)
            if(!Due(o with{Hours=h},now.AddHours(h),false)||Due(o with{Hours=h},now.AddHours(h).AddSeconds(-1),false))
                throw new InvalidDataException("Interval");
        using var key=ECDsa.Create();
        var raw=Convert.FromBase64String(PublisherSpki);
        key.ImportSubjectPublicKeyInfo(raw,out int used);
        if(used!=raw.Length||key.KeySize!=256)throw new InvalidDataException("Key");
        try{Decode("""{"mode":5}"""u8.ToArray());throw new InvalidOperationException("Mode");}catch(InvalidDataException){}
    }
}
