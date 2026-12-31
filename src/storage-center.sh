#!/bin/sh
# This script sends only bounded storage metadata. Never read or execute a command from a volume.
export LC_ALL=C

field() {
    printf '%s' "$1" | tr -d '\000-\037\177' | cut -c1-160
}

usb_path() {
    case "$1" in */usb[0-9]*/*) return 0;; *) return 1;; esac
}

if [ "$1" = smart ]; then
    [ "$#" -eq 4 ] || exit 1
    case "$2$3" in ''|*[!a-zA-Z0-9_-]*) exit 1;; esac
    [ -b "/dev/$2" ] && [ "$(cat "/sys/class/block/$3/dev" 2>/dev/null)" = "$4" ] || exit 1
    parent=$(readlink -f "/sys/class/block/$3") || exit 1
    [ ! -f "/sys/class/block/$3/partition" ] || parent=${parent%/*}
    [ "${parent##*/}" = "$2" ] && usb_path "$parent" && command -v smartctl >/dev/null 2>&1 ||
        { echo FBX_SMART_UNKNOWN; exit 0; }
    health=$(smartctl -H -n standby "/dev/$2" 2>/dev/null)
    case "$health" in
        *'overall-health self-assessment test result: PASSED'*|*'SMART Health Status: OK'*) echo FBX_SMART_OK;;
        *'overall-health self-assessment test result: FAILED'*|*'SMART Health Status: FAILURE'*) echo FBX_SMART_WARN;;
        *) echo FBX_SMART_UNKNOWN;;
    esac
    exit 0
fi

[ "$#" -eq 0 ] || exit 1
[ -r /proc/self/mountinfo ] && [ -d /sys/class/block ] || exit 1
boot=$(cat /proc/sys/kernel/random/boot_id 2>/dev/null)
up=$(awk '{print $1;exit}' /proc/uptime 2>/dev/null)
printf 'FBX_STORAGE\t1\t%s\t%s\n' "$boot" "$up"
blocks=
if command -v block >/dev/null 2>&1; then
    blocks=$(block info 2>/dev/null)
fi

count=0
disks=
for item in /sys/class/block/*; do
    real=$(readlink -f "$item") || continue
    usb_path "$real" || continue
    count=$((count+1))
    [ "$count" -le 96 ] || exit 1
    name=${item##*/}
    mm=$(cat "$item/dev" 2>/dev/null) || exit 1
    disk=$real
    if [ -f "$item/partition" ]; then disk=${real%/*}; fi
    disks="$disks ${disk##*/}"
    usb=$disk
    while [ "$usb" != "/" ] && [ ! -f "$usb/idVendor" ]; do usb=${usb%/*}; [ -n "$usb" ] || usb=/; done
    manufacturer=$(head -c 160 "$usb/manufacturer" 2>/dev/null)
    model=$(head -c 160 "$usb/product" 2>/dev/null)
    serial=$(head -c 160 "$usb/serial" 2>/dev/null)
    if [ -z "$model" ]; then model=$(head -c 160 "$disk/device/model" 2>/dev/null); fi
    temp=
    for sensor in "$disk"/device/hwmon/hwmon*/temp1_input; do
        [ -r "$sensor" ] || continue
        temp=$(head -c 12 "$sensor" 2>/dev/null)
        break
    done
    info=$(printf '%s\n' "$blocks" | awk -v device="/dev/$name:" '$1==device{print;exit}')
    uuid=$(printf '%s\n' "$info" | sed -n 's/.* UUID="\([a-zA-Z0-9_-]*\)".*/\1/p')
    label=$(printf '%s\n' "$info" | sed -n 's/.* LABEL="\([^"]*\)".*/\1/p')
    filesystem=$(printf '%s\n' "$info" | sed -n 's/.* TYPE="\([a-zA-Z0-9_-]*\)".*/\1/p')
    blocks512=$(cat "$item/size" 2>/dev/null)
    printf 'D\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' \
        "$name" "${disk##*/}" "$mm" "$(field "$manufacturer")" "$(field "$model")" \
        "$(field "$serial")" "$uuid" "$(field "$label")" "$filesystem" "$blocks512" "$(field "$temp")"

    awk -v mm="$mm" '$3==mm {
        for(i=7;i<=NF;i++) if($i=="-") {print $1,$5,$6,$(i+1); break}
    }' /proc/self/mountinfo | head -n 97 | while read -r mount_id encoded options mount_fs; do
        mount=$(printf '%b' "$encoded")
        case "$options" in rw|rw,*) mode=rw;; ro|ro,*) mode=ro;; *) mode=unknown;; esac
        capacity=
        # A stacked mount may make df refer to another device.
        if [ "$(printf '%s' "$mount" | wc -c)" -le 160 ] &&
            awk -v mid="$mount_id" -v mm="$mm" -v point="$encoded" '
                $5==point { ++paths; if ($1==mid && $3==mm) ++matches }
                END { exit !(paths==1 && matches==1) }
            ' /proc/self/mountinfo; then
            capacity=$(df -k "$mount" 2>/dev/null | awk 'END{if($2~/^[0-9]+$/&&$3~/^[0-9]+$/&&$4~/^[0-9]+$/)print $2,$3,$4}')
        fi
        printf 'M\t%s\t%s\t%s\t%s\t%s\t%s\n' \
            "$mm" "$mount_id" "$(field "$encoded")" "$mount_fs" "$mode" "$capacity"

    done
done
# Report only the bounded tail of relevant kernel entries, identified by monotonic timestamp.
if journal=$(dmesg 2>/dev/null | tail -n 800) && [ -n "$journal" ]; then
    printf '%s\n' "$journal" | awk -v devices="$disks" '
        BEGIN {n=split(devices,b," ")}
        /^ *\[[ 0-9.]+\]/ {
            l=tolower($0)
            if (l!~/error|fail|corrupt|read-only|reset high-speed|reset superspeed/) next
            if(l!~/usb [0-9-]+:|usb-storage/) {
                for(i=1;i<=n;i++) if(b[i]!="" && l~("(^|[^a-z0-9_])" tolower(b[i]) "[0-9]*([^a-z0-9_]|$)")) break
                if(i>n) next
            }
            print
        }' | tail -n 35 | while read -r line; do printf 'J\t%s\n' "$(field "$line")"; done
else
    printf 'J\t-\n'
fi
echo FBX_STORAGE_END
