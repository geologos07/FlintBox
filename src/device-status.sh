# Query only IPv4 addresses. Do not copy routes, DNS, interface parameters or credentials.
if command -v ubus >/dev/null 2>&1 && command -v jsonfilter >/dev/null 2>&1; then
    for fb_net in lan wan; do
        fb_v4=$(ubus -t 1 call "network.interface.$fb_net" status 2>/dev/null |
            jsonfilter -e '@["ipv4-address"]' 2>/dev/null | head -c 2048 | tr '\r\n' ' ')
        [ -z "$fb_v4" ] || printf 'fb_ip_%s %s\n' "$fb_net" "$fb_v4"
    done
fi
