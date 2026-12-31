# Save inactive GL profiles only. Never run gl_ipv6 here: the firmware rewrites
# several independent packages, reloads firewall and changes IPv6 forwarding.
ipv6_verify(){
    [ "$(uci -q get glconfig.general.mode)" = router ] &&
        [ "$(uci -q get glipv6.globals.enabled)" = 0 ] &&
        [ "$(cat /proc/sys/net/ipv6/conf/all/disable_ipv6)" = 1 ] &&
        routes=$(ip -6 route show default) && [ -z "$routes" ]
}
ipv6_guard(){
    ipv6_verify && [ "$(uci -q -c "$tx/new" get glipv6.globals.enabled)" = 0 ] || return 1
    awk -F"'" '
        /^delete glipv6\.(lan|wan|secondwan)\.dns$/ {next}
        NF!=3 || $3!="" || ++seen[$1]>1 {exit 1}
        $1=="set glipv6.lan.mode=" && $2~/^(native|relay|nat6|static)$/ {next}
        $1~/^set glipv6\.(wan|secondwan)\.addrmode=$/ && $2~/^(auto|static)$/ {next}
        $1~/^set glipv6\.(lan|wan|secondwan)\.dnsmode=$/ && $2~/^(auto|manual)$/ {next}
        $1~/^set glipv6\.(lan|wan|secondwan)\.(dns|ip6addr|ip6gw)=$/ && $2~/^[0-9a-f:#\/]+$/ {next}
        {exit 1}
        END{if(NR<1 || NR>5)exit 1}' "$tx/edit"
}
