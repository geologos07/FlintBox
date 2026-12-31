// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Text;

namespace FlintBox;

internal static class MemoryProbe
{
    internal const string CommonScript = """
        awk '/^(MemTotal|MemFree|MemAvailable|Cached|Buffers|Slab|SReclaimable|Shmem|SwapTotal|SwapFree):/ { sub(/:$/, "", $1); print "memory", $1, $2 }' /proc/meminfo
        """;

    internal const string DetailedScript = """
        LC_ALL=C; export LC_ALL
        boot=$(cat /proc/sys/kernel/random/boot_id)
        printf 'boot %s\n' "$boot"
        awk 'NR==1 {print "uptime", $1}' /proc/uptime
        awk '$1=="cpu" {for(i=2;i<=9 && i<=NF;i++) t+=$i} $1~/^cpu[0-9]+$/ {n++} END {if(n>0) printf "cpu %.0f %d\n", t,n}' /proc/stat
        df -Pk /tmp 2>/dev/null | awk 'NR==2 {print "tmp", $3, $2}'
        if [ -d /sys/block ] && [ -r /sys/block ] && [ -x /sys/block ]; then
            set -- /sys/block/zram*/mm_stat
            if [ ! -e "$1" ]; then
                set -- /sys/block/zram*
                if [ -e "$1" ]; then echo 'zram yes'; else echo 'zram no'; fi
            else
                awk '$1~/^[0-9]+$/ && $3~/^[0-9]+$/ {n++;l+=$1;p+=$3}
                    END {if(n==ARGC-1) printf "zram yes %.0f %.0f\n",l,p; else exit 1}' "$@" 2>/dev/null ||
                    echo 'zram yes'
            fi
        fi
        set -- /proc/[0-9]*/stat
        if [ "$#" -gt 1024 ]; then
            printf 'proc-limit\n'
        fi
        awk '
            BEGIN {
                for(i=1;i<ARGC && i<=1024;i++) {
                    if((getline row < ARGV[i])>0) item(row,ARGV[i])
                    close(ARGV[i])
                }
                exit
            }
            function item(row,path, pid,line, stat,f,status,rss,parts,timecheck) {
                $0=row
                pid=$1
                line=$0
                sub(/^[0-9]+ \(/,"",line); sub(/\) [^)]*$/,"",line)
                stat=$0; sub(/^.*\) /,"",stat); split(stat,f,/ +/)
                if(pid!~/^[0-9]+$/ || f[12]!~/^[0-9]+$/ || f[13]!~/^[0-9]+$/ || f[20]!~/^[0-9]+$/) return
                status=path; sub(/stat$/,"status",status); rss=""
                while((getline row < status)>0) if(row~/^VmRSS:/) {split(row,parts);rss=parts[2];break}
                close(status)
                if(rss!~/^[0-9]+$/) return
                close(path)
                if((getline timecheck < path)<=0) return
                sub(/^.*\) /,"",timecheck); split(timecheck,parts,/ +/); if(f[20]!=parts[20]) return
                if(line~/^AdGuardHome$/) line="AdGuard_Home"
                gsub(/[^A-Za-z0-9._+:-]+/,"_",line)
                printf "proc %s %s %s %.0f %s\n",pid,f[20],rss,f[12]+f[13],substr(line,1,48)
            }' "$@" 2>/dev/null
        log=$(dmesg 2>/dev/null | tail -n 900)
        if [ -n "$log" ]; then
            printf '%s\n' "$log" | awk '/^\[[ ]*[0-9.]+\]/ && /Killed process [0-9]+ \(/ {
                time=$0; sub(/^\[[ ]*/,"",time);sub(/\].*$/,"",time)
                sub(/^.*Killed process /,"",$0); id=$1;sub(/^[0-9]+ \(/,"",$0);sub(/\).*/,"",$0)
                gsub(/[^A-Za-z0-9._+:-]+/,"_",$0); if(length($0)>0) print "oom", time,id,substr($0,1,48)
            }'
            echo 'oom-log yes'
        else
            echo 'oom-log no'
        fi
        echo 'memory-end'
        """;
}

public sealed partial class Router
{
    internal static async Task<MemorySample> ReadMemory(Profile profile,string? password,MemorySample? previous,CancellationToken token)
    {
        string raw=await RunMemoryScript(profile,password,MemoryProbe.CommonScript+"\n"+MemoryProbe.DetailedScript,token);
        return MemorySample.Parse(raw,DateTimeOffset.UtcNow,previous);
    }

    internal static async Task<string> RunMemoryScript(Profile profile,string? password,string script,CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var (connection, raw)=await Connect(profile,password,limit.Token,null,null,async (router,ct)=>
        {
            var ssh=router.process;
            await ssh.StandardInput.WriteAsync((script+"\n").AsMemory(),ct);
            ssh.StandardInput.Close();
            var result=new StringBuilder();
            var buffer=new char[4096];
            int count;
            while((count=await ssh.StandardOutput.ReadAsync(buffer.AsMemory(),ct))>0)
            {
                if(result.Length+count>192*1024) throw new InvalidDataException();
                result.Append(buffer,0,count);
            }
            await ssh.WaitForExitAsync(ct);
            if(ssh.ExitCode!=0) throw new IOException("SSH завершился с ошибкой.");
            return result.ToString();
        },"sh","-s");
        using(connection) return raw;
    }
}
