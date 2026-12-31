// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Windows;

namespace FlintBox;

public partial class MainWindow
{
    internal void OpenNetworkSettings(object sender,RoutedEventArgs e)
    {
        if(session is null || failed) return;
        var dialog=CreateNetworkDialog("LAN, DHCP, DNS и Wi-Fi");
        AppendLocalLan(dialog);
        AddSegmentEditor(dialog);
        AppendLocalDns(dialog);
        AppendLocalWifi(dialog);
        AppendWirelessSchedule(dialog);
        dialog.Button("Обследование радиоэфира",async ct=>{
            if (!GetOperationPassword(out var password)) throw new OperationCanceledException();
            if(LocalObservation.BlockReason() is string block) throw new InvalidOperationException(block);
            if (MessageBox.Show(dialog,"Обследование радиоэфира может кратковременно ухудшить связь Wi-Fi. Начать?",
                "Обследование Wi-Fi",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)
                return;
            dialog.Explain(await Operations.ReadWirelessSurvey(password,ct));
        });
        dialog.ShowDialog();
    }

    partial void AppendClientReservation(NetworkSettingsDialog dialog,Client client) =>
        dialog.Button("Резервирование IPv4",ct=>LoadReservation(dialog,client,ct));

    private async Task LoadReservation(NetworkSettingsDialog dialog, Client client, CancellationToken ct)
    {
        string mac=NetworkInput.Mac(client.Mac);
        NetworkConfig dhcp=await dialog.Read("dhcp",ct);
        NetworkConfig network=await dialog.Read("network",ct);
        var lan = LocalLan.Read(network);
        string? section = FindClientSection(dhcp, "host", mac);
        if (section is not null && !LocalNetworkSettings.SimpleReservation(dhcp, section, mac))
            throw new InvalidDataException("У этой привязки несколько идентификаторов или дополнительные параметры.");
        AppendReservationFields(dialog, dhcp, network, lan, section, mac,
            section is null ? client.Ip : dhcp.Get(section, "ip"));
    }

    private async Task RequireNoBoundLimits(string? password,string ip,string mask,string mac,CancellationToken token)
    {
        var access=await Operations.ReadManaged(password,"flintbox-client-rules",token);
        var rules=ClientAccessProfile.Parse(access.Content,ClientAccessProfile.NetworkCidr(ip,mask));
        if(rules.Rules.Any(rule=>rule.Mac==mac && rule.Download!=0))
            throw new InvalidDataException("Сначала отключите входящий лимит скорости для прежнего адреса.");
    }

    private static bool IsCount(string text,int min,int max) =>
        int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out int count) && count>=min && count<=max;

    private static string RequireSection(NetworkConfig config,string type,Func<string,bool> match)
    {
        var sections=config.Sections(type).Where(match).ToArray();
        if(sections.Length!=1)
            throw new InvalidDataException("Не удалось выбрать единственную поддерживаемую секцию в настройках роутера.");
        return sections[0];
    }
}

public sealed partial class Router
{
    internal static async Task<string> ReadWirelessSurvey(Profile profile,string? password,CancellationToken token)
    {
        const string script="""
            command -v iwinfo >/dev/null && command -v timeout >/dev/null || exit 1
            iwinfo | awk '/^[a-zA-Z0-9_][a-zA-Z0-9_-]*[[:space:]]+ESSID:/{print $1}' | head -n 3 |
            while IFS= read -r interface; do
                printf '%s\n' "$interface"
                timeout -k 2 6 iwinfo "$interface" scan 2>/dev/null | awk '/ESSID:|Channel:|Signal:/{if(++n<=90)print}'
            done
            """;
        var result=await RunNetworkScript(profile,password,script,token);
        return result.Length==0?"Доступные результаты сканирования не получены.":result;
    }

    internal static async Task CheckReservedAddress(Profile profile,string? password,string address,string mac,CancellationToken token)
    {
        string variables=$"address='{NetworkInput.Ip4(address)}'\nmac='{NetworkInput.Mac(mac)}'\n";
        const string script="""
            command -v ip >/dev/null && command -v awk >/dev/null || result UNSUPPORTED
            current=$(ip -4 neigh show to "$address") || result UNSUPPORTED
            if printf '%s\n' "$current" | awk -v why="$mac" '
                {for(i=1;i<NF;i++) if($i=="lladdr" && toupper($(i+1))!=why) exit 1}'; then
                if [ -e /tmp/dhcp.leases ]; then
                    awk -v addr="$address" -v expected="$mac" '
                        $3==addr && toupper($2)!=expected {exit 1}' /tmp/dhcp.leases || result CONFLICT
                fi
                result OK
            fi
            result CONFLICT
            """;
        var result=await NetworkStatus(profile,password,variables,script,token);
        if(result!="OK") throw new InvalidDataException("Адрес уже используется либо не удалось проверить ARP и аренды DHCP.");
    }
}

