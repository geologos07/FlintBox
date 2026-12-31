#!/bin/sh
# Return only known topology fields. No ARP refresh, writes, cloud calls or onboarding data.
PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C
export PATH LC_ALL
exec 2>/dev/null

if command -v uci >/dev/null; then
    role=$(uci -q show prplmesh | awk -F"'" '
        NF==3 && $1~/^prplmesh\..+\.management_mode=$/ &&
        $2~/^(Multi-AP-Controller-and-Agent|Multi-AP-Agent|Multi-AP-Controller|Not-Multi-AP)$/ {line=$2; total++}
        END {if(total==1) print line}')
    [ -z "$role" ] || printf 'role\t%s\n' "$role"
    for interface in lan wan; do
        proto=$(uci -q get "network.$interface.proto")
        case "$proto" in
            static|dhcp|dhcpv6|pppoe|none|qmi|mbim) printf '%s-proto\t%s\n' "$interface" "$proto";;
        esac
    done
fi

for hci in /sys/class/bluetooth/hci[0-9]*; do
    if [ -e "$hci" ]; then printf 'bluetooth\tyes\n'; break; fi
done
for control in /sys/class/usbmisc/cdc-wdm[0-9]*; do
    driver=$(readlink "$control/device/driver") || continue
    case "$driver" in */qmi_wwan|*/cdc_mbim) printf 'modem\tyes\n'; break;; esac
done
for output in /sys/class/drm/card*-*; do
    if [ "$(cat "$output/status")" = connected ]; then printf 'display\tyes\n'; break; fi
done

# Match the AP management IP to a live local neighbour, then a unique learned DSA LAN port.
# The port is the observed forwarding path, which can include a switch between the devices.
address=$1
case "$address" in
    ''|*[!0-9.]*|-*) address=;;
esac
if [ -n "$address" ] && command -v bridge >/dev/null; then
    observed=$(ip -4 neigh show to "$address" | awk -v ip="$address" '
        $1==ip && $2=="dev" && $3~/^[A-Za-z0-9_+.-]+$/ && $4=="lladdr" &&
        $5~/^[a-fA-F0-9:]+$/ && length($5)==17 && $NF~/^(REACHABLE|STALE|DELAY|PROBE)$/ {
            key=$3" "tolower($5)
            if(!seen[key]++) {observed=key; count++}
        }
        END {if(count==1) print observed}')
    if [ -n "$observed" ]; then
        dev=${observed%% *}
        addr=${observed#* }
        if [ -d "/sys/class/net/$dev/bridge" ]; then
            port=$(bridge fdb show br "$dev" | awk -v d="$dev" -v mac="$addr" '
                tolower($1)==mac && $2=="dev" && $3~/^lan[0-9]+$/ {
                    allowed=0
                    for(i=4;i<=NF;i++){
                        if($i=="master" && $(i+1)==d) allowed=1
                        if($i=="permanent" || $i=="static" || $i=="self") {allowed=0; break}
                    }
                    if(allowed && !seen[$3]++) {port=$3; count++}
                }
                END {if(count==1) print port}')
            if [ -n "$port" ] && [ -d "/sys/class/net/$dev/brif/$port" ]; then
                printf 'learned-port\t%s\nagent-ip\t%s\n' "$port" "$address"
            fi
        fi
    fi
fi
printf 'topology-flint-end\n'
