// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace FlintBox;

internal static class LocalManagement
{
    internal static readonly Dictionary<string,string> Zones = new()
    {
        ["UTC"]="UTC0", ["Europe/Kaliningrad"]="EET-2", ["Europe/Moscow"]="MSK-3",
        ["Europe/Samara"]="<+04>-4", ["Asia/Yekaterinburg"]="<+05>-5", ["Asia/Omsk"]="<+06>-6",
        ["Asia/Novosibirsk"]="<+07>-7", ["Asia/Irkutsk"]="<+08>-8", ["Asia/Yakutsk"]="<+09>-9",
        ["Asia/Vladivostok"]="<+10>-10", ["Asia/Magadan"]="<+11>-11", ["Asia/Kamchatka"]="<+12>-12"
    };

    internal static NetworkPlan Zone(NetworkConfig config, string? zone)
    {
        if(config.Package!="system" || zone==null || !Zones.TryGetValue(zone,out var posix) ||
            !config.Sections("system").SequenceEqual(["@system[0]"]) ||
            config.Get("@system[0]","auto_timezone") is not ("0" or "off" or "false" or null))
            throw new InvalidDataException("Проверьте часовой пояс и режим автоматического определения.");
        return new NetworkEdit(config).Set("@system[0]","zonename",zone).Set("@system[0]","timezone",posix)
            .Build($"Установить {zone}? Изменится местное время для всех запланированных заданий.");
    }

    internal static NetworkPlan TimeSource(NetworkConfig config,string section,string host,bool burst)
    {
        host=host.Trim().ToLowerInvariant();
        if(config.Package!="chrony" || !config.Values.TryGetValue(section,out var type) || type is not ("pool" or "server")
            || config.Get(section,"nts") is not (null or "no" or "0" or "false"))
            throw new InvalidDataException("Ожидается существующий источник NTP без NTS.");
        if(IPAddress.TryParse(host,out _)) NetworkInput.Ip4(host);
        else if(host.Length>253 || !host.Contains('.') || host.Split('.').Any(part=>
            !Regex.IsMatch(part,@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")) || !host.Any(char.IsAsciiLetter))
            throw new InvalidDataException("Укажите IPv4 или полное DNS-имя сервера времени.");
        return new NetworkEdit(config).Set(section,"hostname",host).Set(section,"iburst",burst?"yes":"no")
            .Build($"Использовать источник времени {host}? chronyd будет перезапущен. Часы могут измениться.");
    }

    internal static void StaticWan(NetworkEdit edit, NetworkConfig config, string ip, string mask, string gateway)
    {
        if(config.Package!="network" || config.Get("wan","proto") is not ("static" or "dhcp" or "pppoe"))
            throw new InvalidDataException("Профиль WAN не поддерживается.");
        NetworkInput.RequireUnicastLanAddress(ip,gateway,mask);
        NetworkInput.RequireUnicastLanAddress(gateway,ip,mask);
        uint subnet=Mask(mask);
        foreach(var name in config.Sections("interface").Where(s=>s!="wan" && s!="loopback" && config.Get(s,"proto")=="static"))
        {
            if(config.Get(name,"ipaddr") is not string local || config.Get(name,"netmask") is not string net)
                throw new InvalidDataException("Нельзя исключить пересечение со статической сетью "+name+".");
            uint common=subnet & Mask(net);
            if((NetworkInput.IpNumber(ip)&common)==(NetworkInput.IpNumber(local)&common))
                throw new InvalidDataException("Сеть WAN пересекается с интерфейсом "+name+".");
        }
        edit.Set("wan","ipaddr",ip).Set("wan","netmask",mask).Set("wan","gateway",gateway);
    }

    private static uint Mask(string mask)
    {
        if(!IPAddress.TryParse(mask,out var value) || value.ToString()!=mask || value.GetAddressBytes().Length!=4)
            throw new InvalidDataException("Маска должна быть в виде 255.255.255.0.");
        uint bits=System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(value.GetAddressBytes());
        uint rest=~bits;
        if(bits==0 || rest<3 || (rest&(rest+1))!=0) throw new InvalidDataException("Некорректная маска подсети.");
        return bits;
    }

    internal static void WanDns(NetworkEdit edit, string mode, string text)
    {
        var servers=text.Split([' ',',',';','\t'],StringSplitOptions.RemoveEmptyEntries).Select(NetworkInput.Ip4).Distinct().ToArray();
        if(servers.Length>3 || (mode=="static" && servers.Length==0))
            throw new InvalidDataException("Для статического WAN нужен DNS. Можно указать до трёх IPv4-адресов.");
        edit.Delete("wan","dns").Set("wan","peerdns",servers.Length==0?"1":"0");
        foreach(var server in servers) edit.Add("wan","dns",server);
    }

    internal static string[] Members(NetworkConfig config)
    {
        if(config.Package!="kmwan" || config.Get("global","enable")!="1" || config.Get("global","inited")!="1" ||
            config.Get("global","mode") is not ("failover" or "balance"))
            throw new InvalidDataException("Штатная служба GL.iNet Multi-WAN не инициализирована или её режим неизвестен.");
        var members=config.Sections("member").Where(s=>config.Get(s,"disabled")=="0" && config.Get(s,"addr_type")=="4").ToArray();
        if(members.Length<2 || members.Any(s=>s is not ("wan" or "wwan" or "secondwan" or "tethering") ||
            config.Get(s,"interface")!=s || !int.TryParse(config.Get(s,"metric"), NumberStyles.None,CultureInfo.InvariantCulture,out int metric) || metric<1))
            throw new InvalidDataException("Для этой схемы нужны как минимум два поддерживаемых канала IPv4.");
        return members.OrderBy(s=>int.Parse(config.Get(s,"metric")!,CultureInfo.InvariantCulture)).ToArray();
    }

    internal static NetworkPlan MultiWan(NetworkConfig config,string? mode,IReadOnlyDictionary<string,string> weights)
    {
        var members=Members(config);
        if(mode is not ("failover" or "balance") || mode=="balance" && weights.Count!=members.Length)
            throw new InvalidDataException("Выберите режим и проверьте список каналов.");
        var edit=new NetworkEdit(config).Set("global","mode",mode);
        if(mode=="balance") foreach(var s in members)
        {
            if(!weights.TryGetValue(s,out var value) || !int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out int n) || n is <1 or >10)
                throw new InvalidDataException("Вес каждого канала должен быть от 1 до 10.");
            edit.Set(s,"weight",n.ToString(CultureInfo.InvariantCulture));
        }
        return edit.Build(mode=="balance"?"Включить балансировку по весам? Внешний IP отдельных соединений может различаться.":
            "Включить резервирование по действующим метрикам? Возможен разрыв соединений.");
    }
}

internal static class LocalObservation
{
    // Only metadata is read. A quiet log does not prove that other observations have ended.
    internal static string? BlockReason(string? root=null)
    {
        // Directory.Exists also returns false for access errors. Only missing optional
        // directories are equivalent to an unused experiment log.
        static bool LogFolder(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.Directory)==0)
                    throw new IOException();
                return true;
            }
            catch(Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }
        try
        {
            var limit=DateTime.UtcNow.AddMinutes(-3);
            root??=LocalData.Child("Backups");
            var acceptance=Path.Combine(root,"Acceptance");
            if(LogFolder(acceptance) && Directory.EnumerateFiles(acceptance,"Memory48-*.csv")
                .Any(path=>File.GetLastWriteTimeUtc(path)>=limit))
                return "Недавно обновлялся журнал Memory48. Изменения временно заблокированы.";
            var roaming=Path.Combine(root,"Roaming");
            if(LogFolder(roaming))
                foreach(var dir in Directory.EnumerateDirectories(roaming,"EasyMesh-*"))
                    if(!File.Exists(Path.Combine(dir,"finished.txt")) &&
                        new[]{"samples.jsonl","errors.log"}.Any(file=>File.GetLastWriteTimeUtc(Path.Combine(dir,file))>=limit))
                        return "Обнаружена активность наблюдения Wi-Fi. Изменения временно заблокированы.";
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        { return "Не удалось проверить журналы наблюдений. Проверьте доступ к локальному каталогу."; }
        return null;
    }
}
