// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record LanMigrationRequest(NetworkPlan Plan, LocalLan Before, LocalLan After, string Device,
    IReadOnlyList<string> Dependencies);

internal static partial class LanMigrationModel
{
    [GeneratedRegex(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?:/\d{1,2})?(?![\d.])", RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();

    internal static LanMigrationRequest Build(NetworkConfig network, NetworkConfig dhcp, NetworkConfig firewall,
        string address, string mask, IReadOnlyList<string> dependencies, IEnumerable<(string Label, string Content)> policy)
    {
        var old = LocalLan.Read(network);
        if (old.Device != "br-lan")
            throw new InvalidDataException("Смена IPv4 доступна для опознанного моста br-lan.");
        var values = new Dictionary<string, string>(network.Values)
        {
            ["lan.ipaddr"] = NetworkInput.Ip4(address),
            ["lan.netmask"] = mask
        };
        var next = LocalLan.Read(network with { Values = values });
        if (!IsPrivate(next))
            throw new InvalidDataException("Используйте подсеть IPv4 целиком внутри диапазона 10/8, 172.16/12 или 192.168/16.");
        if (old.Address == next.Address && old.Mask == next.Mask)
            throw new InvalidDataException("IPv4 и маска LAN уже установлены.");

        CheckConfiguredNetworks(network, next);
        CheckDhcp(dhcp, old, next);
        foreach (var setting in firewall.Values.Where(pair => pair.Key.Contains('.')))
            CheckReferences(setting.Value, old, next, "правилах Firewall/NAT");
        foreach (var item in policy) CheckReferences(item.Content, old, next, item.Label);

        var edit = new NetworkEdit(network);
        if (network.Get("lan", "netmask") is null)
            edit.Set("lan", "ipaddr", FormattableString.Invariant($"{next.Address}/{next.Prefix}"));
        else
            edit.Set("lan", "ipaddr", next.Address).Set("lan", "netmask", next.Mask);
        return new(edit.Build($"Изменить IPv4 LAN с {old.Address}/{old.Prefix} на {next.Address}/{next.Prefix}?"),
            old, next, old.Device, dependencies);
    }

    internal static bool Usable(LocalLan lan, string address)
    {
        uint candidate = NetworkInput.IpNumber(address);
        uint router = NetworkInput.IpNumber(lan.Address);
        uint hostMask = uint.MaxValue >> lan.Prefix;
        uint offset = candidate & hostMask;
        return candidate != router && offset != 0 && offset != hostMask && (candidate & ~hostMask) == (router & ~hostMask);
    }

    private static bool IsPrivate(LocalLan lan) =>
        new[] { ("10.0.0.0", 8), ("172.16.0.0", 12), ("192.168.0.0", 16) }
            .Any(range => lan.Prefix >= range.Item2 && Overlaps(lan, NetworkInput.IpNumber(range.Item1), range.Item2));

    private static bool Overlaps(LocalLan lan, uint number, int prefix)
    {
        int common = Math.Min(lan.Prefix, prefix);
        return common == 0 || NetworkInput.IpNumber(lan.Address) >> (32 - common) == number >> (32 - common);
    }

    private static (uint Address, int Prefix) ParseRange(string text, string? mask = null)
    {
        string[] fields = text.Split('/');
        if (fields.Length > 2 || !IPAddress.TryParse(fields[0], out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != fields[0])
            throw new InvalidDataException("Не удалось проверить IPv4 другой подсети или маршрута.");
        uint number = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        int prefix = 32;
        if (fields.Length == 2 && (!int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix is < 0 or > 32))
            throw new InvalidDataException("Не удалось проверить префикс другой подсети или маршрута.");
        if (mask is null) return (number, prefix);
        if (fields.Length != 1 || !IPAddress.TryParse(mask, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork ||
            parsed.ToString() != mask)
            throw new InvalidDataException("Не удалось проверить маску другой подсети или маршрута.");
        uint bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(parsed.GetAddressBytes());
        uint host = ~bits;
        if ((host & (host + 1)) != 0) throw new InvalidDataException("Не удалось проверить маску другой подсети или маршрута.");
        return (number, System.Numerics.BitOperations.PopCount(bits));
    }

    private static void CheckConfiguredNetworks(NetworkConfig network, LocalLan next)
    {
        foreach (string section in network.Sections("interface").Where(section => section != "lan"))
        {
            string[] addresses = LocalNetworkSettings.Items(network.Get(section, "ipaddr"));
            string? mask = network.Get(section, "netmask");
            if (mask is not null && addresses.Length > 1)
                throw new InvalidDataException($"Несколько IPv4 с общей маской в интерфейсе {section}. Пересечения проверить не удалось.");
            foreach (string address in addresses)
                RequireDisjoint(ParseRange(address, mask), section);
        }
        foreach (string section in network.Sections("route"))
        {
            if (network.Get(section, "target") is not string target)
                throw new InvalidDataException($"Маршрут {section} без понятного назначения.");
            RequireDisjoint(ParseRange(target, network.Get(section, "netmask")), section);
        }

        void RequireDisjoint((uint Address, int Prefix) range, string name)
        {
            if (range.Prefix != 0 && Overlaps(next, range.Address, range.Prefix))
                throw new InvalidDataException($"Новая подсеть пересекается с сетевым интерфейсом или маршрутом {name}.");
        }
    }

    private static void CheckDhcp(NetworkConfig dhcp, LocalLan old, LocalLan next)
    {
        var scopes = dhcp.Sections("dhcp").Where(s => dhcp.Get(s, "interface") == "lan").ToArray();
        if (scopes.Length != 1 || dhcp.Sections("dnsmasq").Count() != 1 ||
            dhcp.Get(scopes[0], "instance") is not null)
            throw new InvalidDataException("Для проверки DHCP нужен один пул LAN и один экземпляр dnsmasq.");
        string scope = scopes[0];
        if (!LocalNetworkSettings.Flag(dhcp.Get(scope, "ignore")) &&
            LocalNetworkSettings.Flag(dhcp.Get(scope, "dynamicdhcp"), fallback: true))
            next.ValidatePool(dhcp.Get(scope, "start") ?? "100", dhcp.Get(scope, "limit") ?? "150",
                dhcp.Get(scope, "leasetime") ?? "12h");
        var reservations = new HashSet<string>(StringComparer.Ordinal);
        foreach (string host in dhcp.Sections("host"))
        {
            foreach (string value in LocalNetworkSettings.Items(dhcp.Get(host, "ip")))
            {
                if (!IPAddress.TryParse(value, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
                    throw new InvalidDataException($"Формат статической привязки DHCP {host} не поддерживается при смене LAN.");
                if (!reservations.Add(value) || value == next.Address || Usable(old, value) != Usable(next, value))
                    throw new InvalidDataException($"Проверьте статическую привязку DHCP {host} для IPv4 {value} перед сменой LAN.");
            }
        }
        foreach (var setting in dhcp.Values.Where(pair => pair.Key.Contains('.') && !pair.Key.EndsWith(".mac", StringComparison.Ordinal)))
            CheckReferences(setting.Value, old, next, "параметрах DHCP или DNS");
    }

    internal static void CheckReferences(string content, LocalLan old, LocalLan next, string label)
    {
        uint previous = NetworkInput.IpNumber(old.Address);
        uint current = NetworkInput.IpNumber(next.Address);
        foreach (Match match in AddressPattern().Matches(content))
        {
            if (!IPAddress.TryParse(match.Value.Split('/')[0], out var ip) || ip.GetAddressBytes()[0] == 0 && match.Value != "0.0.0.0/0")
                continue;
            var (candidate, prefix) = ParseRange(match.Value);
            if (prefix == 0) continue;
            bool touchesOld = Overlaps(old, candidate, prefix);
            bool touchesNew = Overlaps(next, candidate, prefix);
            bool narrowRisk = touchesOld && touchesNew && prefix >= Math.Min(old.Prefix, next.Prefix) &&
                ((old.Prefix != next.Prefix && prefix != 32) ||
                    (prefix == 32 && (candidate == previous || candidate == current) && previous != current));
            if (touchesOld != touchesNew || narrowRisk)
                throw new InvalidDataException($"Найдена зависимость от IPv4 LAN в {label}. Проверьте ссылку {match.Value}.");
        }
    }
}
