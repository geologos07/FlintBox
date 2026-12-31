// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text;

namespace FlintBox;

internal sealed record ClientAccessRule(string Mac, string? Ip, string Access, int Upload, int Download);
internal sealed record ClientAccessProfile(string Lan, bool AllowOnly, IReadOnlyList<ClientAccessRule> Rules)
{
    internal static ClientAccessProfile Parse(string source,string lan)
    {
        if(source.Length==0) return new(lan,false,[]);
        var header=source.Split('\n',StringSplitOptions.RemoveEmptyEntries);
        if (header.Length<5 || header[0]!="# FlintBox clients 1" || !header[1].StartsWith("# LAN ",StringComparison.Ordinal) ||
            header[2] is not ("# allow-only yes" or "# allow-only no"))
            throw new InvalidDataException("Существующий файл правил не принадлежит FlintBox.");
        var rules=new List<ClientAccessRule>();
        foreach(var line in header.Skip(3).TakeWhile(line=>line.StartsWith("# client ",StringComparison.Ordinal)))
        {
            var fields=line.Split(' ');
            if (fields.Length!=7 || fields[4] is not ("normal" or "allow" or "block") ||
                !int.TryParse(fields[5],NumberStyles.None,CultureInfo.InvariantCulture,out int upload) ||
                !int.TryParse(fields[6],NumberStyles.None,CultureInfo.InvariantCulture,out int download))
                throw new InvalidDataException("Файл правил FlintBox повреждён.");
            rules.Add(new(NetworkInput.Mac(fields[2]),fields[3]=="-"?null:NetworkInput.Ip4(fields[3]),fields[4],upload,download));
        }
        var result=new ClientAccessProfile(header[1][6..],header[2].EndsWith("yes",StringComparison.Ordinal),rules);
        if (result.Render()!=source || result.Lan!=lan)
            throw new InvalidDataException("Файл правил изменён вручную или относится к другой подсети LAN.");
        return result;
    }

    internal string Render()
    {
        var builder=new StringBuilder("# FlintBox clients 1\n");
        var parts=Lan.Split('/');
        if(parts.Length!=2 || !int.TryParse(parts[1],out int bits) || bits is <1 or >30 ||
            (NetworkInput.IpNumber(parts[0]) & (uint.MaxValue>>bits))!=0 || Rules.Count>128 ||
            Rules.Select(rule=>rule.Mac).Distinct(StringComparer.Ordinal).Count()!=Rules.Count ||
            Rules.Where(rule=>rule.Download>0).GroupBy(rule=>rule.Ip).Any(group=>group.Count()>1) ||
            AllowOnly && !Rules.Any(rule=>rule.Access=="allow"))
            throw new InvalidDataException("Проверьте подсеть LAN, список устройств и ограничения.");
        builder.Append("# LAN ").Append(Lan).Append('\n').Append("# allow-only ").AppendLine(AllowOnly?"yes":"no");
        foreach(var item in Rules.OrderBy(item=>item.Mac,StringComparer.Ordinal))
        {
            if(NetworkInput.Mac(item.Mac)!=item.Mac || item.Access is not ("normal" or "allow" or "block") ||
                item.Upload is <0 or >1000000 || item.Download is <0 or >1000000 || item.Download>0 && item.Ip is null)
                throw new InvalidDataException("Некорректное правило клиента.");
            if(item.Ip is string address) NetworkInput.Ip4(address);
            builder.AppendLine(FormattableString.Invariant($"# client {item.Mac} {item.Ip??"-"} {item.Access} {item.Upload} {item.Download}"));
        }
        builder.AppendLine("chain flintbox_client_ingress {")
            .AppendLine("    type filter hook prerouting priority -151; policy accept;");
        string filter=$"    iifname \"br-lan\" ip daddr != {Lan} fib daddr type != local";
        foreach(var item in Rules.OrderBy(item=>item.Mac,StringComparer.Ordinal))
        {
            string identity=filter+" ether saddr "+item.Mac.ToLowerInvariant();
            if(item.Access=="block") builder.Append(identity).AppendLine(" counter drop");
            else if(item.Upload>0)
                builder.AppendLine(FormattableString.Invariant($"{identity} limit rate over {item.Upload} kbytes/second counter drop"));
        }
        if(AllowOnly)
        {
            foreach(var item in Rules.Where(item=>item.Access=="allow").OrderBy(item=>item.Mac,StringComparer.Ordinal))
                builder.Append(filter).Append(" ether saddr ").Append(item.Mac.ToLowerInvariant()).AppendLine(" return");
            builder.Append(filter).AppendLine(" counter drop");
        }
        builder.AppendLine("}").AppendLine("chain flintbox_client_egress {")
            .AppendLine("    type filter hook postrouting priority -1; policy accept;");
        foreach(var item in Rules.Where(item=>item.Download>0 && item.Access!="block").OrderBy(item=>item.Mac,StringComparer.Ordinal))
            builder.AppendLine(FormattableString.Invariant($"    oifname \"br-lan\" ip saddr != {Lan} ip daddr {item.Ip} limit rate over {item.Download} kbytes/second counter drop"));
        builder.AppendLine("}");
        return builder.ToString().Replace("\r","",StringComparison.Ordinal);
    }

    internal static string NetworkCidr(string address,string netmask)
    {
        uint addressNumber=NetworkInput.IpNumber(address);
        if(!System.Net.IPAddress.TryParse(netmask,out var parsed) || parsed.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork)
            throw new InvalidDataException("Маска локальной сети недоступна.");
        uint mask=System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(parsed.GetAddressBytes());
        uint hostMask=~mask;
        if(mask==0 || hostMask<3 || (hostMask & (hostMask+1))!=0)
            throw new InvalidDataException("Маска локальной сети не поддерживается.");
        byte[] bytes=new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes,addressNumber&mask);
        return new System.Net.IPAddress(bytes)+"/"+System.Numerics.BitOperations.PopCount(mask);
    }
}

