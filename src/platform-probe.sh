# SPDX-License-Identifier: MPL-2.0
# A read-only frame. Do not source release files or interpolate any returned string into commands.
(
    export LC_ALL=C
    echo FBX_PLATFORM_V1
    field() {
        printf '%s %s\n' "$1" "$2" | awk 'NR==1 {gsub(/[[:cntrl:]]/, ""); print substr($0,1,160)}'
    }
    first() { [ -r "$1" ] && head -c 192 "$1" | head -n 1; }
    field system "$(uname -s)"
    field kernel "$(uname -r)"
    field arch "$(uname -m)"
    field uid "$(id -u)"
    field board "$(first /tmp/sysinfo/board_name)"
    field model "$(first /tmp/sysinfo/model)"
    field gl "$(first /etc/glversion)"
    if [ -r /etc/openwrt_release ]; then
        awk -F= '
          $1=="DISTRIB_ID" || $1=="DISTRIB_RELEASE" {
            val=substr($0,index($0,"=")+1)
            gsub(/[\047"\r]/,"",val)
            print ($1=="DISTRIB_ID" ? "distro" : "release"), substr(val,1,128)
          }' /etc/openwrt_release
    fi
    if [ -r /etc/os-release ]; then
        awk -F= '
          $1=="ID" || $1=="VERSION_ID" {
            val=substr($0,index($0,"=")+1)
            gsub(/[\047"\r]/,"",val)
            print ($1=="ID" ? "os" : "version"), substr(val,1,128)
          }' /etc/os-release
    fi
    for tool in uci ubus iwinfo ethtool logread; do
        if command -v "$tool" >/dev/null 2>&1; then echo "tool $tool"; fi
    done
    awk 'NR==1 {print "uptime",$1; exit}' /proc/uptime
    awk '$1=="cpu" {$1=$1; print; exit}' /proc/stat
    awk '$1=="MemTotal:" {print "total",$2}
         $1=="MemAvailable:" {print "available",$2}' /proc/meminfo
    awk 'NR>2 && NF>=17 {name=$1; sub(/:$/,"",name); if(name!="lo" && ++n<=256) print "net",name,$2,$10}' /proc/net/dev
    echo FBX_PLATFORM_END
) 2>/dev/null
