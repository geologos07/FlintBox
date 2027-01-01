# SPDX-License-Identifier: MPL-2.0
# Run inside a subshell with the expected board and firmware set by the caller.
export LC_ALL=C
if ! uid=$(id -u) || [ "$uid" != 0 ] ||
   ! board=$(cat /tmp/sysinfo/board_name) || [ "$board" != "$expected_board" ] ||
   ! firmware=$(cat /etc/glversion) || [ "$firmware" != "$expected_gl" ]; then
    printf 'FBX_GL_CHANGED\n'
    exit 0
fi
case "$board:$firmware" in
    glinet,gl-mt3000:4.11.4) read_mesh=yes ;;
    glinet,gl-mt2500:4.7.15) read_mesh=no ;;
    *) printf 'FBX_GL_CHANGED\n'; exit 0 ;;
esac

printf 'FBX_GL_V1\n'
command -v ubus >/dev/null && command -v jsonfilter >/dev/null || exit 0

has_method() {
    local contract
    contract=$(ubus -t 1 -v list "$1") || return 1
    printf '%s\n' "$contract" | awk -v object="$1" -v method="$2" '
        NR == 1 {
            quote = sprintf("%c", 39)
            prefix = quote object quote " @"
            id = substr($0, length(prefix) + 1)
            header = index($0, prefix) == 1 && length(id) == 8 && id ~ /^[[:xdigit:]]+$/
            next
        }
        /^[[:blank:]]*$/ { next }
        !/^[[:blank:]]*"/ { invalid = 1 }
        $0 ~ "^[[:blank:]]*\"" method "\"[[:blank:]]*:" {
            matches++
            if ($0 ~ /^[[:blank:]]*"[^"]+"[[:blank:]]*:[[:blank:]]*\{[[:blank:]]*\}[[:blank:]]*$/)
                no_args = 1
        }
        END { exit !(header && !invalid && matches == 1 && no_args) }
    '
}

scalar() {
    local value newline='
'
    local kind
    [ "${#1}" -le 65536 ] || return 1
    kind=$(printf '%s\n' "$1" | jsonfilter -t "$2") || return 1
    case "$2:$kind" in
        @.wireless_total:int|@.cable_total:int|@.initialized:boolean|@.initialized:int|@.status:boolean|@.status:int) ;;
        *) return 1 ;;
    esac
    # Preserve the ending so a value containing a newline cannot look like a scalar.
    value=$(printf '%s\n' "$1" | jsonfilter -e "$2" && printf '.') || return 1
    case "$value" in
        *"$newline".) value=${value%"$newline".} ;;
        *) return 1 ;;
    esac
    case "$value" in
        *"$newline"*) return 1 ;;
        *) printf '%s' "$value" ;;
    esac
}

count_ok() {
    case "$1" in
        ''|0?*|*[!0-9]*) return 1 ;;
    esac
    [ "${#1}" -le 5 ] && [ "$1" -le 65535 ]
}

boolean_field() {
    local value
    value=$(scalar "$2" "$3") || return 0
    case "$value" in
        true|1) printf '%s true\n' "$1" ;;
        false|0) printf '%s false\n' "$1" ;;
    esac
}

# Only these validated scalars leave the router, including when a reply contains secrets.
if has_method gl-clients status && clients=$(ubus -t 1 call gl-clients status) &&
   wireless=$(scalar "$clients" '@.wireless_total') && cable=$(scalar "$clients" '@.cable_total') &&
   count_ok "$wireless" && count_ok "$cable"; then
    printf 'wireless %s\ncable %s\n' "$wireless" "$cable"
fi
if [ "$read_mesh" = yes ] && has_method gl-mesh status && mesh=$(ubus -t 1 call gl-mesh status); then
    boolean_field mesh "$mesh" '@.initialized'
fi
if has_method gl-dpi get_dpi_status && dpi=$(ubus -t 1 call gl-dpi get_dpi_status); then
    boolean_field dpi "$dpi" '@.status'
fi
