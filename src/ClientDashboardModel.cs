// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Sockets;

namespace FlintBox;

internal enum ClientGroup { Online, Offline, Unknown }

internal sealed record ClientDashboardRow(Client Device, ClientPanelEntry? Stats, ClientGroup Group,
    bool Self, bool? Reserved, string? Reservation, bool? Blocked, bool CanReserve, bool CanBlock, bool Bits)
{
    public string Name => Device.Name;
    public string Mac => Device.Mac;
    public string Ip => Device.Ip;
    public string Status => Self ? "Этот ПК" : Device.Status;
    private ClientKind? Kind => ClientKind.All.FirstOrDefault(kind => kind.Id == Stats?.DeviceClass);
    public string KindLabel => Kind?.Label ?? "Тип не указан";
    public string Icon => Kind?.Icon ?? LegacyIcon;
    private string LegacyIcon => Self ? "\uE7F4" : Stats?.DeviceClass?.ToLowerInvariant() switch
    {
        "phone" or "iphone" or "android" or "mobile" or "smartphone" => "\uE8EA",
        "printer" => "\uE749", "laptop" or "macbook" or "notebook" => "\uE7F8",
        "computer" or "desktop" or "pc" or "mac" or "windows" => "\uE7F4",
        "router" or "ap" or "gateway" => "\uE968", "tv" => "\uE7F4", _ => "\uE772"
    };
    public string Point => Device.AccessPoint is not ("—" or "Не определена") ? Device.AccessPoint :
        Stats is { Online:true } ? "Flint 2" : Device.AccessPoint;
    public string Link => Device.Band is not ("—" or "") ? "Wi-Fi " + Device.Band.Replace('.',',') + " ГГц" :
        Stats?.Type switch { 0 or 3 or 15 => "Wi-Fi 2,4 ГГц", 1 or 4 or 16 => "Wi-Fi 5 ГГц",
            2 or 17 or 18 or 19 => "Ethernet", 11 or 12 => "Wi-Fi 6 ГГц", _ => "—" };
    public string MacNote => Reserved==true && Reservation!=Ip ? "⚠" :
        Mac.Length==17 && "2367ABEFabef".Contains(Mac[1]) ? (Reserved==true || Blocked==true ? "⚠" : "ⓘ") : "";
    public string MacHelp => (Reserved==true && Reservation!=Ip ? $"Зарезервирован другой IP ({Reservation}). " : "") +
        (Mac.Length==17 && "2367ABEFabef".Contains(Mac[1]) ? "Локальный MAC может измениться. Проверьте привязки и ограничения." : Mac);
    public string ReserveHelp => Reserved switch { true => $"Резерв IPv4 · {Reservation}. Открыть настройки", false => "Настроить резерв IPv4", _ => "Нет подтверждённых данных DHCP" };
    public string BlockHelp => Self ? "Этот ПК управляет роутером. Блокировка запрещена." :
        !CanBlock ? "Нужны активный чёрный список, права изменения и подтверждённый управляющий ПК." :
        Blocked==true ? "Убрать из чёрного списка" : "Добавить в чёрный список";
    public string Down => Speed(Stats is {Online:true} ? Stats.Rx : null, Bits);
    public string Up => Speed(Stats is {Online:true} ? Stats.Tx : null, Bits);
    public string Received => Format(Stats?.TotalRx,false);
    public string Sent => Format(Stats?.TotalTx,false);
    public string Radio => $"{Device.Standard}  ·  {Device.Signal}" + (Device.Signal=="—" ? "" : " дБм");
    public string Channel => $"{Device.FrequencyMHz?.ToString()??"—"} МГц  ·  канал {Device.Channel?.ToString()??"—"}  ·  {Device.WidthMHz?.ToString()??"—"}{(Device.RadioWidthOnly?"*":"")} МГц";
    public string Rates => $"RX {Device.RxMbps?.ToString()??"—"}  /  TX {Device.TxMbps?.ToString()??"—"}";
    public string SearchText => $"{Name} {Ip} {Mac} {Status} {Point} {Device.Band} {Link} {Radio} {Channel} {KindLabel} {Device.Status} {Stats?.Name}";
    internal static string Speed(double? v,bool bits) => v.HasValue ? Format(bits ? v*8 : v,bits)+"/с" : "—";
    static string Format(double? v,bool bits)
    {
        if(v==null) return "—";
        double step=bits?1000:1024, value=v.Value;
        int n=0;
        while(value>=step && n<6){ value/=step; n++; }
        string[] units=bits ? ["бит","Кбит","Мбит","Гбит","Тбит","Пбит","Эбит"] : ["Б","КиБ","МиБ","ГиБ","ТиБ","ПиБ","ЭиБ"];
        return $"{value:F2} {units[n]}";
    }
}

internal static class ClientDashboardModel
{
    static long Address(string? ip) => IPAddress.TryParse(ip,out var value) && value.AddressFamily==AddressFamily.InterNetwork
        ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(value.GetAddressBytes()) : long.MaxValue;

    internal static ClientDashboardRow[] Build(IEnumerable<Client> observed,ClientPanelSnapshot? snapshot,
        bool writable,bool bits,string query,int sort)
    {
        var devices=observed.ToDictionary(c=>c.Mac,StringComparer.OrdinalIgnoreCase);
        var stats=(snapshot?.Clients??[]).ToDictionary(c=>c.Mac,StringComparer.OrdinalIgnoreCase);
        foreach(var s in stats.Values)
            devices.TryAdd(s.Mac,new(string.IsNullOrWhiteSpace(s.Name)?"Без имени":s.Name,
                string.IsNullOrWhiteSpace(s.Ip)?"—":s.Ip,s.Mac,"—","—","—","—",null,null,null,null,null,false));
        // A blocked MAC can disappear from the offline cache. Keep a way to undo the restriction.
        if(snapshot?.Blocked is {} denied)
            foreach(string mac in denied)
                devices.TryAdd(mac,new("Чёрный список","—",mac,"Нет регистрации","—","—","—",null,null,null,null,null,false));
        var own=stats.Values.Where(s=>s.Online && Address(s.Ip)!=long.MaxValue && s.Ip==snapshot?.OwnIp).ToArray();
        var rows=devices.Values.Select(device=>{
            stats.TryGetValue(device.Mac,out var s);
            bool registered=device.Status is "Подключён по Wi-Fi" or "В сети" || device.AccessPoint is "Flint 2" or "MikroTik AP";
            var group=registered || s?.Online==true ? ClientGroup.Online : s!=null ? ClientGroup.Offline : ClientGroup.Unknown;
            var client=device with {
                Name=s?.Name is {Length:>0} name && name!="—" ? name : device.Name,
                Ip=s is {Online:true} && Address(s.Ip)!=long.MaxValue ? s.Ip : device.Ip,
                Status=registered || s==null ? device.Status : s.Online ? "В сети" : "Отключён"
            };
            bool self=own.Length==1 && device.Mac.Equals(own[0].Mac,StringComparison.OrdinalIgnoreCase);
            string? reservation=snapshot?.Reservations?.GetValueOrDefault(device.Mac);
            bool? reserved=snapshot?.Reservations?.ContainsKey(device.Mac);
            bool? blocked=snapshot?.Blocked?.Contains(device.Mac);
            return new ClientDashboardRow(client,s,group,self,reserved,reservation,blocked,
                writable && reserved.HasValue && (reserved.Value || Address(client.Ip)!=long.MaxValue),
                writable && blocked.HasValue && snapshot?.Mode=="black" && own.Length==1 && !self &&
                client.Ip!=snapshot.OwnIp && (s?.Online==true || blocked.Value),bits);
        }).Where(x=>x.SearchText.Contains(query.Trim(),StringComparison.OrdinalIgnoreCase));
        var ordered=sort switch
        {
            1=>rows.OrderBy(r=>r.Name,StringComparer.CurrentCultureIgnoreCase),
            2=>rows.OrderBy(r=>Address(r.Ip)),
            3=>rows.OrderByDescending(r=>r.Stats is {Online:true} ? r.Stats.Rx : null),
            4=>rows.OrderByDescending(r=>r.Stats is {Online:true} ? r.Stats.Tx : null),
            5=>rows.OrderByDescending(r=>r.Stats?.TotalRx),
            6=>rows.OrderByDescending(r=>r.Stats?.TotalTx),
            _=>rows.OrderByDescending(r=>r.Self)
        };
        // The order of ubus records and point registrations is not stable between polls.
        // Keep equal sort keys deterministic, including the default group after this PC.
        return ordered.ThenBy(r=>r.Mac,StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
