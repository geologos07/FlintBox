#!/bin/bash
# SPDX-License-Identifier: MPL-2.0
set -Eeuo pipefail
cd -P "$(dirname "$0")/.."
case "$PWD" in /d/*|/D/*) ;; *) echo 'Run from a project on D:' >&2; exit 2 ;; esac

root=$PWD
workspace="$root/.tools/v110"
mkdir -p "$workspace"
[[ $(cd -P "$workspace" && pwd) == "$workspace" ]] || exit 2
export TEMP="$workspace" TMP="$workspace" TMPDIR="$workspace"
export LC_ALL=C PATH=/usr/bin BASH_ENV=/dev/null ENV=/dev/null
fixture=$(mktemp -d "$workspace/ow06.XXXXXXXX")
cleanup(){
    case "$fixture" in "$workspace"/ow06.????????) rm -rf -- "$fixture" ;; esac
}
trap cleanup EXIT

mkdir -p "$fixture"/etc/{config,init.d} "$fixture"/proc/self "$fixture"/tmp
mkdir -p "$fixture/tmp/sysinfo"
printf 'sample,board\n' > "$fixture/tmp/sysinfo/board_name"
printf "DISTRIB_ID='OpenWrt'\n" > "$fixture/etc/openwrt_release"
printf '100.0\n' > "$fixture/proc/uptime"
touch "$fixture/proc/self/mountinfo"
for service in network dnsmasq; do
    printf '#!/bin/sh\nexit 1\n' > "$fixture/etc/init.d/$service"
    chmod +x "$fixture/etc/init.d/$service"
done

cat > "$fixture/network.show" <<'UCI'
network.uplink=interface
network.uplink.proto='dhcp'
network.uplink.metric='20'
network.lan=interface
network.lan.proto='static'
network.lan.ipaddr='192.0.2.1'
network.backup=interface
network.backup.proto='dhcp'
network.backup.metric='80'
UCI
cat > "$fixture/dhcp.show" <<'UCI'
dhcp.lan=dhcp
dhcp.lan.interface='lan'
dhcp.lan.leasetime='12h'
dhcp.main=dnsmasq
dhcp.main.local_ttl='120'
dhcp.main.cachesize='150'
dhcp.main.rebind_protection='1'
dhcp.client=host
dhcp.client.name='lab-client'
dhcp.client.mac='02:00:00:00:00:01'
dhcp.client.ip='192.0.2.10'
UCI
cat > "$fixture/wireless.show" <<'UCI'
wireless.radio0=wifi-device
wireless.radio0.channel='36'
wireless.radio1=wifi-device
wireless.radio1.channel='auto'
wireless.main=wifi-iface
wireless.main.device='radio0'
wireless.main.mode='ap'
wireless.main.ssid='lab-main'
wireless.main.key='fixture-secret'
wireless.main.auth_secret='fixture-radius-secret'
wireless.guest=wifi-iface
wireless.guest.device='radio1'
wireless.guest.mode='ap'
wireless.guest.ssid='lab-guest'
UCI
cat > "$fixture/etc/config/network" <<'UCI'
config interface 'uplink'
    option proto 'dhcp'
    option metric '20'
config interface 'lan'
    option proto 'static'
    option ipaddr '192.0.2.1'
config interface 'backup'
    option proto 'dhcp'
    option metric '80'
UCI
cat > "$fixture/etc/config/dhcp" <<'UCI'
config dhcp 'lan'
    option interface 'lan'
    option leasetime '12h'
config dnsmasq 'main'
    option local_ttl '120'
    option cachesize '150'
    option rebind_protection '1'
config host 'client'
    option name 'lab-client'
    option mac '02:00:00:00:00:01'
    option ip '192.0.2.10'
UCI
cat > "$fixture/etc/config/wireless" <<'UCI'
config wifi-device 'radio0'
    option channel '36'
config wifi-device 'radio1'
    option channel 'auto'
config wifi-iface 'main'
    option device 'radio0'
    option mode 'ap'
    option ssid 'lab-main'
    option key 'fixture-secret'
    option auth_secret 'fixture-radius-secret'
config wifi-iface 'guest'
    option device 'radio1'
    option mode 'ap'
    option ssid 'lab-guest'
UCI

# Test doubles expose only fixture state. Unexpected operations fail closed.
id(){ [[ $* == '-u' ]] && printf '%s\n' "${uid:-0}"; }
uname(){ [[ $* == '-s' ]] && printf 'Linux\n'; }
mount(){ return 1; }
umount(){ return 1; }
flock(){ return 1; }
wifi(){ return 1; }
timeout(){
    [[ $# -ge 5 && $1 == -k && $2 == 1 && ( $3 == 3 || $3 == 4 ) ]] || return 1
    shift 3
    case "$1" in ubus|ip|nft) "$@" ;; *) return 1 ;; esac
}
uci(){
    case "$*" in
        "-q changes $package")
            if [[ ${pending:-0} == 1 ]]; then printf '%s\n' "$ow_path=external"; fi ;;
        "-q export $package")
            if [[ -n ${scalar_as_list:-} ]]; then
                sed "s/option $scalar_as_list/list $scalar_as_list/" "$fixture/etc/config/$package"
            else
                cat "$fixture/etc/config/$package"
            fi ;;
        "-q show $package")
            cat "$fixture/$package.show"
            if [[ ${malformed_show:-0} == 1 ]]; then printf 'malformed\n'; fi ;;
        '-q get wireless.main.disabled')
            [[ ${ap_disabled:-0} == 1 ]] && printf '1\n' ;;
        "-q -X show $package."*)
            awk -F= -v key="$4" '$1==key || index($1,key".")==1' "$fixture/$package.show" ;;
        "-q get $package."*)
            awk -F= -v key="$3" '$1==key {
                value=substr($0,index($0,"=")+1)
                gsub(/^\047|\047$/, "", value)
                print value
                found=1
            } END {exit !found}' "$fixture/$package.show" ;;
        *) return 1 ;;
    esac
}
ubus(){
    case "$*" in
        'call uci get '*)
            [[ ${method_missing:-0} == 0 ]] || return 1
            case "$4" in
                '{"config":"dhcp","type":"dnsmasq"}')
                    printf '%s\n' "${resolver_schema:-dnsmasq}" ;;
                "{\"config\":\"$package\",\"type\":\"$kind\"}")
                    printf '%s\n' "${ubus_schema:-$kind}" ;;
                *) return 1 ;;
            esac ;;
        'call service list {"name":"dnsmasq"}') printf '%s\n' "${resolver_running:-true}" ;;
        'call network.interface.uplink status') printf '%s\n' "${uplink_status:-true:dhcp}" ;;
        'call network.interface.backup status') printf '%s\n' "${backup_status:-false:dhcp}" ;;
        'call network.interface.lan status') printf 'true:static\n' ;;
        'call network.wireless status') printf '%s\n' "${wireless_status:-main-active}" ;;
        *) return 1 ;;
    esac
}
# The reply tokens model the values returned for each exact JSON query.
jsonfilter(){
    local reply
    reply=$(cat)
    [[ $# == 2 && $1 == -e ]] || return 1
    case "$2" in
        '@.values[*][".type"]'|'@.dnsmasq.instances[*].running') printf '%s\n' "$reply" ;;
        '@.up') printf '%s\n' "${reply%:*}" ;;
        '@.proto') printf '%s\n' "${reply#*:}" ;;
        '@.radio0.up') [[ $reply == main-active ]] && printf 'true\n' ;;
        '@.radio1.up') [[ $reply == guest-active ]] && printf 'true\n' ;;
        '@.radio0.interfaces[*].section') printf 'main\n' ;;
        '@.radio1.interfaces[*].section') printf 'guest\n' ;;
        *) return 1 ;;
    esac
}
ip(){
    case "$*" in
        '-4 rule show'|'-6 rule show')
            printf '0: from all lookup local\n32766: from all lookup main\n'
            if [[ $1 == -4 && ${extra_rule:-0} == 1 ]]; then
                printf '1000: from all lookup 101\n'
            fi ;;
        *) return 1 ;;
    esac
}
nft(){
    [[ $* == '-s list ruleset' && ${nft_unavailable:-0} == 0 ]] || return 1
    printf 'table inet fw4 {\n}\n'
}

expect_line(){ grep -Fxq -- "$1" <<< "$reply"; }
reject_line(){ ! grep -Fq -- "$1" <<< "$reply"; }
refuses_guard(){ ! ow_guard && ! ow_verify; }
select_target(){
    package=$1 kind=$2 ow_path="$1.$3"
    ow_value=$(printf '%s' "$4" | base64 | tr -d '\n')
}
positive(){
    select_target "$@"
    ow_contract
    ow_live "${ow_path%.*}"
    ow_writable
    ow_guard
    ow_verify
    reply=$(ow_read)
    expect_line 'access ready'
    expect_line "digest $(digest "$fixture/etc/config/$package")"
    expect_line "$ow_path='$4'"
    expect_line 'FBX_NET OK'
    ow_value='incorrect'
    ! ow_verify
}
reject_read(){
    reply=$(ow_read)
    [[ $reply == "FBX_NET $1" ]]
}

localize(){
    sed -E "s#/(etc|tmp|proc|sys|lib|sbin|usr/share)/#$fixture/\1/#g;
        s# /(etc|tmp|proc|sys|lib|sbin|usr/share)([[:blank:]]|\$)# $fixture/\1\2#g;
        s/\r\$//"
}
for edition in src; do
    (
        scenario=setup
        trap 'printf "OW06 %s failed at %s (line %s)\n" "$edition" "$scenario" "$LINENO" >&2' ERR
        guard="$fixture/guard"
        # Load the same Common preamble followed by the actual adapter.
        {
            awk '/const string Common = / {body=1; next}
                body && /^        """/ {exit}
                body {sub(/^        /,""); print}' "$root/$edition/NetworkChangesScripts.cs"
            cat "$root/$edition/openwrt-guard.sh"
        } | localize > "$guard"
        if sed "s#$fixture#FIXTURE#g" "$guard" |
            grep -E '(^|[^[:alnum:]_.-])/(etc|tmp|proc|sys|lib|sbin|usr/share)([^[:alnum:]_]|$)'; then
            echo 'Unmapped OpenWrt pathname' >&2
            exit 1
        fi
        source "$guard"

        scenario=network
        positive network interface uplink.metric 20
        reject_line network.backup
        expect_line "network.lan.ipaddr='192.0.2.1'"
        select_target network interface lan.metric 20
        refuses_guard
        select_target network interface lan.ipaddr 192.0.2.1
        refuses_guard
        scenario=board-pin
        select_target network interface uplink.metric 20
        ow_board='sample,board'
        ow_guard
        ow_board='changed,board'
        reject_read UNSUPPORTED
        refuses_guard
        unset ow_board
        scenario=dhcp
        positive dhcp dhcp lan.leasetime 12h
        reject_line dhcp.main
        scenario=dns
        positive dhcp dnsmasq main.local_ttl 120
        reject_line dhcp.client
        positive dhcp dnsmasq main.cachesize 150
        positive dhcp dnsmasq main.rebind_protection 1
        select_target dhcp dnsmasq main.rebind_protection 0
        refuses_guard
        scenario=cache-list
        select_target dhcp dnsmasq main.cachesize 150
        scalar_as_list=cachesize
        reject_read SCHEMA
        refuses_guard
        unset scalar_as_list
        scenario=host
        positive dhcp host client.name lab-client
        reject_line dhcp.lan
        scenario=wifi
        positive wireless wifi-iface main.ssid lab-main
        expect_line "wireless.radio0.channel='36'"
        reject_line wireless.guest
        reject_line fixture-secret
        reject_line fixture-radius-secret
        reject_line wireless.main.key
        reject_line wireless.main.auth_secret
        scenario=read-only-channel
        select_target wireless wifi-iface radio0.channel 36
        refuses_guard
        scenario=channel-list
        select_target wireless wifi-iface main.ssid lab-main
        scalar_as_list=channel
        reject_read SCHEMA
        refuses_guard
        unset scalar_as_list

        scenario=other-radio
        select_target wireless wifi-iface main.ssid lab-main
        wireless_status=guest-active
        reply=$(ow_read)
        expect_line "wireless.guest.ssid='lab-guest'"
        reject_line wireless.main
        refuses_guard
        unset wireless_status
        scenario=disabled-ap
        ap_disabled=1
        reject_read UNSUPPORTED
        refuses_guard
        unset ap_disabled

        scenario=other-uplink
        select_target network interface uplink.metric 20
        uplink_status=false:dhcp backup_status=true:dhcp
        reply=$(ow_read)
        expect_line "network.backup.metric='80'"
        reject_line network.uplink
        refuses_guard
        unset uplink_status backup_status

        scenario=ambiguous-resolver
        select_target dhcp dnsmasq main.local_ttl 120
        resolver_schema=$'dnsmasq\ndnsmasq'
        reject_read UNSUPPORTED
        refuses_guard
        unset resolver_schema
        resolver_running=$'true\ntrue'
        reject_read UNSUPPORTED
        refuses_guard
        unset resolver_running

        scenario=missing-method
        select_target network interface uplink.metric 20
        method_missing=1
        reject_read UNSUPPORTED
        refuses_guard
        unset method_missing
        scenario=stale-uci
        pending=1
        reject_read CONFLICT
        refuses_guard
        unset pending
        scenario=one-item-list
        scalar_as_list=metric
        reject_read SCHEMA
        refuses_guard
        unset scalar_as_list
        scenario=missing-nft
        nft_unavailable=1
        reply=$(ow_read)
        expect_line 'access readonly'
        expect_line "network.uplink.metric='20'"
        refuses_guard
        unset nft_unavailable
        scenario=extra-policy-rule
        baseline=$(ow_routes)
        extra_rule=1
        reply=$(ow_routes)
        expect_line '1000: from all lookup 101'
        [[ $baseline != "$reply" ]]
        ow_writable
        ow_guard
        unset extra_rule
        scenario=invalid-schema
        ubus_schema=$'interface\nunknown'
        reject_read UNSUPPORTED
        refuses_guard
        unset ubus_schema
        malformed_show=1
        reject_read SCHEMA
        unset malformed_show
        scenario=non-root
        uid=1000
        reject_read UNSUPPORTED
        refuses_guard
        printf 'OW06 %s passed\n' "$edition"
    )
done
