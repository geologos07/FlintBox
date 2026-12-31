// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private void AppendClientAccess(NetworkSettingsDialog dialog,Client client) =>
        dialog.Button("QoS и списки доступа",async ct=>{
            string mac=NetworkInput.Mac(client.Mac);
            NetworkConfig network=await dialog.Read("network",ct);
            NetworkConfig dhcp=await dialog.Read("dhcp",ct);
            if(network.Get("lan","device")!="br-lan" || network.Get("lan","ipaddr") is not string ip ||
                network.Get("lan","netmask") is not string mask || data?.Ipv6==true)
                throw new InvalidDataException("Для ограничений нужны поддерживаемая LAN и схема IPv4 без IPv6 WAN.");
            string lan=ClientAccessProfile.NetworkCidr(ip,mask);
            string? section=FindClientSection(dhcp,"host",mac);
            string? reserved=section is null?null:dhcp.Get(section,"ip");
            if (!GetOperationPassword(out var password)) throw new OperationCanceledException();
            var snapshot=await Operations.ReadManaged(password,"flintbox-client-rules",ct);
            var rules=ClientAccessProfile.Parse(snapshot.Content,lan);
            var original=rules.Rules.SingleOrDefault(rule=>rule.Mac==mac);
            var access=dialog.Select("Доступ клиента к внешним IPv4-адресам",
                new ComboBox{ItemsSource=new[] {"normal","allow","block"},SelectedItem=original?.Access??"normal"});
            var upload=dialog.Field("Лимит исходящих данных, КБ/с (0 без ограничения)",(original?.Upload??0).ToString(CultureInfo.InvariantCulture));
            var download=dialog.Field("Лимит входящих данных, КБ/с (0 без ограничения)",(original?.Download??0).ToString(CultureInfo.InvariantCulture));
            var allowOnly=new CheckBox{Content="Разрешать выход только MAC из списка",IsChecked=rules.AllowOnly,Margin=new(0,8,0,8)};
            dialog.Add(allowOnly);
            dialog.Explain("normal сохраняет обычный доступ, allow добавляет в список разрешённых, block блокирует выход. Для входящего лимита требуется DHCP-привязка.");
            dialog.Button("Сохранить QoS и списки",async applyToken=>{
                if(!int.TryParse(upload.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int up) ||
                    !int.TryParse(download.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int down))
                    throw new InvalidDataException("Лимит должен быть от 0 до 1 000 000 КБ/с.");
                if(down>0)
                {
                    if(reserved is null || reserved!=client.Ip || dhcp.Sections("host").Count(item=>dhcp.Get(item,"ip")==reserved)!=1)
                        throw new InvalidDataException("Нужна единственная действующая привязка адреса этого клиента.");
                    if((await dialog.Read("dhcp",applyToken)).Digest!=dhcp.Digest) throw new InvalidDataException("Настройки DHCP изменились.");
                    NetworkInput.RequireUnicastLanAddress(reserved,ip,mask);
                }
                if((await dialog.Read("network",applyToken)).Digest!=network.Digest) throw new InvalidDataException("Настройки LAN изменились.");
                var next=rules.Rules.Where(item=>item.Mac!=mac).ToList();
                var action=(string)access.SelectedItem;
                if(action!="normal" || up!=0 || down!=0) next.Add(new(mac,down>0?reserved:null,action,up,down));
                var updated=new ClientAccessProfile(lan,allowOnly.IsChecked==true,next);
                var config=new NetworkConfig("flintbox-client-rules",snapshot.Digest,new Dictionary<string,string>());
                dialog.ShowMessage(await dialog.Apply(dialog,new(config,updated.Render(),
                    $"Сохранить ограничения WAN и скорость для {mac}? Изменение общего списка может затронуть другие устройства.",Raw:true),applyToken));
            });
        });
}

