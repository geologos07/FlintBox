# Run once in each new monitor SSH shell. No state persists on the device.
(
    export LC_ALL=C
    echo "fb_uid $(id -u 2>/dev/null)"
    echo "fb_board_id $(cat /tmp/sysinfo/board_name 2>/dev/null)"
    for tool in uci ubus jsonfilter ethtool tc logread dmesg; do
        if command -v "$tool" >/dev/null 2>&1; then echo "fb_tool_$tool yes"; fi
    done
    if uci -q show network.lan >/dev/null 2>&1; then echo 'fb_uci_read yes'; fi
    if command -v ubus >/dev/null 2>&1; then
        board=$(ubus -t 1 call system board 2>/dev/null) &&
            printf 'fb_board %s\n' "$(printf '%s' "$board" | tr '\r\n' ' ')"
        ubus -t 1 list 2>/dev/null | awk '/^gl-(clients|dpi|mesh|session)$/ {printf "%s ",$1}' |
            awk 'NF {print "fb_gl",$0}'
    fi
    if command -v jsonfilter >/dev/null 2>&1; then
        if ubus -t 1 -v list gl-clients | grep -q '"status":{}' ||
           ubus -t 1 -v list gl-mesh | grep -q '"status":{}' ||
           ubus -t 1 -v list gl-dpi | grep -q '"get_dpi_status":{}'; then
            echo 'fb_vendor yes'
        fi
    fi
    echo 'fb_discovery 1'
) 2>/dev/null
