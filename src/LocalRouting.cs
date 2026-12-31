// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace FlintBox;

internal static class LocalRouting
{
    internal static readonly string[] LanModes = ["native","relay","nat6","static"];

    internal static NetworkPlan Priorities(NetworkConfig config,IReadOnlyDictionary<string,string> ranks)
    {
        var channels=LocalManagement.Members(config);
        if(config.Get("global","mode")!="failover" || channels.Length!=ranks.Count)
            throw new InvalidDataException("Сначала выберите режим резервирования и обновите список каналов.");
        var metrics=channels.Select(key=>int.Parse(config.Get(key,"metric")!,CultureInfo.InvariantCulture)).ToArray();
        if(metrics.Distinct().Count()!=channels.Length || metrics.Any(m=>m>65535))
            throw new InvalidDataException("Текущие метрики должны быть разными и находиться в диапазоне 1–65535.");
        var used=new HashSet<int>();
        var edit=new NetworkEdit(config);
        var order=new string[channels.Length];
        foreach(var key in channels)
        {
            if(!ranks.TryGetValue(key,out var value) || !int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out int rank)
                || rank<1 || rank>channels.Length || !used.Add(rank))
                throw new InvalidDataException($"Укажите для каждого канала уникальное место от 1 до {channels.Length}.");
            order[rank-1]=key;
            string metric=metrics[rank-1].ToString(CultureInfo.InvariantCulture);
            if(config.Get(key,"metric")!=metric) edit.Set(key,"metric",metric);
        }
        if(channels.SequenceEqual(order)) throw new InvalidDataException("Порядок каналов не изменился.");
        return edit.Build("Сохранить порядок каналов "+string.Join(" → ",order)+"? При следующем штатном запуске kmwan применит метрики. Соединения сейчас не переключаются.");
    }

    private static string Address(string text,bool allowLinkLocal=false)
    {
        text=text.Trim();
        if(text.Contains('%') || text.Contains('.') || !IPAddress.TryParse(text,out var ip) ||
           ip.AddressFamily!=AddressFamily.InterNetworkV6 || ip.IsIPv6Multicast || ip.IsIPv4MappedToIPv6 ||
           ip.Equals(IPAddress.IPv6Any) || IPAddress.IsLoopback(ip) || ip.IsIPv6SiteLocal ||
           !allowLinkLocal && ip.IsIPv6LinkLocal || (ip.GetAddressBytes()[0] & 0xe0)!=0x20 &&
           (ip.GetAddressBytes()[0] & 0xfe)!=0xfc && !(allowLinkLocal && ip.IsIPv6LinkLocal))
            throw new InvalidDataException("Проверьте индивидуальный IPv6-адрес. Область интерфейса и IPv4 недопустимы.");
        return ip.ToString();
    }

    private static string Prefix(string input,bool lan)
    {
        var split=input.Trim().Split('/');
        if(split.Length!=2 || !int.TryParse(split[1],NumberStyles.None,CultureInfo.InvariantCulture,out var length) ||
            length<1 || length>128 || lan && length is <48 or >64)
            throw new InvalidDataException(lan?"Префикс LAN должен быть от /48 до /64.":"Введите адрес WAN с префиксом от /1 до /128.");
        var ip=Address(split[0]);
        var bytes=IPAddress.Parse(ip).GetAddressBytes();
        if(length<127 && (bytes[length/8] & (255 >> (length%8)))==0 && bytes.Skip(length/8+1).All(b=>b==0))
            throw new InvalidDataException("Укажите IPv6-адрес узла внутри сети.");
        return ip+"/"+length.ToString(CultureInfo.InvariantCulture);
    }

    internal static NetworkPlan Ipv6(NetworkConfig config,string section,string? mode,string ip,string gateway,string dns)
    {
        bool lan=section=="lan";
        if(config.Package!="glipv6" || config.Get("globals","enabled")!="0" ||
            section is not ("lan" or "wan" or "secondwan") || config.Values.GetValueOrDefault(section)!="interface" ||
            mode is null || !(lan?LanModes.Contains(mode):mode is "auto" or "static"))
            throw new InvalidDataException("Для подготовки профиля нужен отключённый IPv6 GL.iNet и известный интерфейс.");
        var edit=new NetworkEdit(config).Set(section,lan?"mode":"addrmode",mode);
        if(mode=="static")
        {
            string address=Prefix(ip,lan);
            edit.Set(section,"ip6addr",address);
            if(!lan)
            {
                string via=Address(gateway,true);
                if(via==address.Split('/')[0]) throw new InvalidDataException("Шлюз не должен совпадать с адресом WAN.");
                edit.Set(section,"ip6gw",via);
            }
        }
        if(mode!="relay")
        {
            var servers=dns.Split([' ', ',', ';', '#','\t'],StringSplitOptions.RemoveEmptyEntries).Select(x=>Address(x)).Distinct().ToArray();
            if(servers.Length>2) throw new InvalidDataException("Допустимо не более двух DNS-серверов IPv6.");
            edit.Set(section,"dnsmode",servers.Length==0?"auto":"manual");
            if(servers.Length==0) edit.Delete(section,"dns");
            else edit.Set(section,"dns",string.Join("#",servers));
        }
        return edit.Build($"Сохранить параметры IPv6 для {section} в режиме {mode}? IPv6 останется выключенным.");
    }

    internal static NetworkPlan Segment(NetworkConfig config,string name,string vlan,bool isolate)
    {
        if(config.Package!="network" || name is not ("guest" or "iot") || config.Values.GetValueOrDefault(name)!="interface" ||
            config.Get(name,"disabled")!="1" || config.Get(name,"device")!="br-"+name ||
            config.Get(name,"isolate") is not ("0" or "1") || config.Get(name,"vlan_id")==null)
            throw new InvalidDataException("Изменения доступны для отключённой штатной гостевой или IoT-подсети.");
        if(!int.TryParse(vlan,NumberStyles.None,CultureInfo.InvariantCulture,out int id) || id is <2 or >4094 ||
            config.Sections("bridge-vlan").Any() || config.Sections("interface").Any(other=>other!=name &&
                int.TryParse(config.Get(other,"vlan_id"),out int used) && used==id) ||
            config.Sections("device").Any(d=>config.Get(d,"type") is "8021q" or "8021ad" ||
                config.Get(d,"name")=="br-"+name && !string.IsNullOrEmpty(config.Get(d,"ports"))))
            throw new InvalidDataException("VLAN должен иметь свободный ID 2–4094. Проверьте конфликты, проводные порты и настройки моста.");
        return new NetworkEdit(config).Set(name,"vlan_id",id.ToString(CultureInfo.InvariantCulture))
            .Set(name,"isolate",isolate?"1":"0").Build($"Сохранить VLAN {id} и изоляцию подсети {name}? Сеть останется отключённой.");
    }
}
