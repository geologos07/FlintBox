# Appended to NetworkChangesScripts.Common. Emits a revision token while holding the configuration lock.
exec 2>/dev/null
family_lan(){
    local src sport dst dport device route
    read -r src sport dst dport <<EOF
${FLINTBOX_SSH_CONNECTION-}
EOF
    printf '%s\n%s\n' "$src" "$dst" | awk -F. 'NF!=4{bad=1} {for(i=1;i<=NF;i++)if($i!~/^[0-9]+$/ || $i>255)bad=1} END{exit bad || NR!=2}' || return 1
    device=$(uci -q get network.lan.device) && [ "$device" = br-lan ] || return 1
    [ "$(uci -q get network.lan.ipaddr)" = "$dst" ] || return 1
    route=$(ip -4 route get "$src" from "$dst") || return 1
    printf '%s\n' "$route" | awk '$1!="local" {for(i=1;i<NF;i++)if($i=="dev" && $(i+1)=="br-lan")ok=1} END{exit !ok}'
}

family_observe(){
    [ "$#" = 1 ] && [ "$1" = --locked ] && supported && family_lan || return 1
    [ -d /etc/config ] && [ ! -L /etc/config ] &&
        [ -d /etc/flintbox-family ] && [ ! -L /etc/flintbox-family ] || return 1
    local config family boot rules
    config=$(stat -Lc '%d:%i' /etc/config) && [ "$config" = "$(stat -Lc '%d:%i' /proc/self/fd/4)" ] &&
        family=$(stat -Lc '%d:%i' /etc/flintbox-family) && [ "$family" = "$(stat -Lc '%d:%i' /proc/self/fd/8)" ] || return 1
    [ ! -e "$active" ] && [ ! -L "$active" ] && maintenance_idle || return 1
    rules=$(routing_baseline) || return 1
    boot=$(cat /proc/sys/kernel/random/boot_id) || return 1
    case "$boot" in ''|*[!0-9a-f-]*) return 1;; esac
    printf '%s\n' "$boot" "$config" "$family" "$rules" | sha256sum | cut -d ' ' -f1
}
family_observe "$@"
