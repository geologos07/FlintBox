// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace FlintBox;

internal sealed record MemoryProcess(int Pid, long Start, string Name, long Rss, long Ticks, double? Cpu = null)
{
    [JsonIgnore] public double RssMiB => Rss / 1024d;
}

internal sealed record MemoryOom(string Key, DateTimeOffset Time, int Pid, string Name);

internal sealed record MemorySample(DateTimeOffset Time, string Boot, Dictionary<string,long> Mem,
    long? TmpUsed, long? TmpTotal, bool? ZramPresent, long? ZramLogical, long? ZramPhysical,
    long CpuTicks, int Cpus, List<MemoryProcess> Processes, bool ProcessLimit, List<MemoryOom> Oom, bool HasOomLog)
{
    public long? Get(string key) => Mem.TryGetValue(key, out var value) ? value : null;
    [JsonIgnore] public long? Used => Usage(Mem).Used;
    [JsonIgnore] public double? Percent => Usage(Mem).Percent;

    internal static (long? Used, double? Percent) Usage(Dictionary<string,long> mem)
    {
        if (!mem.TryGetValue("MemTotal", out long total) || !mem.TryGetValue("MemAvailable", out long available) ||
            total <= 0 || available < 0 || available > total) return (null, null);
        long used=total-available;
        return (used, 100d*used/total);
    }

    internal static Dictionary<string,long> ReadCommon(string raw)
    {
        var result=new Dictionary<string,long>(StringComparer.Ordinal);
        foreach (var line in raw.Split('\n'))
        {
            var fields=line.TrimEnd('\r').Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length==3 && fields[0]=="memory" && fields[1] is
                ("MemTotal" or "MemFree" or "MemAvailable" or "Cached" or "Buffers" or "Slab" or "SReclaimable" or "Shmem" or "SwapTotal" or "SwapFree") &&
                Count(fields[2]) is long value)
                result[fields[1]]=value;
        }
        return result;
    }

    private static long? Count(string s) =>
        long.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out long n) ? n : null;

    internal static MemorySample Parse(string raw, DateTimeOffset now, MemorySample? previous)
    {
        var mem=ReadCommon(raw);
        string boot="";
        long? tmpUsed=null,tmpTotal=null,zramLogical=null,zramPhysical=null;
        bool? zram=null;
        long cpu=0;
        int cpus=0;
        double uptime=0;
        bool oomLog=false,processLimit=false;
        var processes=new List<MemoryProcess>();
        var events=new List<(double Age,int Pid,string Name)>();
        foreach(var line in raw.Split('\n'))
        {
            var fields=line.TrimEnd('\r').Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if(fields.Length==0) continue;
            switch(fields[0])
            {
                case "boot" when fields.Length==2 && Guid.TryParse(fields[1],out var id):
                    boot=id.ToString("N"); break;
                case "uptime" when fields.Length==2:
                    double.TryParse(fields[1],NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out uptime);
                    break;
                case "tmp" when fields.Length==3:
                    tmpUsed=Count(fields[1]); tmpTotal=Count(fields[2]); break;
                case "zram" when fields.Length>=2:
                    zram=fields[1]=="yes" ? true : fields[1]=="no" ? false : null;
                    if(fields.Length==4) {zramLogical=Count(fields[2]);zramPhysical=Count(fields[3]);}
                    break;
                case "cpu" when fields.Length==3 && Count(fields[1]) is long ticks &&
                    Count(fields[2]) is >0 and <=1024:
                    cpu=ticks;cpus=int.Parse(fields[2],CultureInfo.InvariantCulture);break;
                case "proc" when fields.Length==6 && Count(fields[1]) is >0 and <=int.MaxValue &&
                    Count(fields[2]) is long start && Count(fields[3]) is long rss && Count(fields[4]) is long procTicks:
                    processes.Add(new(int.Parse(fields[1],CultureInfo.InvariantCulture),start,SafeName(fields[5]),rss,procTicks));break;
                case "proc-limit": processLimit=true;break;
                case "oom-log": oomLog=fields.Length==2 && fields[1]=="yes";break;
                case "oom" when fields.Length==4 &&
                    double.TryParse(fields[1],NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out double timestamp) &&
                    double.IsFinite(timestamp) && Count(fields[2]) is >0 and <=int.MaxValue:
                    events.Add((timestamp,int.Parse(fields[2],CultureInfo.InvariantCulture),SafeName(fields[3])));break;
            }
        }
        if(!raw.Split('\n').Any(line=>line.TrimEnd('\r')=="memory-end")) throw new FormatException("Неполный ответ опроса памяти.");
        if(boot.Length>0 && previous is not null && previous.Boot==boot && cpu>previous.CpuTicks && cpus==previous.Cpus &&
           now>=previous.Time && now-previous.Time<=TimeSpan.FromMinutes(3))
        {
            var old=previous.Processes.GroupBy(p=>(p.Pid,p.Start)).ToDictionary(g=>g.Key,g=>g.First());
            for(int i=0;i<processes.Count;i++)
            {
                var p=processes[i];
                if(old.TryGetValue((p.Pid,p.Start),out var prior) && p.Ticks>=prior.Ticks)
                    processes[i]=p with { Cpu=Math.Clamp(100d*cpus*(p.Ticks-prior.Ticks)/(cpu-previous.CpuTicks),0,100d*cpus) };
            }
        }
        var oom=boot.Length==0 || !double.IsFinite(uptime) || uptime<=0 ? [] : events
            .Where(item=>item.Age>=0 && item.Age<=uptime+2 && uptime-item.Age<=TimeSpan.FromHours(49).TotalSeconds)
            .Select(item=>new MemoryOom(FormattableString.Invariant($"{boot}-{item.Age:F6}-{item.Pid}"),
                now-TimeSpan.FromSeconds(Math.Max(0,uptime-item.Age)),item.Pid,item.Name)).DistinctBy(x=>x.Key).ToList();
        return new(now,boot,mem,tmpUsed,tmpTotal,zram,zramLogical,zramPhysical,cpu,cpus,processes,processLimit,oom,oomLog);
    }

    private static string SafeName(string name) =>
        Regex.IsMatch(name,@"\A[A-Za-z0-9._+:-]{1,48}\z") ? name.Replace('_',' ') : "Неизвестный";
}

internal enum MemoryLevel { Normal, Elevated, Warning, High, Critical }

internal sealed record MemoryThresholds(double Elevated=75, double Warning=85, double High=90,
    double Critical=95, int Duration=120)
{
    [JsonIgnore] public bool Valid => 0<Elevated && Elevated<Warning && Warning<High && High<Critical && Critical<100 &&
        Duration is >=30 and <=3600;

    public MemoryLevel Level(double percent) =>
        percent>Critical ? MemoryLevel.Critical : percent>High ? MemoryLevel.High : percent>=Warning ? MemoryLevel.Warning :
        percent>=Elevated ? MemoryLevel.Elevated : MemoryLevel.Normal;

    public double Boundary(MemoryLevel level) => level switch
    {
        MemoryLevel.Critical=>Critical, MemoryLevel.High=>High, MemoryLevel.Warning=>Warning, MemoryLevel.Elevated=>Elevated, _=>0
    };
}

internal sealed record MemoryAlert(MemoryLevel Level, double Percent, double? Rate);

internal sealed class MemoryAlertTracker
{
    private DateTimeOffset? previousTime;
    private double? previousPercent;
    private DateTimeOffset since;
    private MemoryLevel pending, announced;

    internal void Reset()
    {
        previousTime=null; previousPercent=null; pending=announced=MemoryLevel.Normal;
    }

    internal MemoryAlert? Step(DateTimeOffset time, double? percent, bool uninterrupted, MemoryThresholds limits)
    {
        if(!uninterrupted || percent is null || previousTime is not null && time<=previousTime)
        {
            previousTime=null;
            previousPercent=null;
        }
        if(percent is not double value) return null;
        var level=limits.Level(value);
        if(level<announced && value>=limits.Boundary(announced)-2) level=announced;
        double? rate=previousTime is DateTimeOffset earlier && previousPercent is double p ?
            (value-p)/(time-earlier).TotalMinutes : null;
        if(previousTime is null || pending!=level)
        {
            since=time;
            pending=level;
        }
        previousTime=time;
        previousPercent=value;
        if(announced==pending || (time-since).TotalSeconds<limits.Duration) return null;
        announced=pending;
        return new MemoryAlert(announced,value,rate);
    }
}
