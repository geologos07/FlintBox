// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;
public sealed partial class Router
{
    internal static async Task<(long,long,double,double)> MeasureClient(Profile p,string? password,string ip,CancellationToken token)
    {
        if(!System.Net.IPAddress.TryParse(ip,out var parsed)||parsed.ToString()!=ip||ip.Contains('%'))throw new ArgumentException();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);limit.CancelAfter(TimeSpan.FromSeconds(15));
        const string probe="""
        readset(){
          awk -v ip="$1" '{
            split("",f);ns=0;nb=0;key=$3
            for(i=1;i<=NF;i++){
              if($i~/^src=/)ns++
              if(ns==1 && $i~/^(src|dst|sport|dport)=/)key=key"_"$i
              if(ns==1 && $i=="src="ip)f[0]=1
              if($i~/^bytes=/)f[++nb]=substr($i,7)
            }
            if(f[0] && nb==2)print key,f[1],f[2]
          }' /proc/net/nf_conntrack
        }
        readset "$1"; echo next; sleep 2; readset "$1"
        """;
        var (connection,value)=await Connect(p,password,limit.Token,null,null,async(r,ct)=>{
            var s=r.process;await s.StandardInput.WriteAsync(probe.AsMemory(),ct);s.StandardInput.Close();
            Dictionary<string,(long tx,long rx)> first=new();bool second=false;long rx=0,tx=0,dx=0,dy=0;int common=0;
            while(await s.StandardOutput.ReadLineAsync(ct) is string line){
                if(line=="next"){second=true;continue;}
                var f=line.Split(' ');if(f.Length!=3||!long.TryParse(f[1],out var a)||!long.TryParse(f[2],out var b))continue;
                if(!second)first[f[0]]=(a,b);
                else {rx+=b;tx+=a;if(first.TryGetValue(f[0],out var v)&&a>=v.tx&&b>=v.rx){dx+=b-v.rx;dy+=a-v.tx;common++;}}
            }
            if(common==0)throw new System.IO.IOException();
            return (rx,tx,dx/2d,dy/2d);
        },"sh","-s","--",ip);
        using(connection)return value;
    }
}
