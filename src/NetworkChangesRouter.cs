// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

public sealed partial class Router
{
    internal static async Task<NetworkConfig> ReadNetworkConfig(Profile profile,string? password,string package,CancellationToken token)
    {
        if (!NetworkInput.Packages.Contains(package) || package.StartsWith("flintbox-",StringComparison.Ordinal)) throw new InvalidDataException();
        var output=await RunNetworkScript(profile,password,
            NetworkChangesScripts.Common+"\npackage="+NetworkInput.Quote(package)+"\n"+NetworkChangesScripts.Read,token);
        return ParseNetworkConfig(package, output);
    }

    internal static NetworkConfig ParseNetworkConfig(string package, string output)
    {
        var lines=output.Split('\n',StringSplitOptions.RemoveEmptyEntries);
        if (lines.LastOrDefault()!="FBX_NET OK" || lines.Length<2 ||
            !Regex.IsMatch(lines[0],@"\Adigest [a-f0-9]{64}\z"))
            throw new InvalidOperationException(NetworkStatusText(lines.LastOrDefault()));
        var fields=new Dictionary<string,string>(StringComparer.Ordinal);
        string prefix=package+".";
        foreach (var line in lines[1..^1])
        {
            int separator=line.IndexOf('=');
            if (!line.StartsWith(prefix,StringComparison.Ordinal) || separator<prefix.Length+1)
                throw new InvalidDataException("Снимок UCI имеет неизвестный формат.");
            string name=line[prefix.Length..separator];
            var parts=name.Split('.');
            NetworkInput.Section(parts[0]);
            if (parts.Length==2) NetworkInput.Name(parts[1]);
            if (parts.Length>2 || !fields.TryAdd(name,ParseUciValue(line[(separator+1)..])))
                throw new InvalidDataException("Снимок UCI содержит неоднозначные поля.");
        }
        return new(package,lines[0][7..],fields);
    }

    internal static async Task<(string Digest,string Content)> ReadManagedNetworkFile(Profile profile,string? password,string package,CancellationToken token)
    {
        if (package is not ("flintbox-client-rules" or "flintbox-wifi-schedule")) throw new InvalidDataException();
        string output=await RunNetworkScript(profile,password,NetworkChangesScripts.Common+"\npackage='"+package+"'\n"+NetworkChangesScripts.RawRead,token);
        var lines=output.Split('\n');
        if(lines.Length!=3 || lines[2]!="FBX_NET OK" || !Regex.IsMatch(lines[0],@"\Adigest [a-f0-9]{64}\z") ||
            !lines[1].StartsWith("data ",StringComparison.Ordinal))
            throw new InvalidOperationException(NetworkStatusText(lines.LastOrDefault()));
        return(lines[0][7..],new UTF8Encoding(false,true).GetString(Convert.FromBase64String(lines[1][5..])));
    }

    private static string ParseUciValue(string input)
    {
        // uci show quotes each list item and writes an escaped apostrophe between quoted fragments.
        var value=new StringBuilder(input.Length);
        bool inQuote=false;
        for(int i=0;i<input.Length;i++)
        {
            char current=input[i];
            if (current=='\'') inQuote=!inQuote;
            else if (!inQuote && current=='\\' && i+1<input.Length && input[i+1]=='\'')
            {
                value.Append('\'');
                i++;
            }
            else value.Append(current);
        }
        if(inQuote || value.Length>32768) throw new InvalidDataException("Значение UCI недоступно.");
        return value.ToString();
    }

    internal static Task<string> StartNetworkChange(Profile profile,string? password,NetworkPlan plan,string ticket,
        CancellationToken token,LanMigrationRequest? lan=null)
    {
        ValidateNetworkTicket(ticket);
        if (!NetworkInput.Packages.Contains(plan.Config.Package) || !Regex.IsMatch(plan.Config.Digest,@"\A[a-f0-9]{64}\z") ||
            plan.Batch.Length is 0 or > 65536 || plan.Raw!=plan.Config.Package.StartsWith("flintbox-",StringComparison.Ordinal))
            throw new InvalidDataException();
        string payload=Convert.ToBase64String(Encoding.UTF8.GetBytes(plan.Batch));
        string? helper=plan.Config.Package switch
        {
            "gl_timer" => "system-timers.sh",
            "oui-httpd" => "local-access.sh",
            "kmwan" => "uplinks.sh",
            "glipv6" => "ipv6.sh",
            "network" when lan is not null => "lan-check.sh",
            _ => null
        };
        string helpers=helper is null ? "" : MaintenanceScript(helper)+"\n";
        string worker=Convert.ToBase64String(Encoding.UTF8.GetBytes((NetworkChangesScripts.Common+"\n"+helpers+NetworkChangesScripts.Worker+"\n").Replace("\r","")));
        string variables=$"package={NetworkInput.Quote(plan.Config.Package)}\nticket='{ticket}'\nexpected='{plan.Config.Digest}'\npayload='{payload}'\nworker='{worker}'\n";
        if (lan is not null)
        {
            if (plan != lan.Plan || plan.Config.Package != "network" || plan.Raw || profile.Address != lan.Before.Address ||
                profile.PinnedHostKey is null || lan.Device != "br-lan" || lan.Dependencies.Count != 3 ||
                lan.Dependencies.Any(line => !Regex.IsMatch(line,@"\A[a-f0-9]{64} /[a-zA-Z0-9_./-]+\z")))
                throw new InvalidDataException("Проверки перед сменой LAN не завершены.");
            variables += $"lan_old='{NetworkInput.Ip4(lan.Before.Address)}'\nlan_new='{NetworkInput.Ip4(lan.After.Address)}'\n" +
                $"lan_mask={NetworkInput.Quote(lan.After.Mask)}\n" +
                FormattableString.Invariant($"lan_old_prefix='{lan.Before.Prefix}'\nlan_prefix='{lan.After.Prefix}'\n") +
                "lan_dependencies='" + string.Join('\n', lan.Dependencies) + "'\n";
        }
        return NetworkStatus(profile,password,variables,helpers+NetworkChangesScripts.Prepare,token,lan is not null);
    }

    internal static async Task<LanPreflight> CheckLanMigration(Profile profile, string? password, LocalLan before,
        LocalLan next, CancellationToken token)
    {
        string variables = $"lan_old='{NetworkInput.Ip4(before.Address)}'\nlan_new='{NetworkInput.Ip4(next.Address)}'\n" +
            FormattableString.Invariant($"lan_old_prefix='{before.Prefix}'\nlan_prefix='{next.Prefix}'\n");
        string output = await RunNetworkScript(profile, password, NetworkChangesScripts.Common + "\n" +
            MaintenanceScript("lan-check.sh") + "\n" + variables + "\nlan_read\n", token, forwardSshConnection: true);
        var lines = output.Split('\n');
        if (lines.LastOrDefault() != "FBX_NET OK" || lines.Length < 3 || !lines[0].StartsWith("client ", StringComparison.Ordinal))
            throw new InvalidDataException(NetworkStatusText(lines.LastOrDefault()));
        var dependencies = new List<string>();
        var policy = new List<(string, string)>();
        foreach (string line in lines[1..^1])
        {
            if (Regex.IsMatch(line, @"\Adigest [a-f0-9]{64} /[a-zA-Z0-9_./-]+\z", RegexOptions.CultureInvariant))
                dependencies.Add(line[7..]);
            else if (line.StartsWith("policy ", StringComparison.Ordinal))
            {
                string[] fields = line.Split(' ', 3);
                if (fields.Length != 3 || fields[2].Length == 0) throw new InvalidDataException("Снимок политик LAN неполон.");
                policy.Add((fields[1], new UTF8Encoding(false, true).GetString(Convert.FromBase64String(fields[2]))));
            }
            else throw new InvalidDataException("Снимок проверок LAN неполон.");
        }
        return new(NetworkInput.Ip4(lines[0][7..]), dependencies, policy);
    }

    internal static Task<string> NetworkChangeStatus(Profile profile,string? password,string ticket,bool confirm,
        CancellationToken token,bool lan=false)
    {
        ValidateNetworkTicket(ticket);
        string operation=confirm?"confirm":"status";
        if (lan && profile.PinnedHostKey is null) throw new InvalidDataException("Проверка LAN требует закреплённый ключ SSH.");
        string helpers=lan ? MaintenanceScript("lan-check.sh")+"\n" : "";
        return NetworkStatus(profile,password,$"ticket='{ticket}'\noperation='{operation}'\n",helpers+NetworkChangesScripts.Finish,token,lan);
    }

    private static void ValidateNetworkTicket(string ticket)
    {
        if(!Regex.IsMatch(ticket,@"\A[a-f0-9]{32}\z")) throw new InvalidDataException();
    }

    private static async Task<string> NetworkStatus(Profile profile,string? password,string variables,string action,
        CancellationToken token,bool forwardSshConnection=false)
    {
        string response=await RunNetworkScript(profile,password,NetworkChangesScripts.Common+"\n"+variables+action,token,forwardSshConnection);
        if (!Regex.IsMatch(response,@"\AFBX_NET [A-Z_]{1,48}\z")) throw new InvalidDataException();
        return response[8..];
    }

    internal static string NetworkStatusText(string? status) => status?.Replace("FBX_NET ","",StringComparison.Ordinal) switch {
        "PLATFORM"=>"Изменения доступны для опознанного GL-MT6000 4.11.5 с эффективными правами UID 0 (в том числе через sudo).",
        "UNSUPPORTED"=>"Эта конфигурация или необходимая служба на роутере недоступна.",
        "PORT_CONNECTED"=>"Перед обменом ролями портов отключите оба кабеля. Если состояние линии неизвестно, операция недоступна.",
        "LAN_PEER"=>"Текущий SSH-сеанс должен идти напрямую от ПК к IPv4 моста br-lan.",
        "LAN_OVERLAP"=>"Новая подсеть пересекается с действующим IPv4-интерфейсом или маршрутом, либо таблица маршрутов недоступна.",
        "LAN_OCCUPIED"=>"Новый IPv4 занят или проверка ARP на мосту LAN не завершилась успешно.",
        "LAN_ADGUARD"=>"Смена LAN заблокирована. Работает AdGuard Home, и его привязки могут зависеть от текущего адреса. Настройки не изменены.",
        "LAN_DNS"=>"Перед сменой LAN проверьте дополнительные файлы dnsmasq и сторонние службы DNS. Настройки не изменены.",
        "LAN_POLICY"=>"На роутере изменились или не читаются зависимости LAN, либо используется сторонняя конфигурация DHCP/DNS.",
        "ROUTING_GUARD"=>"Не удалось подтвердить безопасность действующих правил маршрутизации и межсетевого экрана. Настройки не изменены.",
        "LAN_CONFIRM"=>"Роутер не подтвердил, что сеанс SSH принял новый IPv4 с указанной маской на br-lan. Дождитесь отката.",
        "TIME_UNSUPPORTED"=>"Проверьте расписание перезагрузки и службу времени. Для перехода между базой zoneinfo и строкой POSIX требуется отдельная проверка отката.",
        "TIMER_NEAR"=>"Событие слишком близко к сроку отката. Выберите другое время.",
        "TIMER_CONFLICT"=>"Обнаружен конфликт заданий. Проверьте расписания и действующие эксперименты.",
        "TIMER_UNSUPPORTED"=>"Нельзя подтвердить состояние планировщика GL.iNet.",
        "INVALID"=>"Роутер отклонил план до применения.",
        "BUSY"=>"На роутере уже выполняется операция. Проверьте её результат.",
        "STALE" or "CONFLICT"=>"Настройки изменились или есть несохранённые изменения UCI. Откройте свежий снимок.",
        "SAME"=>"Параметры уже установлены.",
        "STARTED"=>"Операция запущена. Роутер проверяет новое состояние.",
        "PENDING"=>"Новая конфигурация ожидает подтверждения.",
        "CONFIRMED"=>"Роутер подтвердил сохранение новой конфигурации.",
        "ROLLED_BACK"=>"Роутер вернул предыдущие настройки.",
        "ROLLBACK_FAILED"=>"Откат не подтверждён. Роутер сохранил предыдущий файл и блокировку. Нужна ручная проверка.",
        _=>"Состояние операции неизвестно. Для неподтверждённой операции роутер выполнит откат."
    };

    private static async Task<string> RunNetworkScript(Profile profile,string? password,string script,CancellationToken token,
        bool forwardSshConnection=false)
    {
        return await RunNetworkScriptWithTimeout(profile,password,script,token,forwardSshConnection,24);
    }

    private static async Task<string> RunNetworkScriptWithTimeout(Profile profile,string? password,string script,
        CancellationToken token,bool forwardSshConnection,int seconds)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        Profile transport=profile;
        string[] command=["sh","-s"];
        if (forwardSshConnection)
        {
            transport=profile with { UseSudo=false };
            const string shell="FLINTBOX_SSH_CONNECTION=$1; export FLINTBOX_SSH_CONNECTION; exec /bin/sh -s";
            command=[(profile.UseSudo ? "sudo -n -H " : "") + "/bin/sh -c " + AdminQuote(shell) + " flintbox \"$SSH_CONNECTION\""];
        }
        var (connection, output)=await Connect(transport,password,limit.Token,null,null,async (router,ct)=>{
            var input=router.process.StandardInput;
            await input.WriteAsync((script.Replace("\r","")+"\n").AsMemory(),ct);
            input.Close();
            var response=new StringBuilder();
            var buffer=new char[4096];
            int count;
            while((count=await router.process.StandardOutput.ReadAsync(buffer.AsMemory(),ct))>0)
            {
                if(response.Length+count>524288) throw new InvalidDataException("Снимок сети слишком велик.");
                response.Append(buffer,0,count);
            }
            await router.process.WaitForExitAsync(ct);
            if(router.process.ExitCode!=0) throw new IOException("Операция SSH завершилась ошибкой.");
            return response.ToString().Replace("\r","",StringComparison.Ordinal).TrimEnd('\n');
        },command);
        using(connection) return output;
    }
}

