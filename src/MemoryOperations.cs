// SPDX-License-Identifier: MPL-2.0
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

internal enum MemoryAction { FileCache, DnsCache, AdGuardRestart, DnsmasqRestart }

public partial class MainWindow
{
    partial void ConfigureMemoryOperations(Window owner,StackPanel operations)
    {
        var permission=new CheckBox{Content="Разрешить одну операцию",Foreground=Foreground,
            Margin=new Thickness(0,0,8,7),VerticalAlignment=VerticalAlignment.Center};
        permission.ToolTip="В режиме чтения кнопки управления недоступны.";
        operations.Children.Add(permission);
        var files=MemoryWindow.Button("/tmp");
        files.Click+=OpenAdminTemporary;
        operations.Children.Add(files);
        foreach(var (label,action) in new[]{
            ("Сбросить файловый кэш",MemoryAction.FileCache),("Очистить DNS-кэш",MemoryAction.DnsCache),
            ("AdGuard Home ↻",MemoryAction.AdGuardRestart),("dnsmasq ↻",MemoryAction.DnsmasqRestart)})
        {
            var button=MemoryWindow.Button(label);
            button.IsEnabled=false;
            permission.Checked+=(_,_)=>button.IsEnabled=true;
            permission.Unchecked+=(_,_)=>button.IsEnabled=false;
            button.Click+=async (_,_)=>{
                if(permission.IsChecked!=true) return;
                permission.IsChecked=false;
                operations.IsEnabled=false;
                try { await RunMemoryOperation(owner,action); }
                finally { operations.IsEnabled=true; }
            };
            operations.Children.Add(button);
        }
    }

    private async Task RunMemoryOperation(Window owner,MemoryAction action)
    {
        if(session==null || failed || paused || deviceOperation || memoryPolling || Observation)
        {
            MessageBox.Show(owner,"Операция сейчас недоступна. Проверьте подключение, опрос и текущие фоновые операции.","Память");
            return;
        }
        string title=action switch {
            MemoryAction.FileCache=>"Сброс файлового кэша Linux",
            MemoryAction.DnsCache=>"Очистка DNS-кэша AdGuard Home",
            MemoryAction.AdGuardRestart=>"Перезапуск AdGuard Home",
            MemoryAction.DnsmasqRestart=>"Перезапуск dnsmasq",
            _=>throw new ArgumentOutOfRangeException(nameof(action))
        };
        string impact=action==MemoryAction.FileCache
            ? "Чтение файлов может временно замедлиться. Временные файлы сохранятся."
            : action==MemoryAction.DnsCache
                ? "Первые DNS-запросы могут выполняться дольше."
                : "Возможен перерыв DNS, DHCP и связанных сетевых проверок.";
        const string experiment="Убедитесь, что на устройстве завершены эксперименты и обслуживание.";
        if(MessageBox.Show(owner,$"{profile.Name} · {profile.Address}\n{title}\n\n{impact}\n\n{experiment}\n\nРазрешить одно действие?",
            "Подтверждение операции",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;

        if(!GetOperationPassword(out var password)) return;
        string? auth=null;
        int port=0;
        if(action==MemoryAction.DnsCache && !ReadAdGuardCredentials(owner,out port,out auth)) return;

        deviceOperation=true;
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(55));
            var operations = Operations;
            var before=await operations.ReadMemory(password,null,timeout.Token);
            if(before.Percent is null || lifetime.IsCancellationRequested)
            {
                MessageBox.Show(owner,"Свежие исходные показатели памяти недоступны. Команда не отправлена.",title);
                return;
            }
            string result;
            try
            {
                result=await operations.ChangeMemory(password,action,true,port,auth,timeout.Token);
            }
            catch(Exception)
            {
                MessageBox.Show(owner,"Итог команды неизвестен. Автоматического повторного выполнения не будет.",title);
                return;
            }
            if(result!="OK")
            {
                MessageBox.Show(owner,result switch {
                    "PERMISSION"=>"Для действия нужны права root.",
                    "UNSUPPORTED"=>"Право записи, служба или поддерживаемый локальный API недоступны.",
                    "AUTH"=>"Не удалось подтвердить API AdGuard Home. Проверьте порт и данные для входа.",
                    _=>"Команда завершилась ошибкой или её результат не удалось подтвердить."
                },title);
                return;
            }
            MemorySample after;
            try { after=await operations.ReadMemory(password,before,timeout.Token); }
            catch
            {
                MessageBox.Show(owner,"Команда выполнена. Повторный замер недоступен. Результат не подтверждён повторной проверкой.",title);
                return;
            }
            memorySample=after;
            memoryCounters=after.Mem;
            memoryObserved=after.Time;
            MemoryChanged?.Invoke();
            UpdateMemoryWindow();
            string service=action==MemoryAction.DnsmasqRestart?"dnsmasq":"AdGuard Home";
            var rows=new[]{
                ResultRow("Использовано",before.Used,after.Used),
                ResultRow("Доступно",before.Get("MemAvailable"),after.Get("MemAvailable")),
                ResultRow("Файловый кэш",before.Get("Cached"),after.Get("Cached")),
                action==MemoryAction.FileCache ? "" : ResultRow("RSS "+service,ServiceRss(before),ServiceRss(after)),
                action==MemoryAction.DnsCache ? "Количество записей DNS-кэша не предоставляется этим интерфейсом." : ""
            };
            MessageBox.Show(owner,$"Команда завершена. Повторный замер получен.\n{before.Time.LocalDateTime:HH:mm:ss} → {after.Time.LocalDateTime:HH:mm:ss}\n\n"+
                string.Join("\n",rows.Where(x=>x.Length>0)),title);

            long? ServiceRss(MemorySample m)
            {
                var matching=m.Processes.Where(p=>p.Name==service).ToArray();
                return matching.Length>0 ? matching.Sum(p=>p.Rss) : null;
            }
        }
        catch(Exception) {MessageBox.Show(owner,"Предварительная проверка не завершена. Команда не отправлена.",title);}
        finally
        {
            deviceOperation=false;
            auth=null;
        }
    }

    private static string ResultRow(string label,long? before,long? after) =>
        $"{label} · {MemoryWindow.Mib(before)} → {MemoryWindow.Mib(after)}"+
        (before is long b && after is long a ? $" ({(a-b)/1024d:+0.0;-0.0;0.0} МиБ)" : "");

    private static bool ReadAdGuardCredentials(Window owner,out int port,out string? auth)
    {
        port=0; auth=null;
        var dialog=new Window{Owner=owner,Title="Локальный API AdGuard Home",Width=390,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var panel=new StackPanel{Margin=new Thickness(14)};
        var portBox=new TextBox{Text="3000"};
        var username=new TextBox{MaxLength=128};
        var secret=new PasswordBox{MaxLength=256};
        foreach(var (label,input) in new (string,Control)[]{("HTTP-порт на роутере",portBox),("Имя пользователя",username),("Пароль",secret)})
        {
            panel.Children.Add(new TextBlock{Text=label});
            panel.Children.Add(input);
        }
        panel.Children.Add(new TextBlock{TextWrapping=TextWrapping.Wrap,Text="Подключение идёт через SSH к локальному HTTP API AdGuard Home."});
        var activate=MemoryWindow.Button("Продолжить");
        activate.IsDefault=true;
        activate.Click+=(_,_)=>{if(int.TryParse(portBox.Text,out int n) && n is >0 and <=65535) dialog.DialogResult=true;};
        panel.Children.Add(activate);
        dialog.Content=panel;
        if(dialog.ShowDialog()!=true) return false;
        port=int.Parse(portBox.Text,System.Globalization.CultureInfo.InvariantCulture);
        if(username.Text.Contains(':') || username.Text.Any(char.IsControl)) return false;
        if(username.Text.Length>0 || secret.Password.Length>0)
        {
            byte[] credentials=Encoding.UTF8.GetBytes(username.Text+":"+secret.Password);
            try { auth=Convert.ToBase64String(credentials); }
            finally { CryptographicOperations.ZeroMemory(credentials); secret.Clear(); }
        }
        return true;
    }
}

public sealed partial class Router
{
    internal static async Task<string> ChangeMemory(Profile profile,string? password,MemoryAction action,
        bool permitted,int port,string? auth,CancellationToken token)
    {
        if(!permitted) throw new InvalidOperationException("Режим чтения.");
        string command=action switch
        {
            MemoryAction.FileCache=>"""
                [ -w /proc/sys/vm/drop_caches ] && command -v sync >/dev/null || result UNSUPPORTED
                sync && printf '1\n' > /proc/sys/vm/drop_caches || result FAILED
                """,
            MemoryAction.DnsCache=>AdGuardClear(port,auth),
            MemoryAction.AdGuardRestart=>RestartMemoryService("adguardhome","AdGuardHome"),
            MemoryAction.DnsmasqRestart=>RestartMemoryService("dnsmasq","dnsmasq"),
            _=>throw new ArgumentOutOfRangeException(nameof(action))
        };
        string header="""
            export LC_ALL=C
            PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
            exec 2>/dev/null
            result(){ printf '%s\n' "$1"; exit 0; }
            [ "$(id -u)" = 0 ] || result PERMISSION
            """;
        var raw=await RunMemoryScript(profile,password,header+"\n"+command+"\nresult OK",token);
        return raw.Trim() is "OK" or "PERMISSION" or "UNSUPPORTED" or "AUTH" ? raw.Trim() : "FAILED";
    }

    private static string RestartMemoryService(string service,string processName)=>$$"""
        service=/etc/init.d/{{service}}
        if [ ! -x "$service" ] && [ "{{service}}" = adguardhome ]; then service=/etc/init.d/AdGuardHome; fi
        [ -x "$service" ] && command -v pidof >/dev/null || result UNSUPPORTED
        before=$(pidof {{processName}}) || result UNSUPPORTED
        "$service" restart >/dev/null || result FAILED
        for try in 1 2 3 4 5; do
            after=$(pidof {{processName}}) || after=
            gone=yes
            for old in $before; do case " $after " in *" $old "*) gone=no ;; esac; done
            if [ -n "$after" ] && [ "$gone" = yes ]; then result OK; fi
            sleep 1
        done
        result FAILED
        """;

    private static string AdGuardClear(int port,string? auth)
    {
        if(port is <=0 or >65535 || auth is not null &&
            (auth.Length>1536 || !System.Text.RegularExpressions.Regex.IsMatch(auth,@"\A[A-Za-z0-9+/]+={0,2}\z")))
            throw new ArgumentException("Некорректные данные локального API.");
        string authorization=auth==null ? "":$"header = \"Authorization: Basic {auth}\"";
        return $$"""
            for tool in curl netstat awk jsonfilter; do command -v "$tool" >/dev/null || result UNSUPPORTED; done
            [ "$(netstat -lnpt 2>/dev/null | awk '$1~/^tcp6?$/ && $4~/^(127\.0\.0\.1|0\.0\.0\.0|::):{{port}}$/ &&
                $6=="LISTEN" && $NF~/^[1-9][0-9]*\/AdGuardHome$/ {count++} END {print count+0}')" = 1 ] || result UNSUPPORTED
            query() {
                curl -q --noproxy '*' -f -sS --connect-timeout 2 --max-time 4 --max-filesize 32768 --config - "$@" <<'AUTH_CFG'
            {{authorization}}
            AUTH_CFG
            }
            reply=$(query 'http://127.0.0.1:{{port}}/control/status') || result AUTH
            version=$(printf '%s\n' "$reply" | jsonfilter -e '@.version')
            case "$version" in
                v0.107.*|v0.108.*|0.107.*|0.108.*) ;;
                *) result UNSUPPORTED ;;
            esac
            query -X POST 'http://127.0.0.1:{{port}}/control/cache_clear' >/dev/null || result FAILED
            """;
    }
}
