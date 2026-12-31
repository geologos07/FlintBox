# Priority updates are persisted in kmwan only. The stock boot script applies
# metrics to network. Avoid invoking restart/gen_weight_route which commit other packages.
uplink_priorities(){
    grep -Eq '^set kmwan\.[^.]+\.metric=' "$tx/edit"
}
uplink_verify(){
    [ "$(uci -q get glconfig.general.mode)" = router ] &&
        [ "$(uci -q get glipv6.globals.enabled)" = 0 ] &&
        [ "$(uci -q get kmwan.global.inited)" = 1 ] &&
        [ "$(uci -q get kmwan.global.enable)" = 1 ] || return 1
    if uplink_priorities; then
        [ "$(uci -q get kmwan.global.mode)" = failover ] &&
            [ -x /etc/rc.d/S21kmwan ] && [ -z "$(uci -q changes network)" ]
    else
        kmwan_guard
    fi
}
uplink_guard(){
    uplink_verify || return 1
    if uplink_priorities; then
        awk -F"'" 'NF!=3 || $3!="" || $1!~/^set kmwan\.(wan|wwan|secondwan|tethering)\.metric=$/ ||
            $2!~/^[1-9][0-9]*$/ || $2+0>65535 || ++seen[$1]>1 || ++used[$2]>1 {exit 1}
            END{if(NR<2 || NR>4)exit 1}' "$tx/edit" || return 1
        for link in wan secondwan wwan tethering; do
            if grep -Fq "set kmwan.$link.metric=" "$tx/edit"; then
                [ "$(uci -q get "kmwan.$link.disabled")" = 0 ] &&
                    [ "$(uci -q get "kmwan.$link.addr_type")" = 4 ] &&
                    [ "$(uci -q get "kmwan.$link.interface")" = "$link" ] || return 1
            fi
        done
        # The set of enabled members and the set of metric values must both be unchanged.
        old_list=$(uci -q show kmwan) && new_list=$(uci -q -c "$tx/new" show kmwan) || return 1
        old_values=$(printf '%s\n' "$old_list" | awk -F= '/\.metric=/{print $2}' | sort)
        new_values=$(printf '%s\n' "$new_list" | awk -F= '/\.metric=/{print $2}' | sort)
        [ -n "$old_values" ] && [ "$old_values" = "$new_values" ]
    else
        awk -F"'" 'NF!=3 || $3!="" || ++seen[$1]>1 {exit 1}
            $1=="set kmwan.global.mode=" && $2~/^(balance|failover)$/ {mode++;next}
            $1~/^set kmwan\.(wan|wwan|secondwan|tethering)\.weight=$/ && $2~/^([1-9]|10)$/ {next}
            {exit 1} END{if(mode!=1)exit 1}' "$tx/edit"
    fi
}
uplink_reload(){
    if uplink_priorities; then uplink_verify; return; fi
    timeout -k 2 10 sh -c '. /lib/functions/kmwan.sh && netcell_set_base_config' && kmwan_guard
}
