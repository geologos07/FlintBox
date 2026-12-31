# Read GL.iNet service status.
export LC_ALL=C
exec 2>/dev/null
[ "$(cat /tmp/sysinfo/board_name)" = glinet,gl-mt6000 ] &&
    [ "$(cat /etc/glversion)" = 4.11.5 ] || exit 1

# Only selected scalars may leave the device. Mesh status contains onboarding secrets.
field() {
    value=$(printf '%s\n' "$2" | jsonfilter -e "$3")
    case "$value" in
        true|false) printf '%s %s\n' "$1" "$value";;
        ''|*[!0-9]*) return;;
        *) printf '%s %s\n' "$1" "$value";;
    esac
}
if command -v jsonfilter >/dev/null; then
    if mesh=$(ubus -t 1 call gl-mesh status); then field mesh "$mesh" '@.initialized'; fi
    if clients=$(ubus -t 1 call gl-clients status); then
        field wireless "$clients" '@.wireless_total'
        field cable "$clients" '@.cable_total'
    fi
    if dpi=$(ubus -t 1 call gl-dpi get_dpi_status); then field dpi "$dpi" '@.status'; fi
fi

echo services-end
