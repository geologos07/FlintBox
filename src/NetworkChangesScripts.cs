// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;

internal static class NetworkChangesScripts
{
    internal const string Common = """
        set -eu
        export LC_ALL=C
        umask 077
        area=/tmp/flintbox-network
        active=$area/active
        # Standard device flow has its own admission. The portable adapter adds
        # operation-specific checks without widening this device predicate.
        ow_portable=no
        ow_guard(){ return 0; }
        ow_verify(){ return 0; }
        supported(){
            [ "$(id -u)" = 0 ] &&
            [ "$(cat /tmp/sysinfo/board_name)" = glinet,gl-mt6000 ] &&
            [ "$(cat /etc/glversion)" = 4.11.5 ]
        }
        digest(){ sha256sum < "$1" | cut -d ' ' -f1; }
        safe_file(){ [ -f "$1" ] && [ ! -L "$1" ]; }
        source_path(){
            case "$1" in
                flintbox-client-rules) printf '%s\n' /etc/nftables.d/91-flintbox-clients.nft ;;
                flintbox-wifi-schedule) printf '%s\n' /etc/crontabs/root ;;
                *) printf '/etc/config/%s\n' "$1" ;;
            esac
        }
        absent=0000000000000000000000000000000000000000000000000000000000000000
        file_state(){
            local file="$1"
            if safe_file "$file"; then digest "$file"
            elif [ ! -e "$file" ] && [ ! -L "$file" ]; then printf '%s\n' "$absent"
            else return 1
            fi
        }
        ports_disconnected(){
            local old new port
            old=$(uci -q get network.wan.device || :)
            new=$(uci -q -c "$tx/new" get network.wan.device || :)
            [ "$old" != "$new" ] || return 0
            for port in "$old" "$new"; do
                case "$port" in wan|eth1|lan[1-5]) ;; *) return 1 ;; esac
                [ "$(cat "/sys/class/net/$port/carrier" 2>/dev/null)" = 0 ] || return 1
            done
        }
        time_guard(){
            [ "$(uci -q get gl_timer.reboot.enable)" = 0 ] || return 1
            case "$package" in
                system) [ -x /etc/init.d/system ] && [ ! -e /tmp/localtime ] && [ ! -L /tmp/localtime ] &&
                    [ ! -f "/usr/share/zoneinfo/$(uci -q get 'system.@system[0].zonename')" ] &&
                    [ ! -f "/usr/share/zoneinfo/$(uci -q -c "$tx/new" get 'system.@system[0].zonename')" ] ;;
                chrony) [ -x /etc/init.d/chronyd ] && pidof chronyd >/dev/null ;;
            esac
        }
        kmwan_guard(){
            # The stock restart also commits network and rewrites routes. Only change the
            # base mode with one active uplink. Weights take effect on the next hotplug.
            [ -r /lib/functions/kmwan.sh ] && [ -w /proc/gl-kmwan/config ] &&
            [ "$(uci -q get glconfig.general.mode)" = router ] &&
            [ "$(uci -q get glipv6.globals.enabled)" = 0 ] &&
            [ "$(uci -q get kmwan.global.inited)" = 1 ] &&
            [ "$(uci -q get kmwan.global.enable)" = 1 ] &&
            [ -z "$(uci -q changes network)" ] &&
            awk -F: '$1 !~ /^(wan|wwan|secondwan|tethering)$/ || $2 !~ /^(online|offline)$/ {bad=1}
                $2=="online"{n++} END{exit bad || n!=1}' /proc/gl-kmwan/config &&
            routes=$(ip -4 route show default) && [ -n "$routes" ] &&
            ! printf '%s\n' "$routes" | grep -qw nexthop
        }
        mount_id(){
            awk -v file="$src" '$5==file {id=$1; n++} END{if(n>1)exit 1; if(n)print id}' /proc/self/mountinfo
        }
        private_area(){
            if [ ! -e "$area" ]; then mkdir "$area" || return 1; fi
            [ -d "$area" ] && [ ! -L "$area" ] &&
                ls -ldn "$area" | awk 'NR==1 && $1=="drwx------" && $3==0{ok=1} END{exit !ok}'
        }

        maintenance_idle(){
            local path
            for path in /etc/.flintbox-maintenance /etc/flint-*/guard-pending; do
                [ ! -e "$path" ] && [ ! -L "$path" ] || return 1
            done
        }
        mangle_rules(){
            local tool rules
            for tool in iptables ip6tables; do
                if command -v "$tool" >/dev/null; then
                    rules=$(timeout -k 1 4 "$tool" -w 2 -t mangle -S) || return 1
                    [ "${#rules}" -le 64000 ] || return 1
                    printf '%s\n' "$rules"
                fi
            done
        }
        routing_baseline(){
            local ipv4 ipv6 mangle tables
            ipv4=$(ip -4 rule show) && ipv6=$(ip -6 rule show) && mangle=$(mangle_rules) &&
                tables=$(timeout -k 1 4 nft list tables) || return 1
            printf '%s\n' "$ipv4" "$ipv6" | awk '
                NF && $0 !~ /^(0:[[:space:]]+from all lookup local|32766:[[:space:]]+from all lookup main|32767:[[:space:]]+from all lookup default)[[:space:]]*$/ {exit 1}
                END{if(NR < 4)exit 1}' || return 1
            printf '%s\n' "$mangle" | awk 'NF && ($1!="-P" || $3!="ACCEPT" || NF!=3){exit 1}' || return 1
            printf '%s\n' "$tables" | awk '
                $0=="table inet fw4" {fw4++; next}
                NF && !($1=="table" && $2=="inet" && $3~/^flintbox_family_[0-9a-f]+$/ && length($3)==28 && NF==3){exit 1}
                END{if(fw4!=1)exit 1}' || return 1
            printf '%s\n' "$ipv4" "$ipv6" "$mangle" "$tables"
        }
        result(){ printf 'FBX_NET %s\n' "$1"; exit 0; }
        """;

    internal const string Read = """
        supported || result PLATFORM
        src=$(source_path "$package")
        safe_file "$src" || result UNSUPPORTED
        command -v uci >/dev/null || result UNSUPPORTED
        [ "$(wc -c < "$src")" -le 524288 ] || result UNSUPPORTED
        [ -z "$(uci -q changes "$package")" ] || result CONFLICT
        prior=$(digest "$src")
        records=$(uci -q show "$package") || result UNSUPPORTED
        [ "$prior" = "$(digest "$src")" ] || result CONFLICT
        printf 'digest %s\n' "$prior"
        printf '%s\n' "$records" | awk -v package="$package" '
            index($0,package ".")==1 {
                key=substr($0,length(package)+2)
                sub(/=.*/,"",key)
                n=split(key,part,".")
                if (n==1 || part[2] ~ /^(mac|macaddr|alias|class|type|device_type|name|ip|host|interface|start|limit|leasetime|ignore|server|noresolv|domainneeded|localuse|network|mode|ssid|encryption|disabled|channel|band|htmode|country|device|ports|proto|ipaddr|netmask|gateway|netmask6|target|metric|mtu|peerdns|dns|dest|src|src_ip|dest_ip|src_mac|src_dport|dest_port|family|enabled|use_policy|members|initial_state|weight|rebind_protection|rebind_localhost|local_ttl|hidden|isolate|txpower|ieee80211w|duid|hostid|instance|tag|match_tag|dhcp_option|dynamicdhcp|ifname|enable|turnon_hour|turnon_min|turnoff_hour|turnoff_min|week|hour|min|func|guest|zonename|timezone|auto_timezone|hostname|iburst|nts|addr_type|inited|track_mode|sensitivity|addrmode|dnsmode|ip6assign|vlan_id|ip6hint|ipv6|redirect_https|security_rule|max_login_fail|login_fail_wait|session_timeout|level|reqaddress|reqprefix|auto|ip6addr|ip6gw)$/)
                    print
            }'
        result OK
        """;

    internal const string RawRead = """
        supported || result PLATFORM
        src=$(source_path "$package")
        prior=$(file_state "$src") || result UNSUPPORTED
        printf 'digest %s\ndata ' "$prior"
        if [ "$prior" != "$absent" ]; then
            [ "$(wc -c < "$src")" -le 524288 ] || result UNSUPPORTED
            if [ "$package" = flintbox-wifi-schedule ]; then
                awk '/ # flintbox-wifi-(up|down) [a-zA-Z0-9_]+$/{print}' "$src" | base64 | tr -d '\n'
            else
                base64 < "$src" | tr -d '\n'
            fi
        fi
        [ "$prior" = "$(file_state "$src")" ] || result STALE
        printf '\n'
        result OK
        """;

    internal const string Prepare = """
        supported || result PLATFORM
        for tool in base64 cp cmp cut mkdir mv rm rmdir sha256sum sleep timeout uci; do
            command -v "$tool" >/dev/null || result UNSUPPORTED
        done
        src=$(source_path "$package")
        actual=$(file_state "$src") || result UNSUPPORTED
        if [ "$actual" != "$absent" ]; then [ "$(wc -c < "$src")" -le 524288 ] || result UNSUPPORTED; fi
        private_area || result CONFLICT
        # Serialize admission with other configuration writers.
        command -v flock >/dev/null && [ -d /etc/config ] && [ ! -L /etc/config ] || result UNSUPPORTED
        exec 9</etc/config
        flock -n 9 || result BUSY
        maintenance_idle || result CONFLICT
        mkdir "$active" 2>/dev/null || result BUSY
        detached=no
        tx=$area/$ticket
        created=no
        cleanup(){
            if [ "$detached" != yes ]; then
                [ "$created" != yes ] || rm -rf "$tx"
                rmdir "$active" 2>/dev/null || :
            fi
        }
        trap cleanup EXIT
        trap 'exit 1' HUP INT TERM
        exec 9<&-
        mkdir "$tx" || result BUSY
        created=yes
        ow_guard || result CONFLICT
        mkdir "$tx/new" "$tx/delta"
        [ "$expected" = "$(file_state "$src")" ] || result STALE
        if [ "$expected" != "$absent" ]; then
            cp -p "$src" "$tx/previous"
            [ "$expected" = "$(digest "$tx/previous")" ] || result STALE
        fi
        printf '%s' "$payload" | base64 -d > "$tx/edit"
        dest="$tx/new/$package"
        if [ "$package" = oui-httpd ]; then local_access_batch "$tx/edit" || result INVALID; fi
        case "$package" in
            flintbox-client-rules)
                [ -d /etc/nftables.d ] && [ ! -L /etc/nftables.d ] && command -v nft >/dev/null || result UNSUPPORTED
                for option in flow_offloading flow_offloading_hw; do
                    case "$(uci -q get "firewall.@defaults[0].$option" || :)" in
                        ""|0|false|off|no) ;;
                        *) result CONFLICT ;;
                    esac
                done
                ipv6_routes=$(ip -6 route show default 2>/dev/null) || result UNSUPPORTED
                [ -z "$ipv6_routes" ] || result CONFLICT
                cp -p "$tx/edit" "$dest"
                ;;
            flintbox-wifi-schedule)
                [ -f "$tx/previous" ] || result UNSUPPORTED
                read -r radio < "$tx/edit" || result INVALID
                case "$radio" in ""|*[!a-zA-Z0-9_]*) result INVALID ;; esac
                [ "$(uci -q get "wireless.$radio")" = wifi-device ] || result UNSUPPORTED
                tail -n +2 "$tx/edit" | awk -v radio="$radio" '
                    NF!=11 || $1!~/^[0-9]+$/ || $1>59 || $2!~/^[0-9]+$/ || $2>23 ||
                    $3!="*" || $4!="*" || $5!="*" || $6!="/sbin/wifi" ||
                    ($7!="up" && $7!="down") || $8!=radio || $9!="#" ||
                    $10!="flintbox-wifi-" $7 || $11!=radio || ++seen[$7]>1 {exit 1}
                    END{if(NR!=0 && NR!=2)exit 1}' || result INVALID
                cp -p "$tx/previous" "$dest"
                awk -v radio="$radio" 'NF<3 || $(NF-2)!="#" || $(NF-1)!~/^flintbox-wifi-(down|up)$/ || $NF!=radio' "$tx/previous" > "$dest"
                tail -n +2 "$tx/edit" >> "$dest"
                ;;
            *)
                [ -f "$tx/previous" ] && [ -z "$(uci -q changes "$package")" ] || result CONFLICT
                command -v mount >/dev/null && command -v umount >/dev/null &&
                    existing=$(mount_id) && [ -z "$existing" ] || result UNSUPPORTED
                cp -p "$src" "$dest"
                uci -q -c "$tx/new" -t "$tx/delta" batch < "$tx/edit" > /dev/null 2>&1 || result INVALID
                uci -q -c "$tx/new" -t "$tx/delta" commit "$package" || result INVALID
                ;;
        esac
        safe_file "$dest" || result INVALID
        cmp -s "$dest" "$tx/previous" && result SAME
        if [ -n "${lan_old:-}" ]; then lan_prepare "$tx" || result CONFLICT; fi
        case "$package" in
            gl-client) ;;
            dhcp) [ -x /etc/init.d/dnsmasq ] || result UNSUPPORTED ;;
            firewall|flintbox-client-rules) command -v fw4 >/dev/null && [ -x /etc/init.d/firewall ] || result UNSUPPORTED ;;
            network) [ -x /etc/init.d/network ] || result UNSUPPORTED
                ports_disconnected || result PORT_CONNECTED ;;
            wireless) command -v wifi >/dev/null || result UNSUPPORTED ;;
            flintbox-wifi-schedule) [ -x /etc/init.d/cron ] && [ -x /sbin/wifi ] || result UNSUPPORTED ;;
            system|chrony) time_guard || result TIME_UNSUPPORTED ;;
            oui-httpd) local_access_guard || result UNSUPPORTED ;;
            glipv6) ipv6_guard || result UNSUPPORTED ;;
            kmwan) uplink_guard || result UNSUPPORTED ;;
            gl_timer) reason=$(timer_guard "$dest" "$src") || result "${reason:-TIMER_CONFLICT}" ;;
            mwan3) result UNSUPPORTED ;;
            *) result UNSUPPORTED ;;
        esac
        printf '%s' "$worker" | base64 -d > "$tx/worker"
        sh -n "$tx/worker" || result INVALID
        detached=yes
        (trap '' HUP; exec sh "$tx/worker" "$tx" "$package" "$expected") >/dev/null 2>&1 </dev/null &
        result STARTED
        """;

    internal const string Worker = """
        set -eu
        export LC_ALL=C
        umask 077
        tx=$1
        package=$2
        expected=$3
        area=/tmp/flintbox-network
        active=$area/active
        src=$(source_path "$package")
        transient=${src%/*}/.flintbox-$(basename "$tx")-$package
        installed=no
        binding=
        detach_candidate(){
            [ -n "$binding" ] && [ "$(mount_id)" = "$binding" ] || return 1
            if [ "$(file_state "$src")" != "$changed" ]; then
                [ "$1" = rollback ] && [ "$ow_portable" = yes ] || return 1
                # Preserve a concurrent edit to our own trial file for inspection.
                cp -p "$src" "$tx/divergent" || return 1
            fi
            umount "$src" || return 1
            binding=
            [ "$(file_state "$src")" = "$expected" ]
        }
        digest(){ sha256sum < "$1" | cut -d ' ' -f1; }
        state(){ printf '%s\n' "$1" > "$tx/state-next" && mv -f "$tx/state-next" "$tx/state"; }
        reload(){
            case "$package" in
                gl-client) return 0 ;;
                firewall|flintbox-client-rules) timeout -k 2 15 fw4 check >/dev/null 2>&1 &&
                    timeout -k 2 15 /etc/init.d/firewall reload || return 1
                    if [ "$package" = flintbox-client-rules ] && [ -e "$src" ]; then
                        nft list chain inet fw4 flintbox_client_ingress >/dev/null &&
                        nft list chain inet fw4 flintbox_client_egress >/dev/null
                    fi ;;
                flintbox-wifi-schedule) timeout -k 2 15 /etc/init.d/cron restart ;;
                dhcp) timeout -k 2 15 /etc/init.d/dnsmasq reload ;;
                network) timeout -k 2 15 /etc/init.d/network reload ;;
                wireless) timeout -k 2 15 wifi reload ;;
                system) timeout -k 2 15 /etc/init.d/system reload &&
                    [ "$(cat /tmp/TZ)" = "$(uci -q get 'system.@system[0].timezone')" ] ;;
                chrony) timeout -k 2 15 /etc/init.d/chronyd restart || return 1
                    for try in 1 2 3 4; do sleep 1; pidof chronyd >/dev/null && return 0; done; return 1 ;;
                oui-httpd) local_access_reload ;;
                glipv6) ipv6_verify ;;
                kmwan) uplink_reload ;;
                gl_timer) timeout -k 2 15 /etc/init.d/gl_timer restart || return 1
                    for try in 1 2 3 4; do timer_verify "$src" "$timer_other" && return 0; sleep 1; done; return 1 ;;
            esac
        }

        routing_guards(){
            if [ "$ow_portable" = yes ]; then ow_routes; return $?; fi
            local mangle ruleset
            case "$package" in
                dhcp)
                    routing_baseline || return 1 ;;
                network|firewall|wireless|flintbox-client-rules|kmwan)
                    mangle=$(mangle_rules) &&
                        ruleset=$(timeout -k 1 4 nft -s list ruleset) &&
                        [ "${#ruleset}" -le 524288 ] || return 1
                    printf '%s\n' "$mangle"
                    # Preserve tables outside fw4, which the standard firewall reload owns.
                    printf '%s\n' "$ruleset" | awk '
                        /^table / {external=($2!="inet" || $3!="fw4")}
                        external {print}
                        /^}/ {external=0}'
                    ;;
            esac
        }
        guards_current(){
            local current
            current=$(routing_guards) && [ "$current" = "$guards" ]
        }
        finish(){
            trap - EXIT
            trap '' HUP INT TERM
            if [ "$installed" = yes ] && [ ! -f "$tx/confirmed" ]; then
                if [ -n "$binding" ]; then
                    detach_candidate rollback || { state ROLLBACK_FAILED; return 1; }
                fi
                current=$(file_state "$src" || :)
                if [ "$current" = "$expected" ]; then
                    if reload && guards_current; then state ROLLED_BACK; else state ROLLBACK_FAILED; fi
                elif [ "$current" = "$changed" ]; then
                    if [ "$expected" = "$absent" ]; then
                        rm -f "$src" || { state ROLLBACK_FAILED; return 1; }
                    else
                        cp -p "$tx/previous" "$transient" && mv -f "$transient" "$src" ||
                            { state ROLLBACK_FAILED; return 1; }
                    fi
                    if [ "$(file_state "$src")" = "$expected" ] && reload &&
                        guards_current; then state ROLLED_BACK
                    else state ROLLBACK_FAILED; fi
                else
                    state ROLLBACK_FAILED
                fi
            fi
            rm -f "$transient"
            if [ "$(cat "$tx/state")" != ROLLBACK_FAILED ]; then
                rm -rf "$tx/new" "$tx/delta" "$tx/decision"
                rm -f "$tx/lan" "$tx/lan-dependencies" "$tx/edit" "$tx/worker" "$tx/previous" "$tx/commit" "$tx/confirmed" "$tx/cancel" "$tx/deadline"
                rmdir "$active"
            fi
        }
        trap finish EXIT
        trap 'exit 1' INT TERM
        trap '' HUP
        state STARTED
        changed=$(digest "$tx/new/$package")
        ow_guard || { state CONFLICT; exit 0; }
        guards=$(routing_guards) || { state ROUTING_GUARD; exit 0; }
        maintenance_idle || { state CONFLICT; exit 0; }
        case "$package" in
            flintbox-*) ;;
            *) [ -z "$(uci -q changes "$package")" ] || { state STALE; exit 0; } ;;
        esac
        [ "$(file_state "$src")" = "$expected" ] || { state STALE; exit 0; }
        case "$package" in
            network) ports_disconnected || { state PORT_CONNECTED; exit 0; } ;;
            oui-httpd) local_access_guard || { state STALE; exit 0; } ;;
            glipv6) ipv6_guard || { state STALE; exit 0; } ;;
            kmwan) uplink_guard || { state STALE; exit 0; } ;;
            system|chrony) time_guard || { state STALE; exit 0; } ;;
        esac
        if [ "$package" = gl_timer ]; then
            timer_other=$(timer_other_state) || { state TIMER_CONFLICT; exit 0; }
            reason=$(timer_guard "$tx/new/$package" "$src") || { state "${reason:-TIMER_CONFLICT}"; exit 0; }
            [ "$(file_state "$src")" = "$expected" ] || { state STALE; exit 0; }
        fi
        case "$package" in
            flintbox-*)
                cp -p "$tx/new/$package" "$transient" || { state INVALID; exit 0; }
                installed=yes
                mv -f "$transient" "$src" || { state INVALID; exit 0; } ;;
            *)
                # UCI reads the temporary candidate through the normal pathname.
                # A power loss drops the mount, leaving the persistent file unchanged.
                existing=$(mount_id) && [ -z "$existing" ] &&
                    [ "$(file_state "$src")" = "$expected" ] || { state STALE; exit 0; }
                if [ -f "$tx/lan" ]; then lan_dependencies_valid "$tx" || { state STALE; exit 0; }; fi
                mount -o bind "$tx/new/$package" "$src" || { state INVALID; exit 0; }
                installed=yes
                binding=$(mount_id) && [ -n "$binding" ] || { binding=unknown; exit 1; }
                [ "$(file_state "$src")" = "$changed" ] || exit 1 ;;
        esac
        reload || exit 1
        maintenance_idle && guards_current || exit 1
        [ "$(digest "$src")" = "$changed" ] || exit 1
        ow_verify || exit 1
        now(){ cut -d . -f1 /proc/uptime; }
        expires=$(( $(now) + 60 ))
        if [ "$ow_portable" = yes ]; then echo "$expires" > "$tx/deadline"; fi
        state PENDING
        while [ "$(now)" -lt "$expires" ]; do
            [ ! -f "$tx/cancel" ] || exit 0
            if [ -f "$tx/commit" ] && [ "$(digest "$src")" = "$changed" ]; then
                ow_verify && [ "$(now)" -lt "$expires" ] || exit 1
                case "$package" in
                    gl_timer) timer_verify "$src" "$timer_other" && timer_reboot_far || exit 1 ;;
                    oui-httpd) local_access_verify || exit 1 ;;
                    glipv6) ipv6_verify || exit 1 ;;
                    kmwan) uplink_verify || exit 1 ;;
                esac
                maintenance_idle && guards_current && [ "$(file_state "$src")" = "$changed" ] || exit 1
                if [ -n "$binding" ]; then
                    if [ -f "$tx/lan" ]; then lan_dependencies_valid "$tx" || exit 1; fi
                    [ -z "$(uci -q changes "$package")" ] || exit 1
                    cp -p "$tx/new/$package" "$transient" && [ "$(digest "$transient")" = "$changed" ] || exit 1
                    detach_candidate confirm || exit 1
                    [ "$(file_state "$src")" = "$expected" ] && mv -f "$transient" "$src" &&
                        [ "$(file_state "$src")" = "$changed" ] || exit 1
                fi
                : > "$tx/confirmed"
                state CONFIRMED
                exit 0
            fi
            sleep 1
        done
        """;

    internal const string Finish = """
        private_area || result UNKNOWN
        tx="$area/$ticket"
        [ -d "$tx" ] && [ ! -L "$tx" ] || result UNKNOWN
        state=$(cat "$tx/state" 2>/dev/null || :)
        case "$state" in
            PENDING)
                if [ "$operation" = remaining ]; then
                    expires=$(cat "$tx/deadline") || result UNKNOWN
                    case "$expires" in ''|*[!0-9]*) result UNKNOWN ;; esac
                    left=$((expires - $(cut -d . -f1 /proc/uptime)))
                    [ "$left" -gt 0 ] && [ "$left" -le 60 ] || result UNKNOWN
                    result "LEFT_$left"
                fi
                if [ "$operation" = cancel ]; then
                    [ ! -f "$tx/commit" ] || result CONFLICT
                    mkdir "$tx/decision" 2>/dev/null || result CONFLICT
                    : > "$tx/cancel"
                    result PENDING
                fi
                if [ "$operation" = confirm ]; then
                    [ ! -f "$tx/cancel" ] || result CONFLICT
                    if [ -f "$tx/lan" ]; then lan_confirm "$tx" || result CONFLICT; fi
                    mkdir "$tx/decision" 2>/dev/null || result CONFLICT
                    : > "$tx/commit"
                    n=0
                    while [ "$n" -lt 4 ] && [ "$(cat "$tx/state")" = PENDING ]; do
                        sleep 1
                        n=$((n+1))
                    done
                    result "$(cat "$tx/state")"
                fi
                result PENDING ;;
            STALE|CONFLICT|ROUTING_GUARD|STARTED|CONFIRMED|ROLLED_BACK|ROLLBACK_FAILED|INVALID|PORT_CONNECTED|TIMER_NEAR|TIMER_CONFLICT|TIMER_UNSUPPORTED) result "$state" ;;
            *) result STARTED ;;
        esac
        """;
}
