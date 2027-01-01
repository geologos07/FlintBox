# SPDX-License-Identifier: MPL-2.0
# Only the explicit, platform-pinned standard OpenWrt session loads this adapter.
supported(){
    [ "$(id -u)" = 0 ] && [ "$(uname -s)" = Linux ] &&
    { [ -z "${ow_board:-}" ] || { safe_file /tmp/sysinfo/board_name && [ "$(cat /tmp/sysinfo/board_name)" = "$ow_board" ]; }; } &&
    [ ! -e /etc/glversion ] && [ ! -L /etc/glversion ] &&
    { grep -Eiq "^DISTRIB_ID=['\"]?OpenWrt['\"]?$" /etc/openwrt_release 2>/dev/null ||
      grep -Eiq "^ID=['\"]?openwrt['\"]?$" /etc/os-release 2>/dev/null; }
}
ow_contract(){
    case "$package:$kind" in
        network:interface|dhcp:dhcp|dhcp:dnsmasq|dhcp:host|wireless:wifi-iface) ;;
        *) return 1 ;;
    esac
    supported || return 1
    for cmd in ubus jsonfilter uci timeout awk sha256sum cut wc grep; do
        command -v "$cmd" >/dev/null || return 1
    done
    [ -d /etc/config ] && [ ! -L /etc/config ] &&
        safe_file "/etc/config/$package" && [ -r "/etc/config/$package" ] &&
        [ "$(wc -c < "/etc/config/$package")" -le 524288 ] || return 1
    local reply types
    # rpcd uci.get returns a values table. Discard unrelated options locally.
    reply=$(timeout -k 1 4 ubus call uci get "{\"config\":\"$package\",\"type\":\"$kind\"}") &&
        [ -n "$reply" ] && [ "${#reply}" -le 524288 ] || return 1
    types=$(printf '%s\n' "$reply" | jsonfilter -e '@.values[*][".type"]') || return 1
    printf '%s\n' "$types" | awk -v t="$kind" '$0!=t {bad=1} END{exit bad || NR<1}' || return 1
    case "$package" in
        dhcp)
            # Do not infer the owning instance from an unrelated running resolver.
            reply=$(timeout -k 1 4 ubus call uci get '{"config":"dhcp","type":"dnsmasq"}') &&
                [ "$(printf '%s\n' "$reply" | jsonfilter -e '@.values[*][".type"]')" = dnsmasq ] &&
                reply=$(timeout -k 1 4 ubus call service list '{"name":"dnsmasq"}') &&
                [ "$(printf '%s\n' "$reply" | jsonfilter -e '@.dnsmasq.instances[*].running')" = true ] ;;
        wireless)
            ow_radios=$(timeout -k 1 4 ubus call network.wireless status) &&
                [ -n "$ow_radios" ] && [ "${#ow_radios}" -le 524288 ] ;;
        network) : ;;
    esac
}
ow_live(){
    local key="$1" iface data dev id proto
    case "$kind" in
        interface|dhcp)
            if [ "$kind" = interface ]; then
                iface=${key#network.}
                proto=$(uci -q get "$key.proto") || return 1
                case "$iface:$proto" in lan:static|*:dhcp) ;; *) return 1 ;; esac
            else
                iface=$(uci -q get "$key.interface") || return 1
            fi
            case "$iface" in ''|*[!a-zA-Z0-9_]*) return 1 ;; esac
            data=$(timeout -k 1 3 ubus call "network.interface.$iface" status) &&
                [ "$(printf '%s\n' "$data" | jsonfilter -e '@.up')" = true ] || return 1
            [ "$kind" != interface ] || [ "$(printf '%s\n' "$data" | jsonfilter -e '@.proto')" = "$proto" ] ;;
        wifi-iface)
            [ "$(uci -q get "$key.mode")" = ap ] && dev=$(uci -q get "$key.device") || return 1
            case "$dev" in ''|*[!a-zA-Z0-9_]*) return 1 ;; esac
            case "$(uci -q get "$key.disabled" || :)" in ''|0) ;; *) return 1 ;; esac
            case "$(uci -q get "wireless.$dev.disabled" || :)" in ''|0) ;; *) return 1 ;; esac
            id=$(uci -q -X show "$key" | awk -F '[.=]' 'NR==1 {print $2}') || return 1
            case "$id" in ''|*[!a-zA-Z0-9_]*) return 1 ;; esac
            [ "$(printf '%s\n' "$ow_radios" | jsonfilter -e "@.$dev.up")" = true ] &&
                printf '%s\n' "$ow_radios" | jsonfilter -e "@.$dev.interfaces[*].section" | grep -Fxq "$id" ;;
        host|dnsmasq) : ;;
    esac
}
ow_clean(){
    local delta
    delta=$(uci -q changes "$package") && [ -z "$delta" ]
}
ow_portable=yes
ow_routes(){
    local v4 v6 tables
    v4=$(timeout -k 1 3 ip -4 rule show) && [ -n "$v4" ] &&
        v6=$(timeout -k 1 3 ip -6 rule show) && [ -n "$v6" ] &&
        tables=$(timeout -k 1 3 nft -s list ruleset) &&
        [ "${#tables}" -le 524288 ] || return 1
    printf '%s\n' "$v4" "$v6"
    printf '%s\n' "$tables" | awk '
        /^table / {external=($2!="inet" || $3!="fw4"); if(!external) fw4++}
        external {print}
        /^}/ {external=0}
        END{if(fw4!=1)exit 1}'
}
ow_writable(){
    for cmd in base64 cp cmp mkdir mv rm rmdir sha256sum sleep timeout flock mount umount ls cat basename tr; do
        command -v "$cmd" >/dev/null || return 1
    done
    ow_routes >/dev/null || return 1
    [ -w /etc/config ] && [ -w "/etc/config/$package" ] && [ -r /proc/self/mountinfo ] &&
        [ -r /proc/uptime ] && [ -w /tmp ] || return 1
    [ ! -e /etc/.flintbox-maintenance ] && [ ! -L /etc/.flintbox-maintenance ] || return 1
    case "$package" in
        network) [ -x /etc/init.d/network ] ;;
        wireless) command -v wifi >/dev/null ;;
        dhcp) [ -x /etc/init.d/dnsmasq ] ;;
    esac
}
ow_scalar(){
    local exported
    # A single-element UCI list is indistinguishable from a scalar in "show".
    exported=$(uci -q export "$package") || return 1
    case "$kind" in
        interface)
            options='proto|metric|device|ifname'
            if printf '%s\n' "$exported" | awk '$1=="config" {active=($2=="interface" && $3=="\047lan\047")}
                active && $1=="list" && $2=="ipaddr" {exit 1}'; then
                options="$options|ipaddr"
            fi ;;
        dhcp) options='interface|start|limit|ignore|dynamicdhcp|dhcpv4|leasetime' ;;
        dnsmasq) options='domainneeded|local_ttl|cachesize|rebind_protection' ;;
        wifi-iface) options='device|mode|ssid|hidden|disabled' ;;
        host) options='name|mac|ip' ;;
    esac
    printf '%s\n' "$exported" | awk -v t="$kind" -v opts="$options" '
        $1=="config" {active=($2==t)}
        $1=="config" {radio=(t=="wifi-iface" && $2=="wifi-device")}
        $1=="list" && ((active && $2 ~ ("^(" opts ")$")) || (radio && $2=="channel")) {exit 1}' || return 1
}
ow_guard(){
    local cache
    case "$kind:${ow_path##*.}" in
        interface:metric|dhcp:leasetime|dnsmasq:local_ttl|dnsmasq:domainneeded|dnsmasq:cachesize|dnsmasq:rebind_protection|wifi-iface:ssid|wifi-iface:hidden|host:name) ;;
        *) return 1 ;;
    esac
    [ "$(uci -q get "${ow_path%.*}")" = "$kind" ] && ow_contract && ow_clean && ow_scalar && ow_writable && ow_live "${ow_path%.*}" || return 1
    case "$kind:${ow_path##*.}" in
        interface:metric)
            [ "$(uci -q get "${ow_path%.*}.proto")" = dhcp ] ;;
        dnsmasq:rebind_protection)
            [ "${ow_value:-}" = 'MQ==' ] || return 1
            case "$(uci -q get "$ow_path")" in 0|1) ;; *) return 1 ;; esac ;;
        dnsmasq:cachesize)
            cache=$(uci -q get "$ow_path") || return 1
            case "$cache" in ''|*[!0-9]*) return 1 ;; esac
            [ "${#cache}" -le 5 ] && [ "$cache" -le 10000 ] ;;
    esac
}
ow_verify(){
    local actual
    ow_guard && actual=$(uci -q get "$ow_path") &&
        [ "$(printf '%s' "$actual" | base64 | tr -d '\n')" = "$ow_value" ]
}
ow_read(){
    ow_contract || result UNSUPPORTED
    ow_clean || result CONFLICT
    src="/etc/config/$package"
    prior=$(digest "$src") || result UNSUPPORTED
    ow_scalar || result SCHEMA
    records=$(uci -q show "$package") || result UNSUPPORTED
    live=''
    case "$kind" in
        interface|dhcp|wifi-iface)
            candidates=$(printf '%s\n' "$records" | awk -F= -v t="$kind" '$2==t && $1 ~ /^[^.]+[.][^.]+$/ {print $1}')
            count=0
            while IFS= read -r name; do
                count=$((count+1))
                [ "$count" -le 32 ] || result SCHEMA
                if ow_live "$name"; then live="$live $name "; fi
            done <<FBX_LIVE
$candidates
FBX_LIVE
            [ -n "$live" ] || result UNSUPPORTED ;;
    esac
    selected=$(printf '%s\n' "$records" | awk -v live="$live" -v p="$package." -v t="$kind" -v opts="$options" '
        index($0,p)!=1 {exit 1}
        {
            eq=index($0,"="); if(!eq) exit 1
            key=substr($0,length(p)+1,eq-length(p)-1)
            n=split(key,k,".")
            if(n==1) {
                section=key
                typ=substr($0,eq+1)
                if(typ==t && live!="" && !index(live," " p key " ")) typ=""
                if(typ==t || (t=="wifi-iface" && typ=="wifi-device")) print
            } else if(n==2 && section==k[1]) {
                if(typ==t && k[2] ~ ("^(" opts ")$") && (t!="interface" || k[2]!="ipaddr" || section=="lan")) print
                if(t=="wifi-iface" && typ=="wifi-device" && k[2]=="channel") print
            }
        }') || result SCHEMA
    ow_clean && [ "$prior" = "$(digest "$src")" ] || result STALE
    [ -n "$selected" ] || result SCHEMA
    if ow_writable; then printf 'access ready\n'; else printf 'access readonly\n'; fi
    printf 'digest %s\n%s\n' "$prior" "$selected"
    result OK
}
