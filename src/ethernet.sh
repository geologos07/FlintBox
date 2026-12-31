#!/bin/sh
PATH=/usr/sbin:/usr/bin:/sbin:/bin
export LC_ALL=C PATH
exec 2>/dev/null

valid_name() {
    case "$1" in ''|.|..|-*|*[!A-Za-z0-9._+-]*) return 1;; esac
    [ "${#1}" -le 15 ]
}

port=$1
[ "$#" -eq 1 ] && valid_name "$port" || exit 2
net=/sys/class/net
path=$net/$port
[ -d "$path" ] || exit 3

read_value() {
    [ -r "$1" ] && IFS= read -r value < "$1" && printf '%s\n' "$value"
}

read_number() {
    value=$(read_value "$1")
    case "$value" in ''|*[!0-9]*) return 1;; esac
    printf '%s\n' "$value"
}

describe() (
    role=$1
    name=$2
    dir=$net/$name
    index=$(read_number "$dir/ifindex") || return
    printf 'iface %s %s %s\n' "$role" "$name" "$index"
    for field in operstate carrier speed duplex; do
        value=$(read_value "$dir/$field") || continue
        case "$value" in ''|*[!A-Za-z0-9_-]*) continue;; esac
        printf 'link %s %s %s\n' "$role" "$field" "$value"
    done
    found=no
    for file in "$dir"/statistics/* "$dir"/carrier_changes "$dir"/carrier_up_count "$dir"/carrier_down_count; do
        [ -r "$file" ] && IFS= read -r value < "$file" || continue
        case "$value" in ''|*[!0-9]*) continue;; esac
        printf 'counter %s linux %s %s\n' "$role" "${file##*/}" "$value"
        found=yes
    done
    if [ "$found" = yes ]; then printf 'source %s linux available\n' "$role"
    else printf 'source %s linux unavailable\n' "$role"; fi

    queues=
    if command -v timeout >/dev/null && command -v tc >/dev/null; then
        queues=$(timeout 2 tc -s qdisc show dev "$name") || queues=
    fi
    if [ -n "$queues" ]; then
        printf '%s\n' "$queues" | awk -v role="$role" '
            /^qdisc / {
                key=""
                if ($4=="root") relation="root"
                else if ($4=="parent" && $5~/^[A-Fa-f0-9:]+$/) relation=$5
                else next
                if ($2~/^[A-Za-z0-9_-]+$/ && $3~/^[A-Fa-f0-9:]+$/)
                    key=$2 ":" $3 ":" relation
            }
            /Sent .*\(dropped [0-9]+, overlimits [0-9]+ requeues [0-9]+\)/ && key!="" {
                values=$0
                sub(/^.*\(dropped /,"",values)
                sub(/\).*$/,"",values)
                split(values,n,/[, ]+/)
                printf "counter %s queue %s:dropped %s\n",role,key,n[1]
                printf "counter %s queue %s:overlimits %s\n",role,key,n[3]
                printf "counter %s queue %s:requeues %s\n",role,key,n[5]
                found=1
            }
            END {print "source",role,"queue",(found ? "available" : "unavailable")}'
    else
        printf 'source %s queue unavailable\n' "$role"
    fi
)

index=$(read_number "$path/ifindex") || exit 3
boot=$(read_value /proc/sys/kernel/random/boot_id)
printf 'ethernet %s\n' "$port"
[ -z "$boot" ] || printf 'boot %s\n' "$boot"


parent=
set -- "$path"/lower_*
if [ "$#" -eq 1 ] && [ -L "$1" ]; then
    name=${1##*/lower_}
    valid_name "$name" && parent=$name
fi
link=$(read_number "$path/iflink")
if [ -z "$parent" ] && [ -n "$link" ] && [ "$index" != "$link" ]; then
    for candidate in "$net"/*; do
        [ "$(read_number "$candidate/ifindex")" = "$link" ] || continue
        name=${candidate##*/}
        valid_name "$name" && parent=$name
        break
    done
fi

bridge=
for candidate in "$path/brport/bridge" "$path/master"; do
    [ -d "$candidate/bridge" ] || continue
    resolved=$(readlink "$candidate") || continue
    name=${resolved##*/}
    valid_name "$name" && bridge=$name
    break
done

date '+epoch %s'
awk 'NR==1 && $1~/^[0-9]+([.][0-9]+)?$/ {print "uptime",$1}' /proc/uptime
describe port "$port"
[ -z "$parent" ] || [ "$parent" = "$bridge" ] || describe parent "$parent"
[ -z "$bridge" ] || describe bridge "$bridge"

driver=
if command -v timeout >/dev/null && command -v ethtool >/dev/null; then
    driver=$(timeout 2 ethtool -S "$port") || driver=
fi
if [ -n "$driver" ]; then
    printf '%s\n' "$driver" | awk '
        NF==2 && $1~/^[A-Za-z0-9_.:+-]+:$/ && $2~/^[0-9]+$/ {
            sub(/:$/,"",$1)
            print "counter port driver",$1,$2
            found=1
        }
        END {print "source port driver",(found ? "available" : "unavailable")}'
else
    printf 'source port driver unavailable\n'
fi

[ "$(read_number "$path/ifindex")" = "$index" ] || exit 3
printf 'ethernet-end\n'
