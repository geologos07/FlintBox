# Shared by the read-only preflight and the network transaction endpoints.
lan_files(){
    printf '%s\n' /etc/config/dhcp /etc/config/firewall \
        /etc/nftables.d/91-flintbox-clients.nft
}
lan_digests(){
    for path in $(lan_files); do
        hash=$(file_state "$path") || return 1
        printf '%s %s\n' "$hash" "$path"
    done
}
lan_local_address(){
    address_state=$(ip -4 -o addr show dev br-lan) || return 1
    printf '%s\n' "$address_state" | awk -v expected="$1/$2" '
        $3=="inet"{n++; if($4==expected)ok++}
        END{exit n!=1 || ok!=1}'
}
lan_peer(){
    set -- ${FLINTBOX_SSH_CONNECTION:-}
    [ "$#" -eq 4 ] && [ "$3" = "$lan_old" ] || return 1
    lan_client=$1
    client_route=$(ip -4 route get "$lan_client") || return 1
    printf '%s\n' "$client_route" | awk '
        {for(i=1;i<NF;i++){if($i=="dev" && $(i+1)=="br-lan") ok=1; if($i=="via") remote=1}}
        END{exit !ok || remote}'
}
lan_routes_clear(){
    lan_routes=$(ip -4 route show table all) || return 2
    printf '%s\n' "$lan_routes" | awk -v candidate="$lan_new/$lan_prefix" '
        function ip(s,  a,i,n){
            if(split(s,a,".")!=4) return -1
            for(i=1;i<=4;i++){if(a[i]!~/^[0-9]+$/ || a[i]>255)return -1; n=n*256+a[i]}
            return n
        }
        function overlap(p,q,  a,b,n,bits,size){
            split(p,a,"/"); split(q,b,"/");
            if(ip(a[1])<0 || ip(b[1])<0) return 2;
            n=a[2]==""?32:a[2]; bits=b[2]==""?32:b[2]
            if(n<0 || n>32 || bits<0 || bits>32) return 2;
            size=2^(32-(n<bits?n:bits)); return int(ip(a[1])/size)==int(ip(b[1])/size)
        }
        NF{
            pos=1
            if($1 ~ /^(broadcast|local|unreachable|blackhole|prohibit|throw|multicast|anycast)$/) pos=2
            if($pos=="default" || $pos=="0.0.0.0/0") next
            own=0
            for(i=pos+1;i<NF;i++) if($i=="dev" && $(i+1)=="br-lan") own=1
            if(!own && overlap($pos,candidate)) exit 1
        }'
}
lan_address_free(){
    [ "$lan_old" != "$lan_new" ] || return 0
    addresses=$(ip -4 -o addr show) || return 1
    printf '%s\n' "$addresses" | awk -v address="$lan_new" '
        $3=="inet"{split($4,a,"/"); if(a[1]==address)exit 1}' || return 1
    neighbors=$(ip -4 neigh show to "$lan_new" dev br-lan) || return 1
    case "$neighbors" in *' lladdr '*) return 1 ;; esac
    if [ -e /tmp/dhcp.leases ]; then
        safe_file /tmp/dhcp.leases &&
            awk -v address="$lan_new" '$3==address{exit 1}' /tmp/dhcp.leases || return 1
    fi
    command -v arping >/dev/null &&
        timeout -k 1 5 arping -D -q -c 2 -w 3 -I br-lan "$lan_new" >/dev/null 2>&1
}
lan_runtime_policy(){
    command -v nft >/dev/null &&
        timeout -k 1 5 nft -s list ruleset || return 1
    if command -v iptables >/dev/null; then
        timeout -k 1 5 iptables -w 2 -t mangle -S || return 1
    fi
}
lan_read(){
    supported || result PLATFORM
    lan_peer || result LAN_PEER
    lan_local_address "$lan_old" "$lan_old_prefix" || result LAN_PEER
    lan_routes_clear || result LAN_OVERLAP
    lan_address_free || result LAN_OCCUPIED
    if pidof AdGuardHome >/dev/null 2>&1; then result LAN_ADGUARD; fi
    lan_dns_safe || result LAN_DNS
    for package in dhcp firewall; do
        [ -z "$(uci -q changes "$package")" ] || result LAN_POLICY
    done
    lan_read_policy
}
lan_dns_safe(){
    command -v pidof >/dev/null && ! pidof AdGuardHome >/dev/null 2>&1 || return 1
    case "$(uci -q get 'dhcp.@dnsmasq[0].confdir' || :)" in
        ""|/tmp/dnsmasq.d) ;;
        *) return 1 ;;
    esac
    [ ! -e /etc/dnsmasq.conf ] || {
        safe_file /etc/dnsmasq.conf &&
            ! grep -Eq '^[[:space:]]*[^#[:space:]]' /etc/dnsmasq.conf
    }
}
lan_read_policy(){
    routing_baseline >/dev/null || result LAN_POLICY
    prior=$(lan_digests) || result LAN_POLICY
    live=$(lan_runtime_policy) || result LAN_POLICY
    [ "${#live}" -le 96000 ] || result LAN_POLICY
    printf 'client %s\n' "$lan_client"
    printf '%s\n' "$prior" | sed 's/^/digest /'
    for path in $(lan_files); do
        [ -e "$path" ] || continue
        label=
        case "$path" in
            /etc/config/dhcp) label=DHCP/DNS ;;
            /etc/config/firewall) label=Firewall/NAT ;;
            /etc/nftables.d/91-flintbox-clients.nft) label=QoS/списки-доступа ;;
        esac
        [ "$(wc -c < "$path")" -le 64000 ] || result LAN_POLICY
        output=$(base64 < "$path" | tr -d '\n') || result LAN_POLICY
        if [ -n "$output" ]; then printf 'policy %s %s\n' "$label" "$output"; fi
    done
    if [ -n "$live" ]; then
        output=$(printf '%s\n' "$live" | base64 | tr -d '\n') || result LAN_POLICY
        printf 'policy Firewall-live %s\n' "$output"
    fi
    [ "$(lan_digests)" = "$prior" ] || result LAN_POLICY
    result OK
}
lan_prepare(){
    [ "$package" = network ] && lan_peer &&
        lan_local_address "$lan_old" "$lan_old_prefix" &&
        [ "$(uci -q -c "$1/new" get network.lan.device)" = br-lan ] || result LAN_PEER
    proposed=$(uci -q -c "$1/new" get network.lan.ipaddr) || return 1
    case "$proposed" in
        "$lan_new/$lan_prefix") ;;
        "$lan_new") [ "$(uci -q -c "$1/new" get network.lan.netmask)" = "$lan_mask" ] || return 1 ;;
        *) return 1 ;;
    esac
    lan_dns_safe || result LAN_DNS
    routing_baseline >/dev/null && [ "$(lan_digests)" = "$lan_dependencies" ] || result LAN_POLICY
    lan_routes_clear || result LAN_OVERLAP
    lan_address_free || result LAN_OCCUPIED
    printf '%s %s\n' "$lan_new" "$lan_prefix" > "$1/lan" &&
        printf '%s\n' "$lan_dependencies" > "$1/lan-dependencies"
}
lan_dependencies_valid(){
    lan_dns_safe || return 1
    routing_baseline >/dev/null && [ "$(lan_digests)" = "$(cat "$1/lan-dependencies")" ] &&
        [ -z "$(uci -q changes dhcp)" ] && [ -z "$(uci -q changes firewall)" ] || return 1
    if [ "$(cat "$1/state")" = PENDING ]; then
        read -r new prefix < "$1/lan" && lan_local_address "$new" "$prefix" || return 1
    fi
}
lan_confirm(){
    read -r new prefix < "$1/lan" || result LAN_CONFIRM
    set -- ${FLINTBOX_SSH_CONNECTION:-}
    [ "$#" -eq 4 ] && [ "$3" = "$new" ] &&
        lan_local_address "$new" "$prefix" || result LAN_CONFIRM
}
