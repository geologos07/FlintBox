// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    internal void OpenAdvancedNetwork(object sender,RoutedEventArgs e)
    {
        if(session is null || failed) return;
        var dialog=CreateNetworkDialog("Firewall, маршрутизация и WAN");
        dialog.Button("Правило firewall",async ct=>{
            NetworkConfig config=await dialog.Read("firewall",ct);
            var zones=config.Sections("zone").Select(item=>config.Get(item,"name")).OfType<string>().Distinct().ToArray();
            if(zones.Length<2) throw new InvalidDataException("Для настройки правила нужны хотя бы две зоны firewall.");
            var from=dialog.Select("Входная зона",new ComboBox{ItemsSource=zones,SelectedIndex=0});
            var to=dialog.Select("Выходная зона",new ComboBox{ItemsSource=zones,SelectedIndex=1});
            var source=dialog.Field("IPv4 источника");
            var port=dialog.Field("Порт назначения");
            var protocol=dialog.Select("Протокол",new ComboBox{ItemsSource=new[]{"tcp","udp"},SelectedIndex=0});
            var action=dialog.Select("Действие",new ComboBox{ItemsSource=new[]{"REJECT","DROP","ACCEPT"},SelectedIndex=0});
            dialog.ApplyButton("Добавить правило firewall",()=>{
                string section=NewAdvancedName("rule");
                return new NetworkEdit(config).Create(section,"rule")
                    .Set(section,"name",section).Set(section,"family","ipv4")
                    .Set(section,"src",NetworkInput.Name((string)from.SelectedItem))
                    .Set(section,"dest",NetworkInput.Name((string)to.SelectedItem))
                    .Set(section,"src_ip",NetworkInput.Ip4(source.Text))
                    .Set(section,"dest_port",NetworkInput.Port(port.Text))
                    .Set(section,"proto",(string)protocol.SelectedItem).Set(section,"target",(string)action.SelectedItem)
                    .Build("Добавить указанное правило firewall?");
            });
            AddManagedRuleRemoval(dialog,config,"rule");
        });
        dialog.Button("Проброс порта NAT",async ct=>{
            NetworkConfig config=await dialog.Read("firewall",ct);
            if(!config.Sections("zone").Select(item=>config.Get(item,"name")).Contains("wan") ||
               !config.Sections("zone").Select(item=>config.Get(item,"name")).Contains("lan"))
                throw new InvalidDataException("Зоны WAN и LAN не найдены.");
            var publicPort=dialog.Field("Внешний порт WAN");
            var target=dialog.Field("IPv4 назначения в LAN");
            var privatePort=dialog.Field("Порт назначения");
            var protocol=dialog.Select("Протокол",new ComboBox{ItemsSource=new[]{"tcp","udp"},SelectedIndex=0});
            dialog.ApplyButton("Добавить проброс",()=>{
                string entry=NewAdvancedName("dnat");
                string ext=NetworkInput.Port(publicPort.Text);
                string proto=(string)protocol.SelectedItem;
                if(config.Sections("redirect").Any(item=>config.Get(item,"src")=="wan" && config.Get(item,"src_dport")==ext &&
                    (config.Get(item,"proto")??"tcp udp").Split(' ').Contains(proto)))
                    throw new InvalidDataException("Для этого внешнего порта и протокола уже есть правило.");
                return new NetworkEdit(config).Create(entry,"redirect").Set(entry,"name",entry).Set(entry,"target","DNAT")
                    .Set(entry,"family","ipv4").Set(entry,"src","wan").Set(entry,"dest","lan")
                    .Set(entry,"src_dport",ext).Set(entry,"dest_ip",NetworkInput.Ip4(target.Text))
                    .Set(entry,"dest_port",NetworkInput.Port(privatePort.Text)).Set(entry,"proto",proto)
                    .Build($"Открыть доступ из WAN через порт {ext}?");
            });
            AddManagedRuleRemoval(dialog,config,"redirect");
        });
        dialog.Button("Статический маршрут IPv4",async ct=>{
            NetworkConfig config=await dialog.Read("network",ct);
            var iface=dialog.Select("Логический интерфейс",new ComboBox{ItemsSource=config.Sections("interface")
                .Where(item=>!item.StartsWith('@')).ToArray(),SelectedIndex=0});
            var destination=dialog.Field("Адрес назначения");
            var prefix=dialog.Field("Длина префикса","32");
            var gateway=dialog.Field("IPv4 шлюза");
            var metric=dialog.Field("Метрика","10");
            dialog.ApplyButton("Добавить маршрут",()=>{
                if(!IsCount(prefix.Text,1,32) || !IsCount(metric.Text,1,65535) || iface.SelectedItem is not string link)
                    throw new InvalidDataException("Проверьте параметры маршрута.");
                string ip=NetworkInput.Ip4(destination.Text);
                int p=int.Parse(prefix.Text,CultureInfo.InvariantCulture);
                uint hostMask=uint.MaxValue>>(p);
                if(p<32 && (NetworkInput.IpNumber(ip)&hostMask)!=0)
                    throw new InvalidDataException("Укажите сетевой адрес для выбранного префикса.");
                string entry=NewAdvancedName("route");
                return new NetworkEdit(config).Create(entry,"route").Set(entry,"interface",NetworkInput.Name(link))
                    .Set(entry,"target",ip+"/"+p.ToString(CultureInfo.InvariantCulture))
                    .Set(entry,"gateway",NetworkInput.Ip4(gateway.Text)).Set(entry,"metric",metric.Text)
                    .Build($"Добавить маршрут {ip}/{p} через выбранный шлюз?");
            });
            AddManagedRuleRemoval(dialog,config,"route");
        });
        dialog.Button("PPPoE и профиль Ethernet WAN",async ct=>{
            NetworkConfig config=await dialog.Read("network",ct);
            if(!config.Values.TryGetValue("wan",out string? type) || type!="interface")
                throw new InvalidDataException("Логический WAN не найден.");
            string current=config.Get("wan","proto")??"";
            if(current is not ("pppoe" or "dhcp" or "static"))
                throw new InvalidDataException("Текущий профиль WAN не поддерживается.");
            string[] profiles=["dhcp","pppoe","static"];
            var protocol=dialog.Select("Профиль WAN",new ComboBox{ItemsSource=profiles,SelectedItem=current});
            var address=dialog.Field("Статический IPv4 WAN",config.Get("wan","ipaddr"));
            var mask=dialog.Field("Маска WAN",config.Get("wan","netmask")??"255.255.255.0");
            var gateway=dialog.Field("Шлюз провайдера",config.Get("wan","gateway"));
            var dns=dialog.Field("DNS WAN · IPv4 через пробел, пусто для автоматического получения",config.Get("wan","dns"));
            var user=dialog.Field("Логин PPPoE, пусто для сохранения");
            var password=new PasswordBox{MinHeight=28,MaxLength=128};
            dialog.Explain("Пароль PPPoE, пусто для сохранения");
            dialog.Add(password);
            void UpdateProtocol()
            {
                address.IsEnabled=mask.IsEnabled=gateway.IsEnabled=protocol.SelectedItem as string=="static";
                user.IsEnabled=password.IsEnabled=protocol.SelectedItem as string=="pppoe";
            }
            protocol.SelectionChanged+=(_,_)=>UpdateProtocol();
            UpdateProtocol();
            var mtu=dialog.Field("MTU, пусто для сохранения",config.Get("wan","mtu"));
            dialog.ApplyButton("Применить профиль WAN",()=>{
                string chosen=(string)protocol.SelectedItem;
                if(chosen=="pppoe" && current!="pppoe" && (user.Text.Length==0 || password.Password.Length==0))
                    throw new InvalidDataException("В новом профиле PPPoE нужны логин и пароль.");
                if(mtu.Text.Length!=0 && !IsCount(mtu.Text,576,1500))
                    throw new InvalidDataException("MTU должен быть от 576 до 1500.");
                var edit=new NetworkEdit(config).Set("wan","proto",chosen);
                if(chosen=="static") LocalManagement.StaticWan(edit,config,address.Text,mask.Text,gateway.Text);
                else if(current=="static") edit.Delete("wan","ipaddr").Delete("wan","netmask").Delete("wan","gateway");
                if(chosen=="static" || dns.Text!=(config.Get("wan","dns")??"") || current=="static")
                    LocalManagement.WanDns(edit,chosen,dns.Text);
                if(chosen=="pppoe" && user.Text.Length!=0) edit.Set("wan","username",user.Text);
                if(chosen=="pppoe" && password.Password.Length!=0) edit.Set("wan","password",password.Password);
                if(mtu.Text.Length!=0) edit.Set("wan","mtu",mtu.Text);
                return edit.Build($"Применить профиль {chosen} для WAN? Связь с интернетом может прерваться.");
            });
        });
        dialog.Button("Назначение физического порта WAN",async ct=>{
            NetworkConfig config=await dialog.Read("network",ct);
            string bridge=RequireSection(config,"device",item=>config.Get(item,"name")=="br-lan");
            string? old=config.Get("wan","device");
            if(old is null || !PhysicalPort(old)) throw new InvalidDataException("Текущий WAN не опознан как физический Ethernet-порт.");
            var ports=(config.Get(bridge,"ports")??"").Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if(ports.Length<2 || ports.Distinct().Count()!=ports.Length || ports.Contains(old) || ports.Any(p=>!PhysicalPort(p)))
                throw new InvalidDataException("Топология LAN не поддерживает безопасное переназначение порта.");
            if(config.Sections("bridge-vlan").Any() || config.Sections("interface").Any(s=>
                s is not ("wan" or "wan6") && config.Get(s,"device") is string d && (d==old || ports.Contains(d))))
                throw new InvalidDataException("Порт уже участвует в VLAN или отдельном интерфейсе.");
            var selected=dialog.Select("Порт LAN для роли WAN",new ComboBox{ItemsSource=ports,SelectedIndex=0});
            dialog.Explain("До применения отсоедините кабели от обоих портов. При попадании кабеля провайдера в мост LAN домашняя сеть может стать доступной извне. Управляйте роутером через другой порт.");
            dialog.ApplyButton("Поменять роли портов",()=>{
                string port=(string)selected.SelectedItem;
                var edit=new NetworkEdit(config).Delete(bridge,"ports");
                foreach(var value in ports.Where(value=>value!=port).Append(old)) edit.Add(bridge,"ports",value);
                edit.Set("wan","device",port);
                if(config.Get("wan6","device")==old) edit.Set("wan6","device",port);
                return edit.Build($"Обменять роли портов {old} и {port}?");
            });
        });
        AddWanProfiles(dialog);
        dialog.Button("Политики mwan3 · при наличии",async ct=>{
            NetworkConfig config=await dialog.Read("mwan3",ct);
            var policies=config.Sections("policy").Where(item=>!item.StartsWith('@')).ToArray();
            var defaults=config.Sections("rule").Where(item=>config.Get(item,"dest_ip") is "0.0.0.0/0" or "::/0").ToArray();
            if(policies.Length==0 || defaults.Length==0)
                throw new InvalidDataException("Служба mwan3 или настроенные политики по умолчанию не найдены.");
            dialog.Explain("Политики mwan3 доступны для просмотра. Для переключения используйте панель роутера.");
            foreach(var entry in defaults)
            {
                string policy=config.Get(entry,"use_policy") ?? "не задана";
                dialog.Explain($"{entry} · {config.Get(entry,"dest_ip")} → {policy}");
            }
        });
        dialog.ShowDialog();
    }

    private static void AddManagedRuleRemoval(NetworkSettingsDialog dialog,NetworkConfig config,string type)
    {
        var sections=config.Sections(type).Where(item=>item.StartsWith("fbxnet_",StringComparison.Ordinal)).ToArray();
        if(sections.Length==0) return;
        var selected=dialog.Select("Правило, добавленное FlintBox",new ComboBox{ItemsSource=sections,SelectedIndex=0});
        dialog.ApplyButton("Удалить выбранное правило",()=>{
            if(selected.SelectedItem is not string value || !sections.Contains(value)) throw new InvalidDataException("Выберите правило.");
            return new NetworkEdit(config).Delete(value).Build($"Удалить правило {value}?");
        });
    }

    private static string NewAdvancedName(string type)=>"fbxnet_"+type+"_"+Guid.NewGuid().ToString("N")[..12];
    private static bool PhysicalPort(string value)=>value is "wan" or "eth1" or "lan1" or "lan2" or "lan3" or "lan4" or "lan5";
}

