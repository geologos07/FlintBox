// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private void OpenLocalSystem()
    {
        if(session is null || failed) return;
        var dialog=CreateNetworkDialog("Система · Время и локальный доступ");
        dialog.Button("Состояние служб и локального доступа",async ct=>
        {
            if(!GetOperationPassword(out var password)) throw new OperationCanceledException();
            dialog.Explain(await Operations.LocalStatus(password,ct));
        });
        AppendLocalAccess(dialog);
        dialog.Button("Часовой пояс",async ct=>
        {
            var config=await dialog.Read("system",ct);
            string? current=config.Get("@system[0]","zonename");
            dialog.Explain($"Текущий пояс — {current??"не указан"}. Доступны UTC и российские часовые пояса. При автоматическом определении, включённой перезагрузке по расписанию или конфликте с zoneinfo изменение блокируется.");
            var zone=dialog.Select("Часовой пояс роутера",new ComboBox{ItemsSource=LocalManagement.Zones.Keys,SelectedItem=current});
            dialog.ApplyButton("Изменить часовой пояс",()=>LocalManagement.Zone(config,zone.SelectedItem as string));
        });
        dialog.Button("Серверы времени chrony",async ct=>
        {
            var config=await dialog.Read("chrony",ct);
            var sources=config.Sections("pool").Concat(config.Sections("server")).ToArray();
            if(sources.Length==0) throw new InvalidDataException("Нет настроенных серверов или пулов chrony.");
            dialog.Explain("Изменение затронет только выбранную запись. Источники DHCP и параметры NTS сохранятся.");
            foreach(var section in sources)
            {
                string host=config.Get(section,"hostname")??"";
                if(config.Get(section,"nts") is "1" or "yes" or "true")
                { dialog.Explain($"{section} · {host} · NTS, только просмотр"); continue; }
                var address=dialog.Field(section+" · имя или IPv4",host);
                var burst=new CheckBox{Content="Ускоренный начальный опрос (iburst)",IsChecked=config.Get(section,"iburst") is "1" or "yes" or "true"};
                dialog.Add(burst);
                dialog.ApplyButton("Сохранить "+section,()=>LocalManagement.TimeSource(config,section,address.Text,burst.IsChecked==true));
            }
        });
        dialog.ShowDialog();
    }

    private void AddWanProfiles(NetworkSettingsDialog dialog)
    {
        dialog.Button("GL.iNet Multi-WAN · резервирование и веса",async ct=>
        {
            var config=await dialog.Read("kmwan",ct);
            var members=LocalManagement.Members(config);
            if(!GetOperationPassword(out var password)) throw new OperationCanceledException();
            dialog.Explain(await Operations.LocalStatus(password,ct));
            dialog.Explain("Меньшая метрика даёт больший приоритет в режиме резервирования. Для балансировки укажите относительный вес от 1 до 10. Указаны настроенные каналы, связь с провайдером проверяется отдельно.");
            var modes=new Dictionary<string,string>{{"failover","Резервирование"},{"balance","Балансировка нагрузки"}};
            var mode=dialog.Select("Режим",new ComboBox{ItemsSource=modes,DisplayMemberPath="Value",SelectedValuePath="Key",SelectedValue=config.Get("global","mode")});
            var fields=members.ToDictionary(s=>s,s=>dialog.Field($"{s} · метрика {config.Get(s,"metric")} · вес",config.Get(s,"weight")));
            void Enable(){foreach(var f in fields.Values) f.IsEnabled=mode.SelectedValue as string=="balance";}
            mode.SelectionChanged+=(_,_)=>Enable();
            Enable();
            dialog.Explain("Веса вступают в силу при следующем подключении канала. Предварительная настройка доступна с одним активным WAN без IPv6. При нескольких действующих каналах изменение заблокировано для защиты маршрутов.");
            AddPriorityEditor(dialog,config,members);
            dialog.ApplyButton("Применить режим",()=>LocalManagement.MultiWan(config,mode.SelectedValue as string,fields.ToDictionary(pair=>pair.Key,pair=>pair.Value.Text)));
        });
        dialog.Button("IPv6 · параметры каналов и LAN",async ct=>
        {
            var config=await dialog.Read("network",ct);
            if(!GetOperationPassword(out var password)) throw new OperationCanceledException();
            dialog.Explain(await Operations.LocalStatus(password,ct));
            foreach(string item in config.Sections("interface").Where(n=>config.Get(n,"proto")=="dhcpv6" || config.Get(n,"ip6assign")!=null))
            {
                var state=config.Get(item,"disabled")=="1"?"отключён":"разрешён в network";
                var prefix=config.Get(item,"ip6assign")??config.Get(item,"reqprefix")??"авто";
                dialog.Explain($"{item}   ·   {state}   ·   {config.Get(item,"proto")}   ·   префикс {prefix}");
            }
            await AddIpv6Editor(dialog,ct);
        });
    }
}

internal sealed partial class DeviceOperations
{
    internal Task<string> LocalStatus(string? password,CancellationToken token)
    {
        RequireUci(DeviceOperation.ConfigRead);
        return Router.QueryLocalStatus(Connection,password,token);
    }
}

public sealed partial class Router
{
    internal static async Task<string> QueryLocalStatus(Profile profile,string? password,CancellationToken token)
    {
        const string query="""
            supported || result PLATFORM
            get(){ uci -q get "$1" || printf '?'; }
            bool(){ case "$(get "$1")" in 1|on|yes|true) printf 'да';; 0|off|no|false) printf 'нет';; *) printf 'не указано';; esac; }
            printf 'Время Flint  %s  ·  %s\n' "$(date '+%d.%m.%Y %H:%M:%S %z')" "$(get 'system.@system[0].zonename')"
            if pidof chronyd >/dev/null; then
                printf 'chronyd запущен'
                ref=$(chronyc -n tracking 2>/dev/null | awk -F: '/^Stratum/{print $2+0}')
                case "$ref" in ''|0) echo ' · синхронизация не подтверждена';; *) printf ' · stratum %s\n' "$ref";; esac
            else echo 'chronyd не обнаружен'; fi
            printf 'SSH  ·  порт %s  ·  вход по паролю %s  ·  пароль root %s\n' "$(get dropbear.main.Port)" "$(bool dropbear.main.PasswordAuth)" "$(bool dropbear.main.RootPasswordAuth)"
            printf 'Панель  ·  перенаправление на HTTPS %s  ·  язык %s\n' "$(bool oui-httpd.main.redirect_https)" "$(get oui-httpd.main.lang)"
            printf 'IPv6 GL.iNet  ·  %s  ·  LAN %s  ·  WAN %s\n' "$(bool glipv6.globals.enabled)" "$(get glipv6.lan.mode)" "$(get glipv6.wan.addrmode)"
            echo 'Состояние по данным kmwan'
            if [ -r /proc/gl-kmwan/config ]; then
                awk -F: '$1~/^(wan|secondwan|wwan|tethering)$/ && $2~/^(online|offline)$/ {print $1 "  ·  " $2; n++} END{if(!n)print "Нет данных о каналах"}' /proc/gl-kmwan/config
            else echo 'Источник недоступен'; fi
            result OK
            """;
        var text=await RunNetworkScript(profile,password,NetworkChangesScripts.Common+"\n"+query,token);
        if(!text.EndsWith("\nFBX_NET OK",StringComparison.Ordinal) || text.Length>2048)
            throw new InvalidDataException("Не удалось прочитать состояние локальных служб.");
        return text[..^11];
    }
}
