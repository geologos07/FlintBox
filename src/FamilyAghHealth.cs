// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;

namespace FlintBox;

[Flags]
internal enum AghListenerOwners
{
    None = 0,
    AdGuardHome = 1,
    Other = 2,
    Unknown = 4
}

internal sealed record FamilyAghHealth(bool? Enabled, bool ProcessScanComplete,
    IReadOnlyList<(int Pid, long? RssKiB)> Processes, AghListenerOwners TcpOwners, AghListenerOwners UdpOwners,
    bool? TcpRedirect, bool? UdpRedirect)
{
    internal string Description => string.Join("\n",
        $"Настройка UCI · {Label(Enabled, "включено", "выключено")}",
        $"Процесс AdGuard Home · {ProcessDescription}",
        $"Порт 3053 · TCP {DescribeOwners(TcpOwners)}, UDP {DescribeOwners(UdpOwners)}",
        $"Правила IPv4 REDIRECT на 3053 · TCP {Label(TcpRedirect, "найдено", "не найдено")}, UDP {Label(UdpRedirect, "найдено", "не найдено")}");

    private string ProcessDescription
    {
        get
        {
            if (Processes.Count == 0)
                return ProcessScanComplete ? "не найден" : "состояние неизвестно";
            string processes = string.Join(", ", Processes.Select(process => process.RssKiB is long rss
                ? $"PID {process.Pid}, RSS {rss:N0} КиБ" : $"PID {process.Pid}, RSS неизвестен"));
            return ProcessScanComplete ? processes : $"{processes} (проверка неполная)";
        }
    }

    private static string Label(bool? value, string yes, string no) => value switch
    {
        true => yes,
        false => no,
        null => "неизвестно"
    };

    private static string DescribeOwners(AghListenerOwners owners)
    {
        if (owners == AghListenerOwners.None) return "без сокета";
        var labels = new List<string>(3);
        if (owners.HasFlag(AghListenerOwners.AdGuardHome)) labels.Add("AdGuard Home");
        if (owners.HasFlag(AghListenerOwners.Other)) labels.Add("другой процесс");
        if (owners.HasFlag(AghListenerOwners.Unknown)) labels.Add("владелец неизвестен");
        return string.Join(" / ", labels);
    }

    internal static FamilyAghHealth Parse(string raw)
    {
        var lines = raw.TrimEnd('\r', '\n').Split('\n');
        if (lines.Length < 7 || lines[0].TrimEnd('\r') != "FBX_AGH_HEALTH 1" || lines[^1].TrimEnd('\r') != "end")
            throw InvalidSnapshot();
        var enabled = ReadFlag(ReadField(lines[1], "uci"));
        var processScanComplete = ReadField(lines[2], "process") switch
        {
            "1" => true,
            "?" => false,
            _ => throw InvalidSnapshot()
        };
        var socketsRead = ReadField(lines[3], "sockets") switch
        {
            "1" => true,
            "?" => false,
            _ => throw InvalidSnapshot()
        };
        var tcpRedirect = ReadFlag(ReadField(lines[4], "redirect-tcp"));
        var udpRedirect = ReadFlag(ReadField(lines[5], "redirect-udp"));
        var processes = new SortedDictionary<int, long?>();
        var tcpOwners = socketsRead ? AghListenerOwners.None : AghListenerOwners.Unknown;
        var udpOwners = tcpOwners;
        foreach (var line in lines[6..^1])
        {
            string[] fields = line.TrimEnd('\r').Split(' ');
            if (fields.Length != 3) throw InvalidSnapshot();
            switch (fields[0])
            {
                case "pid":
                    if (!int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 ||
                        !processes.TryAdd(pid, ReadRss(fields[2])))
                        throw InvalidSnapshot();
                    break;
                case "socket" when socketsRead && fields[1] == "tcp":
                    tcpOwners |= ReadOwner(fields[2]);
                    break;
                case "socket" when socketsRead && fields[1] == "udp":
                    udpOwners |= ReadOwner(fields[2]);
                    break;
                default:
                    throw InvalidSnapshot();
            }
        }
        return new(enabled, processScanComplete, processes.Select(entry => (entry.Key, entry.Value)).ToArray(),
            tcpOwners, udpOwners, tcpRedirect, udpRedirect);
    }

    private static string ReadField(string line, string key)
    {
        if (!line.StartsWith(key + " ", StringComparison.Ordinal)) throw InvalidSnapshot();
        return line[(key.Length + 1)..].TrimEnd('\r');
    }

    private static bool? ReadFlag(string value) => value switch
    {
        "0" => false,
        "1" => true,
        "?" => null,
        _ => throw InvalidSnapshot()
    };

    private static long? ReadRss(string value)
    {
        if (value == "?") return null;
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long rss)) return rss;
        throw InvalidSnapshot();
    }

    private static AghListenerOwners ReadOwner(string value) => value switch
    {
        "agh" => AghListenerOwners.AdGuardHome,
        "other" => AghListenerOwners.Other,
        "?" => AghListenerOwners.Unknown,
        _ => throw InvalidSnapshot()
    };

    private static InvalidDataException InvalidSnapshot() => new("Снимок состояния AdGuard Home недоступен.");
}

#if !FLINTBOX_TESTS
internal sealed partial class DeviceOperations
{
    internal async Task<FamilyAghHealth> ReadAghHealth(string? password, CancellationToken token)
    {
        RequireFamilyRead();
        return FamilyAghHealth.Parse(await Router.FetchAghHealth(Connection, password, token));
    }
}
#endif

public sealed partial class Router
{
#if !FLINTBOX_TESTS
    internal static Task<string> FetchAghHealth(Profile profile, string? password, CancellationToken token) =>
        RunNetworkScript(profile, password, NetworkChangesScripts.Common + "\nexec 2>/dev/null\nsupported || exit 1\n" +
            AghHealthRead, token);
#endif

    internal const string AghHealthRead = """
        printf 'FBX_AGH_HEALTH 1\n'
        enabled=$(uci -q get adguardhome.config.enabled) || enabled='?'
        case "$enabled" in 0|1) ;; *) enabled='?' ;; esac
        printf 'uci %s\n' "$enabled"

        agh_exe=/usr/bin/AdGuardHome
        process_scan='?'
        processes=''
        if command -v pidof >/dev/null && command -v readlink >/dev/null; then
          if pids=$(pidof AdGuardHome); then
            process_scan=1
            for pid in $pids; do
              case "$pid" in ''|*[!0-9]*) process_scan='?'; continue ;; esac
              if ! exe=$(readlink "/proc/$pid/exe"); then
                process_scan='?'
                continue
              fi
              [ "$exe" = "$agh_exe" ] || continue
              rss=$(awk '$1=="VmRSS:" && $2~/^[0-9]+$/ && $3=="kB" {print $2; exit}' "/proc/$pid/status") || rss='?'
              case "$rss" in ''|*[!0-9]*) rss='?' ;; esac
              if [ "$(readlink "/proc/$pid/exe")" = "$agh_exe" ]; then
                processes="${processes}pid $pid $rss
        "
              else
                process_scan='?'
              fi
            done
          elif [ "$?" = 1 ]; then
            process_scan=1
          fi
        fi
        printf 'process %s\n' "$process_scan"

        sockets_read='?'
        sockets=''
        if netstat_result=$(netstat -lntup) && listeners=$(printf '%s\n' "$netstat_result" | awk '
          /PID\/Program name/ {header=1}
          $4~/:3053$/ && (($1~/^tcp6?$/ && $6=="LISTEN") || $1~/^udp6?$/) {
            pid="?"
            if ($NF~/^[1-9][0-9]*\//) {pid=$NF; sub(/\/.*/, "", pid)}
            print substr($1, 1, 3), pid
          }
          END {if (!header) exit 1}'); then
          sockets_read=1
          if [ -n "$listeners" ]; then
            sockets=$(printf '%s\n' "$listeners" | while read -r protocol pid; do
              owner='?'
              if [ "$pid" != '?' ] && exe=$(readlink "/proc/$pid/exe"); then
                if [ "$exe" = "$agh_exe" ]; then owner=agh; else owner=other; fi
              fi
              printf 'socket %s %s\n' "$protocol" "$owner"
            done)
          fi
        fi
        printf 'sockets %s\n' "$sockets_read"

        if ! rules=$(iptables -t nat -S adg_redirect) || ! redirects=$(printf '%s\n' "$rules" | awk '
          $1=="-N" && $2=="adg_redirect" {chain=1}
          $1=="-A" && $2=="adg_redirect" {
            chain=1
            # Quoted values such as comments can contain text resembling rule options.
            gsub(/"([^"\\]|\\.)*"/, "\"\"", $0)
            protocol=target=ports=""
            for (i=3; i<NF; i++) {
              if ($i=="-p" && $(i-1)!="!") protocol=$(i+1)
              if ($i=="-j") target=$(i+1)
              if ($i=="--to-ports") ports=$(i+1)
            }
            if (target=="REDIRECT" && ports=="3053") found[protocol]=1
          }
          END {
            if (!chain) exit 1
            printf "redirect-tcp %d\nredirect-udp %d\n", found["tcp"], found["udp"]
          }'); then
          redirects='redirect-tcp ?
        redirect-udp ?'
        fi
        printf '%s\n' "$redirects"
        printf '%s' "$processes"
        if [ -n "$sockets" ]; then printf '%s\n' "$sockets"; fi
        printf 'end\n'
        """;
}
