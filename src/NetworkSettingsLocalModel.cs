// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record LocalLan(string Address, string Mask, int Prefix, string? Device)
{
    internal static LocalLan Read(NetworkConfig config)
    {
        if (config.Package != "network" || config.Values.GetValueOrDefault("lan") != "interface" ||
            config.Get("lan", "proto") != "static" || config.Get("lan", "ipaddr") is not string address)
            throw new InvalidDataException("Для этой операции нужен статический IPv4 интерфейса LAN.");
        string? mask = config.Get("lan", "netmask");
        string[] cidr = address.Split('/');
        if (cidr.Length == 2 && mask is null &&
            int.TryParse(cidr[1], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) && prefix is >= 1 and <= 30)
        {
            address = cidr[0];
            uint bits = uint.MaxValue << (32 - prefix);
            mask = FormattableString.Invariant($"{bits >> 24}.{bits >> 16 & 255}.{bits >> 8 & 255}.{bits & 255}");
        }
        if (mask is null || !IPAddress.TryParse(mask, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork ||
            parsed.ToString() != mask)
            throw new InvalidDataException("Маска единственной IPv4-подсети LAN недоступна.");
        uint hostMask = ~System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(parsed.GetAddressBytes());
        uint offset = NetworkInput.IpNumber(address) & hostMask;
        if (hostMask is < 3 or uint.MaxValue || (hostMask & (hostMask + 1)) != 0 || offset == 0 || offset == hostMask)
            throw new InvalidDataException("Проверьте текущий адрес LAN и маску подсети.");
        return new(address, mask, System.Numerics.BitOperations.PopCount(~hostMask),
            config.Get("lan", "device") ?? config.Get("lan", "ifname"));
    }

    internal void ValidatePool(string start, string count, string lease)
    {
        if (!uint.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out uint first) || first is < 1 or > 65534 ||
            !uint.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out uint size) || size is < 1 or > 65534 ||
            !Regex.IsMatch(lease, @"\A(?:[1-9][0-9]{0,5}[smhdw]|infinite)\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Проверьте границы пула и срок аренды, например 12h.");
        uint hostMask = uint.MaxValue >> Prefix;
        uint offset = NetworkInput.IpNumber(Address) & hostMask;
        uint last = first + size - 1;
        if (last >= hostMask || first <= offset && last >= offset)
            throw new InvalidDataException("Пул выходит за пределы подсети или включает адрес роутера.");
    }
}

internal static class LocalNetworkSettings
{
    internal static string[] Items(string? value) =>
        (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    internal static bool Flag(string? value, bool fallback = false) => value switch
    {
        null => fallback,
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => throw new InvalidDataException("Логический параметр UCI имеет неподдерживаемое значение.")
    };

    internal static string Hostname(string input)
    {
        string name = input.Trim();
        if (name.EndsWith('.')) name = name[..^1];
        if (name.Length is < 1 or > 253 ||
            name.Split('.').Any(label => !Regex.IsMatch(label, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)))
            throw new InvalidDataException("Укажите имя из латинских букв, цифр и дефисов. Дефис допустим внутри метки.");
        return name.ToLowerInvariant();
    }

    internal static string DnsAddress(string input)
    {
        if (!IPAddress.TryParse(input, out var address) || input.Contains('%') ||
            address.AddressFamily == AddressFamily.InterNetwork && (address.ToString() != input || address.GetAddressBytes()[0] is 0 or >= 224) ||
            address.AddressFamily == AddressFamily.InterNetworkV6 && (address.IsIPv6Multicast || address.IsIPv4MappedToIPv6) ||
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
            throw new InvalidDataException("Укажите один IPv4- или IPv6-адрес для локального имени.");
        return address.ToString();
    }

    internal static void ValidateUpstream(string entry)
    {
        if (entry.Length > 255) throw new InvalidDataException("Запись DNS-сервера слишком длинная.");
        string destination = entry;
        if (entry.StartsWith('/'))
        {
            string[] parts = entry.Split('/');
            if (parts.Length < 3) throw new InvalidDataException("Для отдельного домена используйте формат /домен/адрес.");
            foreach (string domain in parts[1..^1])
            {
                if (domain is "" or "#" or "*") continue;
                Hostname(domain.TrimStart('*', '.'));
            }
            destination = parts[^1];
            if (destination is "" or "#") return;
        }
        string[] fields = destination.Split('#');
        if (fields.Length is < 1 or > 2 || fields.Length == 2 && fields[1].Length == 0)
            throw new InvalidDataException("Укажите IP-адрес DNS-сервера с необязательным портом после #.");
        string[] zone = fields[0].Split('%');
        if (zone.Length > 2 || zone.Length == 2 && (!zone[0].Contains(':') ||
            !Regex.IsMatch(zone[1], @"\A[A-Za-z0-9_-]{1,15}\z")))
            throw new InvalidDataException("Укажите IPv6-адрес и имя его интерфейса после %.");
        DnsAddress(zone[0]);
        if (fields.Length == 2) NetworkInput.Port(fields[1]);
    }

    internal static bool SimpleReservation(NetworkConfig config, string section, string mac) =>
        config.Values.GetValueOrDefault(section) == "host" &&
        string.Equals(config.Get(section, "mac"), mac, StringComparison.OrdinalIgnoreCase) &&
        new[] { "duid", "hostid", "instance", "tag", "match_tag", "dhcp_option" }
            .All(option => config.Get(section, option) is null);

    internal static void RequireLanReservation(NetworkConfig config, string section, string mac, LocalLan lan)
    {
        if (!SimpleReservation(config, section, mac) || config.Get(section, "ip") is not string oldAddress)
            throw new InvalidDataException("Для изменения нужна привязка текущей сети LAN с одним MAC и одним IPv4.");
        NetworkInput.RequireUnicastLanAddress(oldAddress, lan.Address, lan.Mask);
    }

    internal static NetworkPlan Reservation(NetworkConfig dhcp, string mac, string address, string? name,
        string? section, LocalLan lan)
    {
        mac = NetworkInput.Mac(mac);
        address = NetworkInput.Ip4(address);
        NetworkInput.RequireUnicastLanAddress(address, lan.Address, lan.Mask);
        if (section is not null) RequireLanReservation(dhcp, section, mac, lan);
        if (dhcp.Sections("host").Any(other => other != section &&
            (Items(dhcp.Get(other, "ip")).Contains(address) ||
                Items(dhcp.Get(other, "mac")).Contains(mac, StringComparer.OrdinalIgnoreCase))))
            throw new InvalidDataException("Этот IPv4 или MAC уже указаны в другой привязке DHCP.");
        string target = section ?? "fbxreserve_" + mac.Replace(":", "", StringComparison.Ordinal).ToLowerInvariant();
        var edit = new NetworkEdit(dhcp);
        if (section is null) edit.Create(target, "host").Set(target, "mac", mac);
        if (name is not null)
        {
            if (string.IsNullOrWhiteSpace(name)) edit.Delete(target, "name");
            else edit.Set(target, "name", Hostname(name));
        }
        return edit.Set(target, "ip", address).Build($"Зарезервировать {address} для {mac}?");
    }

    internal static NetworkPlan DnsRecord(NetworkConfig config, string? section, string name, string address)
    {
        if (section is not null && !EditableDnsRecord(config, section))
            throw new InvalidDataException("Для изменения нужна локальная запись с одним именем и одним IP-адресом.");
        name = Hostname(name);
        address = DnsAddress(address.Trim());
        if (config.Sections("domain").Any(other => other != section &&
            string.Equals(config.Get(other, "name")?.TrimEnd('.'), name, StringComparison.OrdinalIgnoreCase) &&
            (!IPAddress.TryParse(config.Get(other, "ip"), out var otherAddress) ||
                otherAddress.AddressFamily == IPAddress.Parse(address).AddressFamily)))
            throw new InvalidDataException("Для этого имени уже есть локальная запись того же семейства IP.");
        var edit = new NetworkEdit(config);
        if (section is null)
        {
            section = "fbxdns_" + Guid.NewGuid().ToString("N");
            edit.Create(section, "domain");
        }
        return edit.Set(section, "name", name).Set(section, "ip", address).Build($"Сохранить локальную DNS-запись {name}?");
    }

    internal static bool EditableDnsRecord(NetworkConfig config, string section) =>
        config.Values.GetValueOrDefault(section) == "domain" && config.Get(section, "instance") is null &&
        Items(config.Get(section, "name")).Length == 1 && Items(config.Get(section, "ip")).Length == 1;

    internal static string? RadioBand(NetworkConfig config, string radio)
    {
        if (radio.StartsWith('@') || config.Values.GetValueOrDefault(radio) != "wifi-device") return null;
        string? configured = config.Get(radio, "band");
        if (config.Get(radio, "type") == "mac80211") return configured is "2g" or "5g" ? configured : null;
        if (config.Get(radio, "type") != "mtk") return null;
        return radio switch
        {
            "mt798611" when configured is null or "2g" => "2g",
            "mt798612" when configured is null or "5g" => "5g",
            _ => null
        };
    }

    internal static bool EditableAccessPoint(NetworkConfig config, string section)
    {
        if (config.Values.GetValueOrDefault(section) != "wifi-iface" || config.Get(section, "mode") != "ap" ||
            config.Get(section, "device") is not string radio || RadioBand(config, radio) is not string band)
            return false;
        string[] allowed = band == "2g" ? ["wifi2g", "guest2g", "iot2g"] : ["wifi5g", "guest5g", "iot5g"];
        return allowed.Contains(section, StringComparer.Ordinal) ||
            config.Get(radio, "type") == "mac80211" && section == "fbx_iot_" + radio && config.Get(section, "network") == "iot";
    }

    internal static bool CanSetApFlag(NetworkConfig config, string section, string option) =>
        config.Get(section, option) is not null ||
        config.Get(section, "device") is string radio && config.Get(radio, "type") == "mac80211";

    internal static NetworkPlan AccessPoint(NetworkConfig config, string section, string ssid, string password,
        string encryption, bool enabled, bool hidden, bool isolated, IReadOnlySet<string> confirmedSecurity)
    {
        if (!EditableAccessPoint(config, section))
            throw new InvalidDataException("Изменения доступны для опознанных пользовательских точек доступа Wi-Fi.");
        string current = config.Get(section, "encryption") ?? "none";
        bool changeSecurity = current != encryption;
        bool personal = encryption is "psk" or "psk2" or "psk-mixed" or "sae" or "sae-mixed" ||
            encryption.StartsWith("psk+", StringComparison.Ordinal) || encryption.StartsWith("psk2+", StringComparison.Ordinal) ||
            encryption.StartsWith("psk-mixed+", StringComparison.Ordinal);
        if (Encoding.UTF8.GetByteCount(ssid) is < 1 or > 32 || ssid.Any(char.IsControl))
            throw new InvalidDataException("SSID должен содержать от 1 до 32 байт и не включать управляющие символы.");
        if (changeSecurity && (!personal || !confirmedSecurity.Contains(encryption) || password.Length == 0))
            throw new InvalidDataException("Для поддерживаемого нового режима защиты введите новый пароль.");
        if (password.Length != 0 && (!personal || password.Length is < 8 or > 63 || password.Any(c => c is < ' ' or > '~')))
            throw new InvalidDataException("Пароль WPA Personal должен содержать от 8 до 63 печатных ASCII-символов.");
        var edit = new NetworkEdit(config).Set(section, "ssid", ssid).Set(section, "disabled", enabled ? "0" : "1");
        EditFlag("hidden", hidden);
        EditFlag("isolate", isolated);
        if (changeSecurity)
        {
            edit.Set(section, "encryption", encryption);
            if (encryption is "sae" or "sae-mixed") edit.Set(section, "ieee80211w", encryption == "sae" ? "2" : "1");
            else edit.Delete(section, "ieee80211w");
        }
        if (password.Length != 0) edit.Set(section, "key", password);
        return edit.Build($"Применить настройки точки Wi-Fi {ssid}?");

        void EditFlag(string option, bool value)
        {
            if (value == Flag(config.Get(section, option))) return;
            if (!CanSetApFlag(config, section, option))
                throw new InvalidDataException("Этот параметр отсутствует в конфигурации точки доступа.");
            edit.Set(section, option, value ? "1" : "0");
        }
    }
}
