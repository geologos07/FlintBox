# Appended to NetworkChangesScripts.Common. No installation or fallback to vendor mutators.
exec 2>/dev/null
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
ulimit -c 0
family_result(){ printf 'FBX_FAMILY %s\n' "$1"; exit 0; }
family_private(){
    [ ! -L "$1" ] && ls -ldn "$1" | awk -v mode="$2" -v links="$3" '
        NR==1 && $1==mode && $3==0 && (links==0 || $2==links) {ok=1} END{exit !ok || NR!=1}'
}
family_locks(){
    [ -d /etc/config ] && [ ! -L /etc/config ] || return 1
    exec 4</etc/config
    flock -n 4
}
supported || family_result forbidden
[ "$#" = 5 ] || family_result forbidden
[ "$1" = profile ] || family_result forbidden
for tool in ls sha256sum cut flock timeout lua base64 wc cat uci ip awk nft stat; do
    command -v "$tool" >/dev/null || family_result unavailable
done
dir=/etc/flintbox-family
family_private "$dir" 'drwx------' 0 || family_result unavailable
exec 8<"$dir"
flock -n 8 || family_result conflict
export FLINTBOX_FAMILY_BACKEND="$dir/$1.lua"
approval="$dir/$1.approved"
family_private "$approval" '-rw-------' 1 &&
    family_private "$FLINTBOX_FAMILY_BACKEND" '-rw-------' 1 &&
    [ "$(wc -c < "$approval")" = 65 ] &&
    [ "$(wc -c < "$FLINTBOX_FAMILY_BACKEND")" -le 131072 ] &&
    [ "$(cat "$approval")" = "$(digest "$FLINTBOX_FAMILY_BACKEND")" ] || family_result unavailable

export FLINTBOX_FAMILY_KIND="$1" FLINTBOX_FAMILY_TARGET="$2" FLINTBOX_FAMILY_REVISION="$3" FLINTBOX_FAMILY_AT="$5"
FLINTBOX_FAMILY_WRITE_ALLOWED=0
FLINTBOX_FAMILY_GUARD_STATE=
if family_locks; then
    if FLINTBOX_FAMILY_GUARD_STATE=$(/bin/sh -c "$FLINTBOX_FAMILY_COMMIT_GUARD" family-guard --locked); then
        [ "${#FLINTBOX_FAMILY_GUARD_STATE}" = 64 ] || family_result unavailable
        case "$FLINTBOX_FAMILY_GUARD_STATE" in *[!0-9a-f]*) family_result unavailable;; esac
        FLINTBOX_FAMILY_WRITE_ALLOWED=1
    elif [ "$3" != read ]; then
        family_result forbidden
    fi
elif [ "$3" != read ]; then
    family_result conflict
fi
if [ "$3" = read ]; then
    [ "$4" = - ] || family_result forbidden
else
    [ "${#4}" -le 2048 ] || family_result forbidden
    FLINTBOX_FAMILY_VALUE=$(printf '%s' "$4" | base64 -d) || family_result forbidden
    export FLINTBOX_FAMILY_VALUE
    trap '' HUP
fi
export FLINTBOX_FAMILY_WRITE_ALLOWED FLINTBOX_FAMILY_GUARD_STATE
timeout -k 2 36 lua -e "$FLINTBOX_FAMILY_SCRIPT"
