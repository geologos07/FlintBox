#!/bin/sh
# Aggregate local configuration only. No account data, DNS lookups or WAN probes.
export LC_ALL=C
flag() {
    local package=$1 options=$2 rows
    rows=$(uci -q show "$package" 2>/dev/null) || { echo unknown; return; }
    printf '%s\n' "$rows" | awk -F= -v keys="$options" '
      { n=split($1,f,"."); if(n!=3 || f[3]!~keys) next
        value=$2;gsub(/\047/,"",value)
        if(value~/^(1|on|true|yes)$/) yes=1
        else if(value~/^(0|off|false|no)$/) no=1
        else bad=1 }
      END {print (yes ? "on" : (no && !bad ? "off" : "unknown"))}'
}
echo "cloud $(flag gl-cloud '^(enable|enabled)$')"
echo "web $(flag gl-cloud '^(remote_web|remote_web_enable|web_enable)$')"
echo "ssh $(flag gl-cloud '^(remote_ssh|remote_ssh_enable|ssh_enable)$')"
echo "ddns $(flag ddns '^(enable|enabled)$')"
echo "vendor $(flag gl-ddns '^(enable|enabled)$')"
if command -v pidof >/dev/null 2>&1 && [ -r /proc/1/stat ]; then
    if pidof gl-cloud >/dev/null 2>&1 || pidof gl-mqtt >/dev/null 2>&1; then echo 'agent on'
    else echo 'agent off'; fi
else echo 'agent unknown'; fi
# Only explicit WAN input accepts. They are hints, never evidence of Internet reachability.
if fw=$(uci -q show firewall 2>/dev/null) && [ -n "$fw" ]; then
    printf '%s\n' "$fw" | awk -F= '
      { n=split($1,p,".");v=$2;gsub(/\047/,"",v)
        if(n==2 && (v=="rule" || v=="zone" || v=="defaults")) type[p[2]]=v
        if(n==3) val[p[2],p[3]]=v }
      END { for(k in type) if(type[k]=="defaults") policy=val[k,"input"]
      for(k in type) {
        if (val[k,"enabled"]~/^(0|off|false|no)$/) continue
        if(type[k]=="zone" && val[k,"name"]~/^(wan|wan6)$/) {
           input=val[k,"input"]; if(input=="") input=policy
           if(input=="ACCEPT") risk=1
           else if(input!="DROP" && input!="REJECT") incomplete=1
           wan=1
        }
        if(type[k]!="rule" || val[k,"target"]!="ACCEPT" || val[k,"src"]!~/^(wan|wan6|\*)$/ || val[k,"dest"]!="") continue
        proto=val[k,"proto"]; if(proto!="" && proto!~/(^| )(tcp|all)( |$)/) continue
        ports=val[k,"dest_port"]; if(!length(ports)) risk=1
        m=split(ports,a,/ +/);for(i=1;i<=m;i++){
          count=split(a[i],r,/[:-]/);lo=r[1]+0;hi=count==1?lo:r[2]+0
          if((lo<=22 && hi>=22)||(lo<=80 && hi>=80)||(lo<=443 && hi>=443)) risk=1
        }
      } print "wan " (risk?"on":(!wan || incomplete ? "unknown":"none")) }'
else echo 'wan unknown'; fi
echo 'end 1'
