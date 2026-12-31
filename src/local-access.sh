# Helpers for the oui-httpd transaction. The common worker supplies tx, safe_file and timeout.
local_access_batch() {
    awk -v quote="'" '
        {
            if (split($0, part, quote) != 3 || part[3] != "" ||
                part[2] !~ /^[1-9][0-9]*$/ || length(part[2]) > 5 || ++seen[part[1]] > 1) exit 1
            value = part[2] + 0
            if (part[1] == "set oui-httpd.main.redirect_https=") {
                if (value != 1) exit 1
                redirect = 1
            } else if (part[1] == "set oui-httpd.main.session_timeout=") {
                if (value < 60 || value > 10800 || value % 60 != 0) exit 1
            } else if (part[1] == "set oui-httpd.main.max_login_fail=") {
                if (value < 3 || value > 10) exit 1
            } else if (part[1] == "set oui-httpd.main.login_fail_wait=") {
                if (value < 60 || value > 1800) exit 1
            } else exit 1
        }
        END {if (NR < 1 || NR > 2 || (redirect && NR != 1)) exit 1}
    ' "$1"
}

local_access_redirect() {
    grep -Fxq "set oui-httpd.main.redirect_https='1'" "$tx/edit"
}

local_access_initialized() {
    [ "$(uci -q get oui-httpd.main)" = oui-httpd ] &&
        [ "$(uci -q get oui-httpd.main.inited)" = 1 ]
}

local_access_address() {
    local address addresses
    address=$(uci -q get network.lan.ipaddr) || return 1
    printf '%s\n' "$address" | awk -F. '
        NR != 1 || NF != 4 || $1 < 1 || $1 == 127 || $1 >= 224 {exit 1}
        {for (i = 1; i <= 4; i++) if ($i !~ /^(0|[1-9][0-9]*)$/ || length($i) > 3 || $i > 255) exit 1}
        END {if (NR != 1) exit 1}
    ' || return 1
    addresses=$(ip -o -4 addr show) || return 1
    printf '%s\n' "$addresses" | awk -v address="$address" '
        $3 == "inet" {split($4, ip, "/"); if (ip[1] == address) n++}
        END {exit n != 1}
    ' || return 1
    printf '%s\n' "$address"
}

local_access_tls() {
    local address="$1" reply model
    # Loopback only. No credentials are sent. The self-signed device certificate can be valid here.
    reply=$(curl -q -fsSk --noproxy '*' --connect-timeout 1 --max-time 2 --max-filesize 16384 \
        -H "Host: $address" -H 'Content-Type: application/json' \
        --data-binary '{"jsonrpc":"2.0","id":1,"method":"call","params":["","ui","check_initialized",{}]}' \
        'https://127.0.0.1/rpc') || return 1
    [ "$(jsonfilter -s "$reply" -e '@.id')" = 1 ] &&
        [ "$(jsonfilter -s "$reply" -e '@.result.initialized')" = true ] || return 1
    model=$(jsonfilter -s "$reply" -e '@.result.model' | tr '[:upper:]' '[:lower:]')
    case "$model" in mt6000|gl-mt6000) return 0 ;; esac
    return 1
}

local_access_verify() {
    local address redirect response
    local_access_initialized || return 1
    if local_access_redirect; then
        address=$(local_access_address) || return 1
        redirect=$(uci -q get oui-httpd.main.redirect_https) || return 1
        local_access_tls "$address" || return 1
        # nginx exempts loopback from the redirect. Bind to the verified local LAN IPv4.
        response=$(curl -q -sS --noproxy '*' --connect-timeout 1 --max-time 2 --head \
            -H "Host: $address" --output /dev/null \
            --interface "$address" --write-out '%{http_code} %{redirect_url}' "http://$address/") || return 1
        case "$redirect:$response" in
            "1:301 https://$address/"|"1:302 https://$address/"|"1:307 https://$address/"|"1:308 https://$address/"|\
            "1:301 https://$address:443/"|"1:302 https://$address:443/"|"1:307 https://$address:443/"|"1:308 https://$address:443/"|\
            '0:200 ') return 0 ;;
        esac
        return 1
    fi
    [ "$(ubus -t 2 list gl-session)" = gl-session ]
}

local_access_guard() {
    local address http https old_attempts old_wait
    local_access_initialized && local_access_batch "$tx/edit" || return 1
    if local_access_redirect; then
        safe_file /etc/nginx/conf.d/gl.conf && [ -x /etc/init.d/nginx ] &&
            command -v curl >/dev/null && command -v jsonfilter >/dev/null && command -v ip >/dev/null || return 1
        http=$(uci -q get oui-httpd.main.http_port || printf 80)
        https=$(uci -q get oui-httpd.main.https_port || printf 443)
        [ "$http" = 80 ] && [ "$https" = 443 ] &&
            [ "$(uci -q get oui-httpd.main.redirect_https)" = 0 ] || return 1
        local_access_verify
        return $?
    fi
    [ -x /etc/init.d/gl-ngx-session ] && command -v ubus >/dev/null && local_access_verify || return 1
    old_attempts=$(uci -q get oui-httpd.main.max_login_fail || printf 10)
    old_wait=$(uci -q get oui-httpd.main.login_fail_wait || printf 600)
    awk -v quote="'" -v attempts="$old_attempts" -v wait="$old_wait" '
        $0 ~ /^set oui-httpd\.main\.max_login_fail=/ {
            split($0, part, quote)
            if (attempts !~ /^[0-9]+$/ || attempts + 0 < part[2] + 0) exit 1
        }
        $0 ~ /^set oui-httpd\.main\.login_fail_wait=/ {
            split($0, part, quote)
            if (wait !~ /^[0-9]+$/ || wait + 0 < 1 || wait + 0 > part[2] + 0) exit 1
        }
    ' "$tx/edit"
}

local_access_reload() {
    local attempt
    if local_access_redirect; then
        timeout -k 2 15 /etc/init.d/nginx restart || return 1
    else
        timeout -k 2 15 /etc/init.d/gl-ngx-session restart || return 1
    fi
    for attempt in 1 2 3 4; do
        local_access_verify && return 0
        sleep 1
    done
    return 1
}
