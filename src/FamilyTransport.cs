// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed class AdGuardAccessException() : UnauthorizedAccessException("AdGuard Home");

internal sealed partial class DeviceOperations
{
    private void RequireFamilyRead()
    {
        if (!Features.SupportedPlatform)
            throw new InvalidOperationException("Чтение требует подтверждённых эффективных прав UID 0 на GL-MT6000 4.11.5.");
    }

    internal async Task<FamilyProfilesView> ReadFamilyProfiles(string? password, CancellationToken token)
    {
        RequireFamilyRead();
        var frames = await Router.FetchFamily(Connection, password, Router.FamilyProfileRead, 2, token);
        return FamilyProfilesView.Read(frames[0], frames[1]);
    }

    internal async Task<FamilyAghView> ReadPanelAgh(string? password, string panelPassword, bool details, CancellationToken token)
    {
        RequireFamilyRead();
        string command = Router.FamilyPanelLogin(panelPassword) + Router.FamilyAghRead(3000, null, details, true);
        var frames = await Router.FetchFamily(Connection, password, command, 3, token);
        return FamilyAghView.Read(frames[0], frames[1], frames[2], new(null, true, details));
    }

    internal async Task<FamilyAghView> ReadFamilyAgh(string? password, int port, string? auth,
        AghStatisticsAccess access, CancellationToken token)
    {
        RequireFamilyRead();
        if (!access.ReadAggregate || access.ProfileId is not null)
            throw new InvalidOperationException("Нужно разрешение на глобальную статистику AdGuard Home.");
        var script = Router.FamilyAghRead(port, auth, access.ReadDetails);
        var frames = await Router.FetchFamily(Connection, password, script, 3, token);
        return FamilyAghView.Read(frames[0], frames[1], frames[2], access);
    }
}

public sealed partial class Router
{
    internal const string FamilyProfileRead = """
        if [ -e /etc/config/parental_control_v2 ]; then
          family_uci profiles
        else
          ubus -t 3 call parental-control get_config '{}' | project profiles
          ubus -t 3 call parental-control get_app_list '{}' | project categories
        fi
        """;

    internal static string FamilyPanelLogin(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Any(char.IsControl) ||
            System.Text.Encoding.UTF8.GetByteCount(password) > 256)
            throw new ArgumentException("Недопустимый формат пароля панели.");
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(password);
        try
        {
            return "panel_input='" + Convert.ToBase64String(bytes) + "'\n" + MaintenanceScript("family-panel.sh") + "\n";
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static string FamilyAghRead(int port, string? auth, bool details, bool viaPanel = false)
    {
        if (viaPanel && (port != 3000 || auth is not null) || port is < 1 or > 65535 || auth is not null &&
            (auth.Length > 1536 || !Regex.IsMatch(auth, @"\A[A-Za-z0-9+/]+={0,2}\z", RegexOptions.CultureInvariant)))
            throw new ArgumentException("Некорректные данные локального API AdGuard Home.");
        string number = port.ToString(CultureInfo.InvariantCulture);
        string credentials = auth is null ? "" : $"header = \"Authorization: Basic {auth}\"";
        string transport = viaPanel ? "panel_check || return 1; host=127.0.0.1; family=-4" : ":";
        string postcheck = viaPanel ? "panel_check || listener_status=$?" : ":";
        string destination = viaPanel ? "80" : number;
        if (viaPanel) credentials = "header = \"Cookie: Admin-Token=$panel_sid\"";
        string stats = details ? "agh-rankings" : "agh-totals";
        return $$"""
            for tool in curl netstat awk readlink; do command -v "$tool" >/dev/null || exit 1; done
            same_listener() {
              identity=$(netstat -lntp 2>/dev/null | awk '
                ($1=="tcp" || $1=="tcp6") && $4~/:{{number}}$/ && $6=="LISTEN" {
                  total++
                  if (NF==7 && $7~/^[1-9][0-9]*\/AdGuardHome$/) listener=$4 " " $7
                }
                END {if (total!=1 || listener=="") exit 1; print listener}') || return 1
              pid=${identity##* }
              pid=${pid%/*}
              [ "$(readlink "/proc/$pid/exe")" = /usr/bin/AdGuardHome ] || return 1
              awk '$1=="Uid:" && $2=="0" && $3=="0" {ok=1} END{exit !ok}' "/proc/$pid/status" || return 1
              printf '%s\n' "$identity"
            }
            listener=$(same_listener) || exit 1
            case "${listener%% *}" in
              '127.0.0.1:{{number}}'|'0.0.0.0:{{number}}') host=127.0.0.1; family=-4 ;;
              # Keep IPv6 listeners on IPv6 loopback regardless of their dual-stack setting.
              ':::{{number}}'|'::1:{{number}}'|'[::]:{{number}}'|'[::1]:{{number}}') host='[::1]'; family=-6 ;;
              *) exit 1 ;;
            esac
            check_listener() {
              current=$(same_listener) && [ "$current" = "$listener" ]
            }
            line_break='
            '
            query() {
              check_listener || return 1
              {{transport}}
              curl_status=0
              response=$(curl -q "$family" --globoff --noproxy '*' -sS --proto '=http' \
                --connect-timeout 2 --max-time 4 --max-filesize 131072 \
                --write-out '\n%{http_code}' \
                --config - "http://$host:{{destination}}/control/$1" <<FAMILY_AUTH | bounded_response
            {{credentials}}
            FAMILY_AUTH
              ) || curl_status=$?
              listener_status=0
              check_listener || listener_status=$?
              {{postcheck}}
              [ "$curl_status" -eq 0 ] || return 1
              [ "$listener_status" -eq 0 ] || return 1
              case "$response" in
                *"$line_break"401|*"$line_break"403) printf 'FBX_AGH_AUTH\n'; exit 0 ;;
                *"$line_break"404|*"$line_break"405)
                  if [ "$1" = stats/config ]; then return 42; fi
                  return 1 ;;
                *"$line_break"200) response=${response%"$line_break"*} ;;
                *) return 1 ;;
              esac
            }
            # Bound even chunked bodies on older curl. The last four bytes are LF and HTTP code.
            bounded_response() {
              lua -e 'local s=io.read(131077); if not s or #s>131076 or s:find("%z") then os.exit(1) end; io.write(s)'
            }
            query status || exit $?
            version=$(printf '%s\n' "$response" | project agh-version) || exit 1
            case "$version" in
              \"v0.107.*\"|\"v0.108.*\"|\"0.107.*\"|\"0.108.*\") ;;
              *) exit 1 ;;
            esac
            # The modern endpoint uses milliseconds. Older builds report whole days.
            period_path=stats/config
            period_field=agh-config
            if query "$period_path"; then :
            else
              [ "$?" = 42 ] || exit 1
              period_path=stats_info
              period_field=agh-period
              query "$period_path" || exit 1
            fi
            before=$(printf '%s\n' "$response" | project "$period_field") || exit 1
            query stats || exit $?
            statistics=$(printf '%s\n' "$response" | project {{stats}}) || exit 1
            query "$period_path" || exit 1
            after=$(printf '%s\n' "$response" | project "$period_field") || exit 1
            printf '%s\n' "$before" "$statistics" "$after"
            """;
    }

    internal static async Task<string[]> FetchFamily(Profile profile, string? password, string operation,
        int frameCount, CancellationToken token)
    {
        var source = operation == FamilyProfileRead
            ? "family_uci() { FLINTBOX_FAMILY_SOURCE=\"$1\" lua -e " + MaintenanceArg(MaintenanceScript("family-uci.lua")) + "; }\n"
            : "";
        string command = NetworkChangesScripts.Common + "\nsupported || exit 1\nulimit -c 0\nexec 2>/dev/null\nset -o pipefail\n" + source
            + "command -v lua >/dev/null || exit 1\nproject() { FLINTBOX_FAMILY_FIELD=\"$1\" lua -e "
            + MaintenanceArg(MaintenanceScript("family-read.lua")) + "; }\n" + operation + "\n";
        string result = await RunNetworkScript(profile, password, command, token);
        if (result == "FBX_AGH_AUTH" && frameCount == 3)
            throw new AdGuardAccessException();
        string[] frames = result.Split('\n');
        if (frames.Length != frameCount || frames.Any(string.IsNullOrEmpty))
            throw new InvalidDataException("Снимок семейного сервиса недоступен.");
        return frames;
    }
}
