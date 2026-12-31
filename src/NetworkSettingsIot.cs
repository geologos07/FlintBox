// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private void AppendIotAccessPoint(NetworkSettingsDialog dialog,NetworkConfig wireless) =>
        dialog.Button("Добавить точку доступа IoT",async token=>{
            NetworkConfig network=await dialog.Read("network",token);
            NetworkConfig firewall=await dialog.Read("firewall",token);
            if(network.Values.GetValueOrDefault("iot")!="interface")
                throw new InvalidDataException("Сначала подготовьте логический интерфейс iot на роутере.");
            var zones=firewall.Sections("zone").Where(section=>(firewall.Get(section,"network")??"")
                .Split(' ',StringSplitOptions.RemoveEmptyEntries).Contains("iot",StringComparer.Ordinal)).ToArray();
            if(zones.Length!=1 || firewall.Get(zones[0],"name")!="iot")
                throw new InvalidDataException("Для этого интерфейса нужна отдельная однозначная зона firewall iot.");
            var devices=wireless.Sections("wifi-device").Where(item=>!item.StartsWith('@')).ToArray();
            if(devices.Length==0) throw new InvalidDataException("Поддерживаемые радио Wi-Fi не найдены.");
            var radio=dialog.Select("Радиомодуль IoT",new ComboBox{ItemsSource=devices,SelectedIndex=0});
            var ssid=dialog.Field("SSID сети IoT");
            var password=new PasswordBox{MinHeight=28,MaxLength=63};
            dialog.Explain("Пароль WPA2");
            dialog.Add(password);
            dialog.Explain("Точка подключится к существующему интерфейсу iot. Изоляция клиентов точки включена.");
            dialog.Button("Создать точку доступа",async applyToken=>{
                if(radio.SelectedItem is not string selected || !devices.Contains(selected) ||
                    System.Text.Encoding.UTF8.GetByteCount(ssid.Text) is <1 or >32 ||
                    password.Password.Length is <8 or >63 || password.Password.Any(ch=>ch is <' ' or >'~'))
                    throw new InvalidDataException("Проверьте радиомодуль, длину SSID и пароль.");
                if((await dialog.Read("network",applyToken)).Digest!=network.Digest ||
                    (await dialog.Read("firewall",applyToken)).Digest!=firewall.Digest)
                    throw new InvalidDataException("Интерфейс или firewall изменились. Обновите снимок.");
                string section=NetworkInput.Name("fbx_iot_"+selected);
                var edit=new NetworkEdit(wireless).Create(section,"wifi-iface").Set(section,"device",selected)
                    .Set(section,"mode","ap").Set(section,"network","iot").Set(section,"ssid",ssid.Text)
                    .Set(section,"encryption","psk2").Set(section,"key",password.Password)
                    .Set(section,"isolate","1").Set(section,"disabled","0");
                var status=await dialog.Apply(dialog,edit.Build($"Создать точку Wi-Fi для существующей сети IoT через {selected}?"),applyToken);
                dialog.ShowMessage(status);
            });
        });
}

