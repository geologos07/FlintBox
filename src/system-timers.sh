#!/bin/sh
# Loaded as a library next to NetworkChangesScripts.Common on GL-MT6000 4.11.5.

timer_available() {
    local tool
    for tool in awk cat cut date grep pidof readlink sed sha256sum tr uci wc; do
        command -v "$tool" >/dev/null || return 1
    done
    [ -x /etc/init.d/gl_timer ] && [ -x /etc/init.d/gl_led ] &&
        [ "$(readlink -f /etc/rc.d/S50gl_timer)" = /etc/init.d/gl_timer ] &&
        [ -x /usr/sbin/crond ]
}

timer_uci() {
    local dir=${1%/*}
    shift
    uci -q -c "$dir" "$@"
}

timer_load() {
    local file=$1 all led reboot
    safe_file "$file" && [ "$(wc -c < "$file")" -le 16384 ] || return 1
    all=$(timer_uci "$file" show gl_timer) || return 1
    # The firmware also treats timer section names containing led or reboot as jobs.
    printf '%s\n' "$all" | awk '
        /^gl_timer\.[^.]+=timer$/ && /(^gl_timer\..*(led|reboot).*=timer$)/ &&
            !/^gl_timer\.(led|reboot)=timer$/ {exit 1}' || return 1
    [ "$(timer_uci "$file" get gl_timer.global)" = global ] &&
        [ "$(timer_uci "$file" get gl_timer.led)" = timer ] &&
        [ "$(timer_uci "$file" get gl_timer.reboot)" = timer ] || return 1
    timer_global=$(timer_uci "$file" get gl_timer.global.enable) || return 1
    case "$timer_global" in 0|1) ;; *) return 1 ;; esac

    led=$(timer_fields "$file" led turnon_hour turnon_min turnoff_hour turnoff_min) || return 1
    reboot=$(timer_fields "$file" reboot hour min) || return 1
    timer_led_row=$led
    timer_reboot_row=$reboot
    timer_led_jobs=$(printf '%s\n' "$timer_led_row" | awk '$1 == 1 {
        print $3, $2, "* *", $6, "/etc/init.d/gl_led turnon"
        print $5, $4, "* *", $6, "/etc/init.d/gl_led turnoff"
    }')
    timer_reboot_job=$(printf '%s\n' "$timer_reboot_row" | awk '$1 == 1 {print $3, $2, "* *", $4, "reboot"}')
    if [ "$timer_global" = 0 ]; then
        timer_led_jobs=
        timer_reboot_job=
    fi
}

timer_fields() {
    local file=$1 section=$2 enable hour min other_hour other_min week
    shift 2
    enable=$(timer_uci "$file" get "gl_timer.$section.enable") || return 1
    hour=$(timer_uci "$file" get "gl_timer.$section.$1") || return 1
    min=$(timer_uci "$file" get "gl_timer.$section.$2") || return 1
    week=$(timer_uci "$file" get "gl_timer.$section.week") || return 1
    if [ "$section" = led ]; then
        other_hour=$(timer_uci "$file" get "gl_timer.$section.$3") || return 1
        other_min=$(timer_uci "$file" get "gl_timer.$section.$4") || return 1
    else
        other_hour=$hour
        other_min=$min
    fi
    printf '%s\n' "$enable" "$hour" "$min" "$other_hour" "$other_min" "$week" | awk -v kind="$section" '
        NR == 1 && $0 !~ /^[01]$/ {bad = 1}
        NR >= 2 && NR <= 5 && ($0 !~ /^[0-9][0-9]?$/ || $0 > (NR % 2 ? 59 : 23)) {bad = 1}
        NR == 1 {enabled = $0}
        NR == 2 {hour = $0}
        NR == 3 {minute = $0}
        NR == 4 {other_hour = $0}
        NR == 5 {other_minute = $0}
        NR == 6 {
            if ($0 !~ /^[0-6]( [0-6])*$/) bad = 1
            for (i = 1; i <= NF; i++) if (++seen[$i] > 1) bad = 1
            week = $0
            gsub(/ /, ",", week)
        }
        END {
            if (NR != 6 || bad || (kind == "led" && enabled == 1 &&
                    hour + 0 == other_hour + 0 && minute + 0 == other_minute + 0)) exit 1
            if (kind == "led") print enabled, hour, minute, other_hour, other_minute, week
            else print enabled, hour, minute, week
        }'
}

timer_file_contents() {
    if [ -e "$1" ] || [ -L "$1" ]; then
        safe_file "$1" && [ "$(wc -c < "$1")" -le 131072 ] && cat "$1"
    fi
}

timer_runtime_root() {
    [ ! -L /tmp/gl_crontabs ] && [ ! -L /tmp/gl_crontabs/crontabs.d ] || return 1
    timer_file_contents /tmp/gl_crontabs/root
}

timer_other_state() {
    local root
    root=$(timer_runtime_root) || return 1
    printf '%s' "$root" | awk '
        /^[[:space:]]*(#|$)/ {next}
        $0 !~ /^[0-9]+ [0-9]+ \* \* [0-6,]+ (reboot|\/etc\/init.d\/gl_led turn(on|off))$/ {print}' |
        sha256sum | cut -d ' ' -f1
}

timer_verify() {
    local file=$1 other=${2:-} root actual content pid command count=0
    timer_load "$file" || return 1
    root=$(timer_runtime_root) || return 1
    timer_external_jobs_clear || return 1

    content=$(timer_file_contents /tmp/gl_crontabs/crontabs.d/led) &&
        [ "$content" = "$timer_led_jobs" ] || return 1
    content=$(timer_file_contents /tmp/gl_crontabs/crontabs.d/reboot) &&
        [ "$content" = "$timer_reboot_job" ] || return 1
    actual=$(printf '%s\n' "$root" | awk '/^[0-9]+ [0-9]+ \* \* [0-6,]+ \/etc\/init.d\/gl_led turn(on|off)$/')
    [ "$actual" = "$timer_led_jobs" ] || return 1
    actual=$(printf '%s\n' "$root" | awk '/^[0-9]+ [0-9]+ \* \* [0-6,]+ reboot$/')
    [ "$actual" = "$timer_reboot_job" ] || return 1
    [ -z "$other" ] || [ "$(timer_other_state)" = "$other" ] || return 1

    for pid in $(pidof crond 2>/dev/null || :); do
        case "$pid" in ''|*[!0-9]*) return 1 ;; esac
        command=$(tr '\000' ' ' < "/proc/$pid/cmdline" 2>/dev/null) || continue
        case "$command" in '/usr/sbin/crond -f -c /tmp/gl_crontabs -l '*) count=$((count+1));; esac
    done
    if [ "$timer_global" = 1 ] && printf '%s\n' "$root" | grep -qE '^[[:space:]]*[^#[:space:]]'; then
        [ "$count" -eq 1 ]
    else
        [ "$count" -eq 0 ]
    fi
}

timer_conflicts_clear() {
    awk '
        /^[[:space:]]*(#|$)/ {next}
        {sub(/[[:space:]]+#.*/, "")}
        /(^|[^[:alnum:]_])(reboot|poweroff|shutdown|halt|gl_led)([^[:alnum:]_]|$)/ {exit 1}
    '
}

timer_external_jobs_clear() {
    local dir file data
    for dir in /etc/crontabs /etc/gl_crontabs /etc/gl_crontabs/crontabs.d; do
        [ ! -L "$dir" ] || return 1
    done
    for file in /etc/crontabs/* /etc/gl_crontabs/crontabs.d/*; do
        [ -e "$file" ] || [ -L "$file" ] || continue
        data=$(timer_file_contents "$file") || return 1
        # Report conflicting commands only. Do not send cron content to the desktop.
        printf '%s\n' "$data" | timer_conflicts_clear || return 1
    done
    data=$(timer_runtime_root) || return 1
    printf '%s\n' "$data" | awk '
        $0 !~ /^[0-9]+ [0-9]+ \* \* [0-6,]+ (reboot|\/etc\/init.d\/gl_led turn(on|off))$/ {print}' |
        timer_conflicts_clear
}

timer_reboot_far() {
    [ -n "$timer_reboot_job" ] || return 0
    local clock
    clock=$(date '+%w %H %M') || return 1
    # Protect the old and new schedules throughout the confirmation window.
    printf '%s\n%s\n' "$clock" "$timer_reboot_job" | awk '
        NR == 1 {if (NF != 3 || $0 !~ /^[0-6] [0-9][0-9] [0-9][0-9]$/) exit 1;
                 day = $1 + 0; minute = ($2 * 60) + $3}
        NR == 2 {job = ($2 * 60) + $1; split($5, days, ",");
                 for (i in days) for (delta = 0; delta <= 5; delta++) {
                     t = minute + delta
                     if ((day + int(t / 1440)) % 7 == days[i] && t % 1440 == job) exit 1
                 }}'
}

timer_other_config() {
    local config
    config=$(timer_uci "$1" show gl_timer) || return 1
    printf '%s\n' "$config" | awk '
        !/^gl_timer\.led\.(enable|turnon_hour|turnon_min|turnoff_hour|turnoff_min|week)=/ &&
        !/^gl_timer\.reboot\.(enable|hour|min|week)=/ {print}'
}

# gl_timer rewrites the runtime root and copies all persistent drop-ins.
# Reject jobs which a restart would silently discard or replace.
timer_reproducible() {
    local persistent=/etc/gl_crontabs/crontabs.d live=/tmp/gl_crontabs/crontabs.d file name
    [ -d "$live" ] && [ ! -L "$live" ] && safe_file /tmp/gl_crontabs/root || return 1
    for file in "$persistent"/*; do
        [ -e "$file" ] || [ -L "$file" ] || continue
        name=${file##*/}
        case "$name" in led|reboot|wifi|screen|disk|langs|netifydupdate|*[!A-Za-z0-9._-]*) return 1 ;; esac
        safe_file "$file" && safe_file "$live/$name" && cmp -s "$file" "$live/$name" || return 1
    done
    for file in "$live"/*; do
        [ -e "$file" ] || [ -L "$file" ] || continue
        name=${file##*/}
        safe_file "$file" || return 1
        case "$name" in
            led|reboot) ;;
            wifi|screen|disk|langs|netifydupdate) return 1 ;;
            *) safe_file "$persistent/$name" || return 1 ;;
        esac
    done
    for file in "$live"/*; do
        [ ! -f "$file" ] || cat "$file"
    done | cmp -s - /tmp/gl_crontabs/root
}

timer_guard() {
    local candidate=$1 current=$2 before after led reboot
    timer_available && timer_load "$current" && [ "$timer_global" = 1 ] || {
        printf '%s\n' TIMER_UNSUPPORTED; return 1;
    }
    timer_reproducible && timer_verify "$current" || {
        printf '%s\n' TIMER_CONFLICT; return 1;
    }
    timer_reboot_far || { printf '%s\n' TIMER_NEAR; return 1; }
    led=$timer_led_row
    reboot=$timer_reboot_row
    before=$(timer_other_config "$current") && after=$(timer_other_config "$candidate") && [ "$before" = "$after" ] || {
        printf '%s\n' TIMER_CONFLICT; return 1;
    }
    timer_load "$candidate" && [ "$timer_global" = 1 ] &&
        { [ "$led" = "$timer_led_row" ] || [ "$reboot" = "$timer_reboot_row" ]; } || {
            printf '%s\n' TIMER_UNSUPPORTED; return 1;
        }
    timer_reboot_far || { printf '%s\n' TIMER_NEAR; return 1; }
}

timer_read() {
    local file=/etc/config/gl_timer hash runtime clock
    supported || result PLATFORM
    timer_available && timer_load "$file" || result TIMER_UNSUPPORTED
    hash=$(digest "$file") || result TIMER_UNSUPPORTED
    [ -z "$(uci -q changes gl_timer)" ] || result CONFLICT
    runtime=0
    if timer_reproducible && timer_verify "$file"; then runtime=1; fi
    timer_load "$file" && [ "$hash" = "$(digest "$file")" ] &&
        [ -z "$(uci -q changes gl_timer)" ] || result STALE
    clock=$(date '+%Y-%m-%dT%H:%M:%S%z' | sed -E 's/([+-][0-9]{2})([0-9]{2})$/\1:\2/') || result TIMER_UNSUPPORTED
    printf 'digest %s\nclock %s\nglobal %s\nruntime %s\nled %s\nreboot %s\nFBX_TIMER OK\n' \
        "$hash" "$clock" "$timer_global" "$runtime" "$timer_led_row" "$timer_reboot_row"
}
