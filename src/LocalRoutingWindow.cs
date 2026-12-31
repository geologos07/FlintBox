// SPDX-License-Identifier: MPL-2.0
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private static void AddPriorityEditor(NetworkSettingsDialog dialog,NetworkConfig config,string[] members)
    {
        if(config.Get("global","mode")!="failover") return;
        dialog.Button("Порядок резервирования",_=>{
            dialog.Explain("Место 1 — основной канал. При изменении порядка сохраняется исходный набор метрик. Новые приоритеты применит штатная служба kmwan при следующем запуске.");
            var fields=members.Select((link,i)=>(link,field:dialog.Field($"{link} · место", (i+1).ToString())))
                .ToDictionary(x=>x.link,x=>x.field);
            dialog.ApplyButton("Сохранить приоритеты",()=>LocalRouting.Priorities(config,
                fields.ToDictionary(pair=>pair.Key,pair=>pair.Value.Text)));
            return Task.CompletedTask;
        });
    }

    private static void AddSegmentEditor(NetworkSettingsDialog dialog)
    {
        dialog.Button("Подсети LAN · VLAN и изоляция",async token=>{
            var config=await dialog.Read("network",token);
            foreach(string name in config.Sections("interface").Where(n=>n=="lan" || config.Get(n,"vlan_id")!=null))
            {
                string? vlan=config.Get(name,"vlan_id");
                string state=config.Get(name,"disabled")=="1"?"отключена":"разрешена в UCI";
                dialog.Explain($"{name} · {state} · {config.Get(name,"device")} · VLAN {vlan??"без тега"} · {config.Get(name,"ipaddr")}/{config.Get(name,"netmask")}");
                if(name is not ("guest" or "iot") || config.Get(name,"disabled")!="1" || vlan==null) continue;
                var field=dialog.Field($"{name} · ID VLAN",vlan);
                var isolate=new CheckBox{Content="Изоляция подсети",IsChecked=config.Get(name,"isolate")=="1"};
                dialog.Add(isolate);
                dialog.ApplyButton("Сохранить "+name,()=>LocalRouting.Segment(config,name,field.Text,isolate.IsChecked==true));
            }
            dialog.Explain("Доступна подготовка отключённых сетей guest и iot без проводных портов. Действующие подсети и назначения портов здесь защищены от изменения.");
        });
    }

    private static async Task AddIpv6Editor(NetworkSettingsDialog dialog,CancellationToken token)
    {
        var config=await dialog.Read("glipv6",token);
        bool dormant=config.Get("globals","enabled")=="0";
        dialog.Explain("Профили GL.iNet сохраняются отдельно от действующих интерфейсов. Проверьте правила межсетевого экрана перед ручным применением профиля IPv6.");
        foreach(string name in new[]{"wan","secondwan","lan"})
        {
            if(config.Values.GetValueOrDefault(name)!="interface") continue;
            bool lan=name=="lan";
            string? mode=config.Get(name,lan?"mode":"addrmode");
            string? currentDns=config.Get(name,"dnsmode");
            var modes=lan?LocalRouting.LanModes:new[]{"auto","static"};
            dialog.Explain($"{name} · {mode??"режим неизвестен"} · DNS {currentDns??"неизвестно"}");
            if(!dormant || !modes.Contains(mode) || currentDns is not ("auto" or "manual")) continue;
            dialog.Button("Профиль IPv6 · "+name,_=>{
                var edit=new NetworkSettingsDialog("IPv6 · "+name,dialog.Read,dialog.Apply){Owner=dialog};
                var choice=edit.Select("Режим",new ComboBox{ItemsSource=modes,SelectedItem=mode});
                var ip=edit.Field("Адрес с длиной префикса",config.Get(name,"ip6addr"));
                var gw=lan?null:edit.Field("Шлюз IPv6",config.Get(name,"ip6gw"));
                var dns=edit.Field("DNS · до двух адресов через пробел, пусто для автоматического режима",
                    currentDns=="manual"?config.Get(name,"dns")?.Replace('#',' '):"");
                void RefreshFields(){
                    ip.IsEnabled=choice.SelectedItem as string=="static";
                    if(gw!=null) gw.IsEnabled=ip.IsEnabled;
                    dns.IsEnabled=choice.SelectedItem as string!="relay";
                }
                choice.SelectionChanged+=(_,_)=>RefreshFields();
                RefreshFields();
                edit.Explain("Профиль сохранится без изменения состояния IPv6, перезапуска сети и применения правил к клиентам.");
                edit.ApplyButton("Сохранить профиль",()=>LocalRouting.Ipv6(config,name,choice.SelectedItem as string,ip.Text,gw?.Text??"",dns.Text));
                edit.ShowDialog();
                return Task.CompletedTask;
            });
        }
    }
}
