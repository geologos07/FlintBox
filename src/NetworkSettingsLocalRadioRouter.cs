// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;

internal sealed partial class DeviceOperations
{
    internal Task<LocalRadioCapabilities> ReadLocalRadio(string? password, string radio, string band, bool mediaTek,
        string? country, CancellationToken token) => Router.ReadLocalRadio(Connection, password, radio, band, mediaTek, country, token);
}

public sealed partial class Router
{
    internal static async Task<LocalRadioCapabilities> ReadLocalRadio(Profile profile, string? password, string radio,
        string band, bool mediaTek, string? country, CancellationToken token)
    {
        string argument = NetworkInput.Quote(NetworkInput.Name(radio));
        string driver = mediaTek ? "mtk" : "mac80211";
        const string script = """
            supported || result PLATFORM
            [ "$(uci -q get "wireless.$radio")" = wifi-device ] &&
                [ "$(uci -q get "wireless.$radio.type")" = "$driver" ] || result UNSUPPORTED
            for tool in iw readlink awk; do
                command -v "$tool" >/dev/null || result UNSUPPORTED
            done
            if [ "$driver" = mtk ]; then
                command -v iwinfo >/dev/null || result UNSUPPORTED
                case "$radio" in
                    mt798611) anchor=wifi2g; interfaces=ra0 ;;
                    mt798612) anchor=wifi5g; interfaces=rax0 ;;
                    *) result UNSUPPORTED ;;
                esac
                [ "$(uci -q get "wireless.$anchor")" = wifi-iface ] &&
                    [ "$(uci -q get "wireless.$anchor.mode")" = ap ] &&
                    [ "$(uci -q get "wireless.$anchor.device")" = "$radio" ] &&
                    [ "$(uci -q get "wireless.$anchor.ifname")" = "$interfaces" ] || result UNSUPPORTED
                frequencies=$(iwinfo "$interfaces" freqlist 2>/dev/null) || result UNSUPPORTED
                printf '%s\n' "$frequencies" | awk '{sub(/^[[:space:]]+/, ""); print "FREQ " $0}'
            else
                command -v ubus >/dev/null && command -v jsonfilter >/dev/null || result UNSUPPORTED
                wireless=$(ubus -t 3 call network.wireless status) || result UNSUPPORTED
                interfaces=$(printf '%s\n' "$wireless" | jsonfilter -e "@.$radio.interfaces[*].ifname") || result UNSUPPORTED
            fi
            phy=
            for iface in $interfaces; do
                case "$iface" in ""|*[!a-zA-Z0-9_-]*) result UNSUPPORTED ;; esac
                link=$(readlink "/sys/class/net/$iface/phy80211") || result UNSUPPORTED
                observed=${link##*/}
                case "$observed" in phy*) ;; *) result UNSUPPORTED ;; esac
                case "${observed#phy}" in ""|*[!0-9]*) result UNSUPPORTED ;; esac
                [ -z "$phy" ] || [ "$phy" = "$observed" ] || result UNSUPPORTED
                phy=$observed
            done
            [ -n "$phy" ] || result UNSUPPORTED
            iw phy "$phy" info || result UNSUPPORTED
            for iface in $interfaces; do
                if [ "$driver" = mac80211 ] && command -v iwinfo >/dev/null; then
                    iwinfo "$iface" txpowerlist 2>/dev/null | awk '{sub(/^[[:space:]]+/, ""); print "TX " $0}'
                fi
                if command -v hostapd_cli >/dev/null && command -v timeout >/dev/null; then
                    timeout -k 1 2 hostapd_cli -i "$iface" get_config 2>/dev/null | awk -F= '
                        $1=="key_mgmt" {mode=$2}
                        $1=="wpa" {protocol=$2}
                        $1=="rsn_pairwise_cipher" && $2 ~ /(^|[[:space:]])CCMP([[:space:]]|$)/ {ccmp=1}
                        END {
                            if(protocol!=2 || !ccmp) exit
                            psk=mode ~ /(^|[[:space:]])WPA-PSK([[:space:]]|$)/
                            sae=mode ~ /(^|[[:space:]])SAE([[:space:]]|$)/
                            if(psk && sae) print "SEC sae-mixed"
                            else if(psk) print "SEC psk2"
                            else if(sae) print "SEC sae"
                        }'
                fi
            done
            result OK
            """;
        string variables = "\nradio=" + argument + "\ndriver=" + NetworkInput.Quote(driver) + "\n";
        string output = await RunNetworkScript(profile, password, NetworkChangesScripts.Common + variables + script, token);
        if (!output.EndsWith("\nFBX_NET OK", StringComparison.Ordinal))
            throw new InvalidOperationException("Драйвер не подтвердил возможности радио. Проверьте состояние основной точки доступа.");
        return LocalRadioCapabilities.Parse(output, band, mediaTek, country);
    }
}
