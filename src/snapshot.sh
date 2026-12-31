export LC_ALL=C
printf 'model %s\nfirmware %s\nkernel %s\n' "$(cat /tmp/sysinfo/model)" "$(cat /etc/glversion)" "$(uname -r)"
awk '{print "uptime",$1}' /proc/uptime
head -1 /proc/stat
awk '/^MemTotal:/ {t=$2} /^MemAvailable:/ {a=$2}
     /^(MemTotal|MemFree|MemAvailable|Cached|Buffers|Slab|SReclaimable|Shmem|SwapTotal|SwapFree):/ {sub(/:$/,"",$1); print "memory",$1,$2}
     END {if(t!="" && a!="") print "ram",t,a}' /proc/meminfo
df -k /overlay | awk 'NR==2 {print "disk",$2,$3}'
printf 'ipv6 %s\n' "$(uci -q get glipv6.globals.enabled || echo 0)"
printf 'ssid %s\n' "$(uci -q get wireless.wifi5g.ssid || echo -)"
wan=$(ip -4 route show default | awk 'NR==1 {for(i=1;i<NF;i++) if($i=="dev") print $(i+1)}')
ips=$(ip -o -4 addr show)
for name in wan lan; do
    dev=br-lan
    [ "$name" = wan ] && dev=$wan
    echo "$ips" | awk -v d="$dev" -v k="$name" '$2==d {split($4,a,"/"); v=a[1]} END {print k,(v?v:"-")}'
done
for dev in /sys/class/net/*; do
    n=${dev##*/}
    [ "$n" = lo ] && continue
    addr=$(echo "$ips" | awk -v d="$n" '$2==d {v=$4} END {print (v?v:"-")}')
    read -r state <"$dev/operstate" && read -r rx <"$dev/statistics/rx_bytes" && read -r tx <"$dev/statistics/tx_bytes" || continue
    if [ "$state" = unknown ] && [ "$(cat "$dev/carrier" 2>/dev/null)" = 1 ]; then state=up; fi
    echo link "$n" "$state" "$addr" "$rx" "$tx"
done
awk 'NF>=4 {print "lease",$3,$2,$4}' /tmp/dhcp.leases
ip -4 neigh show dev br-lan | awk '$2=="lladdr" {print "neigh",$1,$3,$NF}'
(
    [ -r /etc/config/gl-client ] || exit
    . /lib/functions.sh
    emit_client_alias() {
        local mac alias encoded
        config_get mac "$1" mac
        config_get alias "$1" alias
        [ -n "$mac" ] && [ -n "$alias" ] || return
        encoded=$(printf '%s' "$alias" | base64 | tr -d '\n')
        [ -n "$encoded" ] && printf 'alias %s %s\n' "$mac" "$encoded"
    }
    config_load gl-client && config_foreach emit_client_alias client
) 2>/dev/null
for r in ra0 rax0; do
    iwinfo "$r" info 2>/dev/null | awk -v r="$r" '/Channel: [0-9]+ \([0-9.]+ GHz/ {
        for(i=1;i<=NF;i++) if($i=="Channel:") {
            f=$(i+2); sub(/^\(/,"",f)
            w=$NF; sub(/^[A-Z]+/,"",w)
            print "radio",r,$(i+1),int(f*1000+0.5),(w~/^[0-9]+$/?w:"-")
            exit
        }
    }'
    if registrations=$(iwinfo "$r" assoclist 2>/dev/null); then
        printf '%s\n' "$registrations" | awk -v r="$r" 'length($1)==17 || $1=="RX:" || $1=="TX:" {print "station",r,$0}'
        printf 'topology_assoc_%s ok\n' "$r"
    fi
done
echo end
