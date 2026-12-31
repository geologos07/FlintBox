// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record NetworkConfig(string Package, string Digest, IReadOnlyDictionary<string,string> Values)
{
    internal IEnumerable<string> Sections(string type) =>
        Values.Where(pair => !pair.Key.Contains('.') && pair.Value == type).Select(pair => pair.Key);

    internal string? Get(string section, string option) => Values.GetValueOrDefault($"{section}.{option}");
}

internal sealed record NetworkPlan(NetworkConfig Config, string Batch, string Description, bool Raw = false)
{
    internal Func<NetworkConfig, bool>? Verify { get; init; }
}

internal static partial class NetworkInput
{
    internal static readonly string[] Packages = ["gl-client", "dhcp", "wireless", "network", "firewall", "mwan3", "kmwan", "gl_timer", "oui-httpd", "glipv6", "system", "chrony", "flintbox-client-rules", "flintbox-wifi-schedule"];

    [GeneratedRegex(@"\A[A-Za-z0-9_]+\z")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\A@[A-Za-z0-9_-]+\[[0-9]{1,6}\]\z")]
    private static partial Regex AnonymousSection();

    internal static string Section(string value) =>
        value.Length is > 0 and <= 128 && (Identifier().IsMatch(value) || AnonymousSection().IsMatch(value))
            ? value : throw new InvalidDataException("Секция конфигурации не поддерживается.");

    internal static string Name(string value) =>
        value.Length is > 0 and <= 128 && Identifier().IsMatch(value)
            ? value : throw new InvalidDataException("Имя секции или параметра недопустимо.");

    internal static string Quote(string value)
    {
        if (value.Length > 1024 || value.Any(char.IsControl))
            throw new InvalidDataException("Недопустимое значение параметра.");
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    internal static string Mac(string input)
    {
        if (!Regex.IsMatch(input, @"\A(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\z"))
            throw new InvalidDataException("Проверьте MAC-адрес клиента.");
        string mac = input.ToUpperInvariant();
        if (mac is "00:00:00:00:00:00" or "FF:FF:FF:FF:FF:FF" ||
            (byte.Parse(mac[..2],NumberStyles.HexNumber,CultureInfo.InvariantCulture)&1)!=0)
            throw new InvalidDataException("Нужен индивидуальный MAC-адрес клиента.");
        return mac;
    }

    internal static string Ip4(string input)
    {
        if (!IPAddress.TryParse(input, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString()!=input || address.GetAddressBytes()[0] is 0 or 127 or >=224)
            throw new InvalidDataException("Проверьте IPv4-адрес.");
        return input;
    }

    internal static string Port(string input) =>
        ushort.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) && port > 0
            ? port.ToString(CultureInfo.InvariantCulture) : throw new InvalidDataException("Введите порт от 1 до 65535.");

    internal static uint IpNumber(string address) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(IPAddress.Parse(Ip4(address)).GetAddressBytes());

    internal static void RequireUnicastLanAddress(string input, string routerIp, string netmask)
    {
        uint address=IpNumber(input);
        uint router=IpNumber(routerIp);
        if (!IPAddress.TryParse(netmask,out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
            throw new InvalidDataException("Маска LAN недоступна.");
        uint mask=System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(parsed.GetAddressBytes());
        uint hostMask=~mask;
        if (hostMask<3 || mask==0 || (hostMask & (hostMask+1))!=0 || address==router ||
            (address & mask)!=(router & mask) || (address & hostMask)==0 || (address & hostMask)==hostMask)
            throw new InvalidDataException("Адрес должен быть свободным адресом узла текущей подсети LAN.");
    }
}

internal sealed class NetworkEdit(NetworkConfig config)
{
    private readonly StringBuilder batch = new();

    internal NetworkEdit Create(string name, string type)
    {
        string selected=NetworkInput.Name(name);
        if (config.Values.ContainsKey(selected))
            throw new InvalidDataException("Секция уже существует. Обновите снимок.");
        batch.AppendLine($"set {config.Package}.{selected}={NetworkInput.Name(type)}");
        return this;
    }

    internal NetworkEdit Set(string section, string option, string value)
    {
        batch.AppendLine($"set {Path(section,option)}={NetworkInput.Quote(value)}");
        return this;
    }

    internal NetworkEdit Add(string section, string option, string value)
    {
        batch.AppendLine($"add_list {Path(section,option)}={NetworkInput.Quote(value)}");
        return this;
    }

    internal NetworkEdit Delete(string section, string? option = null)
    {
        string name = NetworkInput.Section(section);
        string key = option is null ? name : $"{name}.{NetworkInput.Name(option)}";
        if (config.Values.ContainsKey(key)) batch.AppendLine($"delete {config.Package}.{key}");
        return this;
    }

    private string Path(string section, string option) =>
        $"{config.Package}.{NetworkInput.Section(section)}.{NetworkInput.Name(option)}";

    internal NetworkPlan Build(string description)
    {
        if (!NetworkInput.Packages.Contains(config.Package) || !Regex.IsMatch(config.Digest, @"\A[a-f0-9]{64}\z") ||
            batch.Length is 0 or > 16384)
            throw new InvalidDataException("План пуст, повреждён или слишком велик.");
        return new(config,batch.ToString().Replace("\r","",StringComparison.Ordinal),description);
    }
}

