# Run inside the existing authenticated SSH session. No panel data in command arguments.
for tool in openssl sha256sum base64 lua curl netstat awk readlink; do command -v "$tool" >/dev/null || exit 1; done
panel_owner() {
  web_pid=$(netstat -lntp | awk '
    $1=="tcp" && $4~/^(127\.0\.0\.1|0\.0\.0\.0):80$/ && $6=="LISTEN" {
      n++; if (NF>=7 && $7~/^[1-9][0-9]*\/nginx(\.conf)?$/) {split($7,a,"/"); pid=a[1]}
    }
    END {if(n!=1 || !pid) exit 1; print pid}') || return 1
  [ "$(readlink "/proc/$web_pid/exe")" = /usr/sbin/nginx ] || return 1
  printf '%s\n' "$web_pid"
}
web=$(panel_owner) || exit 1
panel_check() {
  now=$(panel_owner) && [ "$now" = "$web" ]
}
rpc() {
  panel_check || return 1
  curl -q -4 --noproxy '*' -fsS --proto '=http' --connect-timeout 2 --max-time 3 \
    --max-filesize 4096 -H 'Content-Type: application/json' --data-binary @- \
    http://127.0.0.1/rpc | lua -e '
      local buf=assert(io.read(4097))
      assert(#buf<=4096)
      local r=assert(require("cjson.safe").decode(buf))
      assert(r.id==1 and not r.error and type(r.result)=="table")
      local t=r.result
      if t.sid then
        assert(type(t.sid)=="string" and #t.sid>=16 and #t.sid<=128 and t.sid:match("^[%w_-]+$"))
        assert(not t.username or t.username=="root")
        print(t.sid)
      else
        assert(t["hash-method"]=="sha256" and (t.alg==5 or t.alg==6))
        assert(#t.salt>=1 and #t.salt<=16 and t.salt:match("^[%w./]+$"))
        assert(#t.nonce>=16 and #t.nonce<=128 and t.nonce:match("^[%w_-]+$"))
        print(string.format("%d", t.alg)..":"..t.salt..":"..t.nonce)
      end'
}
denied() { printf 'FBX_AGH_AUTH\n'; exit 0; }
params=$(printf '%s' '{"id":1,"jsonrpc":"2.0","method":"challenge","params":{"username":"root"}}' | rpc) || denied
case "$params" in 5:*:*|6:*:*) ;; *) exit 1 ;; esac
alg=${params%%:*}
salt=${params#*:}
salt=${salt%:*}
nonce=${params##*:}
encoded=$(printf '%s' "$panel_input" | base64 -d | openssl passwd "-$alg" -salt "$salt" -stdin) || exit 1
unset panel_input
case "$encoded" in "\$$alg\$$salt\$"?*) ;; *) exit 1 ;; esac
proof=$(printf 'root:%s:%s' "$encoded" "$nonce" | sha256sum | awk '{print $1}') || exit 1
unset encoded
[ "${#proof}" -eq 64 ] || exit 1
logout_panel() {
  # Only the session created by this request. Never enumerate or clear other sessions.
  printf '%s' "$panel_sid" | lua -e '
    local sid=assert(io.read("*a"))
    local u=assert(require("ubus").connect())
    local _,err=u:call("gl-session","logout",{sid=sid})
    u:close()
    assert(not err or err==0)' >/dev/null || return 1
}
panel_sid=$(printf '{"id":1,"jsonrpc":"2.0","method":"login","params":{"username":"root","hash":"%s"}}' "$proof" | rpc) || denied
unset proof
case "$panel_sid" in ''|*[!A-Za-z0-9_-]*) exit 1 ;; esac
trap 'logout_panel || exit 1' EXIT
trap 'exit 1' HUP TERM INT
panel_check || exit 1
