// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private void AppendWirelessSchedule(NetworkSettingsDialog dialog) =>
        dialog.Button("Расписание радио Wi-Fi",async ct=>{
            NetworkConfig wireless=await dialog.Read("wireless",ct);
            if(!GetOperationPassword(out var password)) throw new OperationCanceledException();
            var previous=await Operations.ReadManaged(password,"flintbox-wifi-schedule",ct);
            var devices=wireless.Sections("wifi-device").Where(item=>!item.StartsWith('@') &&
                (wireless.Get(item,"type")=="mac80211" || (wireless.Get(item,"type")=="mtk" && item is "mt798611" or "mt798612"))).ToArray();
            if(devices.Length==0) throw new InvalidDataException("Именованные радиомодули не найдены.");
            dialog.Explain("Расписание действует на весь радиомодуль, включая сеть IoT. Используется местное время роутера.");
            foreach(string device in devices)
            {
                string radio=NetworkInput.Name(device);
                string downTag=" # flintbox-wifi-down "+radio;
                string upTag=" # flintbox-wifi-up "+radio;
                var managed=previous.Content.Split('\n',StringSplitOptions.RemoveEmptyEntries);
                dialog.Button($"{radio} · {wireless.Get(radio,"band")??"диапазон неизвестен"}",_=>{
                    var off=dialog.Field("Время отключения (ЧЧ:ММ)",ExistingTime(downTag));
                    var on=dialog.Field("Время включения (ЧЧ:ММ)",ExistingTime(upTag));
                    var enabled=new CheckBox{Content="Включить ежедневное расписание",
                        IsChecked=managed.Any(line=>line.EndsWith(downTag,StringComparison.Ordinal)),Margin=new(0,8,0,8)};
                    dialog.Add(enabled);
                    dialog.ApplyButton("Сохранить расписание",()=>{
                        string content=radio+"\n";
                        if(enabled.IsChecked==true)
                        {
                            if(!TimeOnly.TryParseExact(off.Text,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var offTime) ||
                                !TimeOnly.TryParseExact(on.Text,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var onTime) ||
                                offTime==onTime)
                                throw new InvalidDataException("Укажите разные времена включения и отключения в формате ЧЧ:ММ.");
                            content+=FormattableString.Invariant($"{offTime.Minute} {offTime.Hour} * * * /sbin/wifi down {radio}{downTag}\n");
                            content+=FormattableString.Invariant($"{onTime.Minute} {onTime.Hour} * * * /sbin/wifi up {radio}{upTag}\n");
                        }
                        var config=new NetworkConfig("flintbox-wifi-schedule",previous.Digest,new Dictionary<string,string>());
                        return new(config,content,$"Изменить ежедневное расписание радио {radio}?",Raw:true);
                    });
                    return Task.CompletedTask;
                });
                string ExistingTime(string tag)
                {
                    var existing=managed.Where(line=>line.EndsWith(tag,StringComparison.Ordinal)).ToArray();
                    var parts=existing.Length==1?existing[0].Split(' ',StringSplitOptions.RemoveEmptyEntries):[];
                    return parts.Length>=5 && int.TryParse(parts[0],out int minute) && minute is >=0 and <60 &&
                        int.TryParse(parts[1],out int hour) && hour is >=0 and <24
                            ? FormattableString.Invariant($"{hour:00}:{minute:00}") : "";
                }
            }
        });
}

