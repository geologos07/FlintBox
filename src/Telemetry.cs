// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

public sealed record Snapshot(
    string Model, string Firmware, string Kernel, double Uptime, double? Cpu,
    double RamUsed, double RamTotal, double DiskUsed, double DiskTotal,
    bool Ipv6, string Wan, string Lan, string Ssid,
    IReadOnlyList<Link> Interfaces, IReadOnlyList<Client> Clients)
{
    internal bool FlintRegistrationsVerified { get; init; }
    internal DeviceCapabilities Capabilities { get; init; } = DeviceCapabilities.Unknown;
    public IReadOnlyDictionary<string, string> Aliases { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

public sealed record Link(
    string Name, string Status, string Address, double? Rx, double? Tx,
    long Received, long Sent);

public sealed record Client(
    string Name, string Ip, string Mac, string Status, string Band, string Signal,
    string Standard, int? Channel, int? FrequencyMHz, int? WidthMHz,
    double? RxMbps, double? TxMbps, bool RadioWidthOnly, string AccessPoint = "—")
{
    internal StationRadioMetrics? RadioMetrics { get; init; }
}

internal sealed record StationRadioMetrics(int? NoiseDbm, int? SnrDb, int? RxMcs, int? TxMcs,
    int? RxStreams, int? TxStreams, long? TxRetries, long? TxFailed);

public sealed class Telemetry
{
    private const string FlintAccessPoint = "Flint 2";
    private const string MikroTikAccessPoint = "MikroTik AP";
    private const string UnknownAccessPoint = "Не определена";

    private DeviceCapabilities capabilities = DeviceCapabilities.Unknown;
    private double? previousUptime;
    private (decimal Total, decimal Idle) previousCpu;
    private Dictionary<string, Link> previousLinks = new(StringComparer.Ordinal);
    private Dictionary<string, Client> previousStations = new();

    public Snapshot Parse(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var links = new Dictionary<string, Link>(StringComparer.Ordinal);
        var clients = new Dictionary<string, ClientObservation>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var radios = new Dictionary<string, Radio>();
        var stations = new Dictionary<string, ClientObservation>();
        using var reader = new StringReader(raw);
        while (reader.ReadLine() is { } line)
        {
            var separator = line.IndexOf(' ');
            if (separator <= 0)
                continue;

            var key = line[..separator];
            var value = line[(separator + 1)..].Trim();
            switch (key)
            {
                case "radio":
                    var fieldsRadio = Words(value);
                    if (fieldsRadio.Length == 4)
                        radios[fieldsRadio[0]] = new Radio(Positive(fieldsRadio[1]), Positive(fieldsRadio[2]), Positive(fieldsRadio[3]));
                    break;
                case "station":
                    ReadStation(value, clients, radios, stations);
                    break;
                case "link":
                    var link = ParseLink(value);
                    if (!links.TryAdd(link.Name, link))
                        throw new FormatException($"Duplicate interface '{link.Name}'.");
                    break;
                case "alias":
                    ReadAlias(aliases, value);
                    break;
                case "lease":
                case "neigh":
                case "wifi":
                    ReadClient(clients, key, value);
                    break;
                default:
                    fields[key] = value;
                    break;
            }
        }

        string Required(string key) =>
            fields.TryGetValue(key, out var value) && value.Length != 0
                ? value
                : throw new FormatException($"Missing telemetry field '{key}'.");

        var uptime = Number(Required("uptime"), "uptime");
        var cpuFields = Words(Required("cpu"));
        if (cpuFields.Length < 4)
            throw new FormatException("Incomplete CPU counters.");
        // Linux reports guest time within user/nice time. Count the first eight fields only.
        var counters = cpuFields.Take(8).Select(value => Counter(value, "cpu")).ToArray();
        decimal idle = counters[3] + (counters.Length > 4 ? (decimal)counters[4] : 0);
        decimal total = counters.Sum(value => (decimal)value);
        var elapsed = uptime - previousUptime;
        var cpuDelta = total - previousCpu.Total;
        var idleDelta = idle - previousCpu.Idle;
        double? cpu = elapsed > 0 && cpuDelta > 0 && idleDelta >= 0 && idleDelta <= cpuDelta
            ? (double)((cpuDelta - idleDelta) * 100 / cpuDelta)
            : null;

        var ram = ReadCapacity(Required("ram"), "ram");
        var disk = ReadCapacity(Required("disk"), "disk");
        var measuredLinks = links.Values.Select(link =>
        {
            if (elapsed is not > 0 || !previousLinks.TryGetValue(link.Name, out var previous))
                return link;

            return link with
            {
                Rx = Rate(link.Received, previous.Received, elapsed.Value),
                Tx = Rate(link.Sent, previous.Sent, elapsed.Value)
            };
        }).ToArray();

        var detected = DeviceCapabilities.Read(fields, capabilities);
        var snapshot = new Snapshot(
            Required("model"), Required("firmware"), detected.BoardKernel ?? Required("kernel"), uptime, cpu,
            (ram.Total - ram.Other) / 1024.0, ram.Total / 1024.0,
            disk.Other / 1024.0, disk.Total / 1024.0,
            Flag(Required("ipv6"), "ipv6"), detected.Wan ?? Required("wan"), detected.Lan ?? Required("lan"),
            Required("ssid"), measuredLinks, clients.Values
                .Select(client => client.ToClient())
                .Select(client => aliases.TryGetValue(client.Mac, out var alias)
                    ? client with { Name = alias } : client)
                .Select(c => elapsed > 0 && c.Band != "—" && c.Standard == "—"
                    && previousStations.TryGetValue(c.Mac, out var old)
                    && c.Band == old.Band && c.Channel == old.Channel
                    ? c with { Standard = old.Standard } : c)
                .OrderBy(client => client.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(client => client.Mac, StringComparer.Ordinal)
                .ToArray())
        {
            Capabilities = detected,
            FlintRegistrationsVerified = fields.GetValueOrDefault("topology_assoc_ra0") == "ok" &&
                fields.GetValueOrDefault("topology_assoc_rax0") == "ok",
            Aliases = aliases
        };

        capabilities = detected;
        previousUptime = uptime;
        previousCpu = (total, idle);
        previousLinks = links;
        previousStations = snapshot.Clients.Where(c => c.Band != "—").ToDictionary(c => c.Mac);
        return snapshot;
    }

    public static IReadOnlyList<Client> Merge(Snapshot? flint, IReadOnlyList<Client>? mikrotik, bool configured)
    {
        var clients = new Dictionary<string, Client>(StringComparer.Ordinal);
        if (flint is not null)
        {
            foreach (var client in flint.Clients)
            {
                var mac = NormalizeMac(client.Mac);
                if (mac is null) continue;

                var registered = client.AccessPoint == FlintAccessPoint;
                var accessPoint = registered ? FlintAccessPoint
                    : configured && mikrotik is null ? UnknownAccessPoint : "—";
                clients[mac] = client with { Mac = mac, AccessPoint = accessPoint };
            }
        }

        if (configured && mikrotik is not null)
        {
            foreach (var station in mikrotik)
            {
                var mac = NormalizeMac(station.Mac);
                if (mac is null) continue;

                clients.TryGetValue(mac, out var local);
                var client = station with
                {
                    Mac = mac,
                    Name = local?.Name is { } name && name != "—" ? name : station.Name,
                    Ip = local?.Ip is { } ip && ip != "—" ? ip : station.Ip,
                    AccessPoint = MikroTikAccessPoint
                };
                if (local?.AccessPoint == FlintAccessPoint || station.AccessPoint == UnknownAccessPoint)
                {
                    client = client with
                    {
                        AccessPoint = UnknownAccessPoint,
                        Band = "—",
                        Signal = "—",
                        Standard = "—",
                        Channel = null,
                        FrequencyMHz = null,
                        WidthMHz = null,
                        RxMbps = null,
                        TxMbps = null,
                        RadioMetrics = null,
                        RadioWidthOnly = false
                    };
                }

                clients[mac] = client;
            }
        }

        return clients.Values
            .Select(client => flint?.Aliases.TryGetValue(client.Mac, out var alias) == true
                ? client with { Name = alias } : client)
            .OrderBy(client => client.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(client => client.Mac, StringComparer.Ordinal)
            .ToArray();
    }

    private static void ReadAlias(Dictionary<string, string> aliases, string value)
    {
        var parts = Words(value);
        if (parts.Length != 2 || NormalizeMac(parts[0]) is not { } mac)
            return;

        string alias;
        try
        {
            alias = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
        }
        catch (FormatException)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(alias))
            aliases[mac] = alias;
    }

    private static string? NormalizeMac(string mac)
    {
        if (!PhysicalAddress.TryParse(mac, out var address) || address.GetAddressBytes() is not { Length: 6 } octets)
            return null;

        return string.Join(":", octets.Select(octet => octet.ToString("X2")));
    }

    private static Link ParseLink(string value)
    {
        var parts = Words(value);
        if (parts.Length != 5)
            throw new FormatException("Invalid interface telemetry.");
        return new Link(parts[0], parts[1], parts[2], null, null,
            Counter(parts[3], "RX"), Counter(parts[4], "TX"));
    }

    private sealed record Radio(int? Channel, int? Frequency, int? Width);
    private static int? Positive(string s) => int.TryParse(s, out int n) && n > 0 ? n : null;

    // iwinfo prints the station header and then independent RX/TX lines.
    // A legacy control frame in one direction must not mask HE/VHT in the other.
    private static void ReadStation(string value, Dictionary<string,ClientObservation> clients,
        Dictionary<string,Radio> radios, Dictionary<string,ClientObservation> stations)
    {
        var fields = Words(value);
        if (fields.Length < 2) return;
        var iface = fields[0];
        if (fields[1] is "RX:" or "TX:")
        {
            if (!stations.TryGetValue(iface, out var current)) return;
            var rate = Regex.Match(value, @"\b([0-9]+(?:\.[0-9]+)?)\s+MBit/s\b", RegexOptions.IgnoreCase);
            if (double.TryParse(rate.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mbps)
                && double.IsFinite(mbps) && mbps > 0)
            {
                if (fields[1] == "RX:") current.Rx = mbps;
                else current.Tx = mbps;
            }
            var modulation = Regex.Match(value, @"(?<![\w-])(?:(EHT|HE|VHT|HT)-)?MCS\s+(\d+)\b");
            int generation = modulation.Success ? modulation.Groups[1].Value switch
            {
                "EHT" => 7, "HE" => 6, "VHT" => 5, _ => 4
            } : 0;
            current.Generation = Math.Max(current.Generation, generation);
            int mcsLimit = generation switch { 7 => 15, 6 => 11, 5 => 9, _ => 76 };
            int? mcs = int.TryParse(modulation.Groups[2].Value, out int index) && index >= 0 && index <= mcsLimit
                ? index : null;
            var streams = Regex.Match(value, @"(?<![\w-])(?:(?:EHT|HE|VHT|HT)-)?NSS\s+(\d+)\b");
            int? nss = int.TryParse(streams.Groups[1].Value, out int streamCount) && streamCount is >= 1 and <= 16
                ? streamCount : null;
            if (fields[1] == "RX:")
            {
                current.RxMcs = mcs;
                current.RxStreams = nss;
            }
            else
            {
                current.TxMcs = mcs;
                current.TxStreams = nss;
                current.TxRetries = OptionalCounter(value, @"\bretries:\s*(\d+)\b");
                current.TxFailed = OptionalCounter(value, @"\bfailed:\s*(\d+)\b");
            }
            var width = Regex.Match(value, @"\b(20|40|80|160|320)\s*MHz\b");
            if (width.Success) current.StationWidth = Math.Max(current.StationWidth ?? 0, int.Parse(width.Groups[1].Value));
            return;
        }
        stations.Remove(iface);
        if (NormalizeMac(fields[1]) is not { } key) return;
        if(!clients.TryGetValue(key,out var station)) clients[key]=station=new ClientObservation(key);
        stations[iface]=station;
        station.Band=iface.StartsWith("rax",StringComparison.Ordinal)?"5":"2.4";
        station.Radio=radios.GetValueOrDefault(iface);
        station.Signal=fields.Length>=4 && fields[3]=="dBm" && int.TryParse(fields[2],out int dbm) && dbm is <0 and >=-127 ? fields[2] : null;
        station.Noise = fields.Length >= 7 && fields[4] == "/" && fields[6] == "dBm" &&
            int.TryParse(fields[5], out int noise) && noise is >= -140 and < 0 ? noise : null;
        station.RxMcs = station.TxMcs = station.RxStreams = station.TxStreams = null;
        station.TxRetries = station.TxFailed = null;
        station.Rx=station.Tx=null;
        station.Generation=0;
        station.StationWidth=null;
    }

    private static long? OptionalCounter(string line, string pattern) =>
        long.TryParse(Regex.Match(line, pattern, RegexOptions.IgnoreCase).Groups[1].Value,
            NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;

    private static void ReadClient(
        Dictionary<string, ClientObservation> clients, string key, string value)
    {
        var parts = value.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return;
        if (NormalizeMac(key == "wifi" ? parts[0] : parts[1]) is not { } mac)
            return;
        if (key != "wifi" && (!IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork))
            return;

        if (!clients.TryGetValue(mac, out var client))
        {
            client = new ClientObservation(mac);
            clients.Add(mac, client);
        }

        var detail = parts.Length == 3 ? parts[2] : "-";
        switch (key)
        {
            case "lease":
                client.LeaseIp = parts[0];
                if (detail is not ("-" or "*"))
                    client.Name = detail;
                break;
            case "neigh":
                var state = detail.ToUpperInvariant();
                if (state == "REACHABLE" || client.Neighbor != "REACHABLE")
                {
                    client.NeighborIp = parts[0];
                    client.Neighbor = state;
                }
                break;
            case "wifi":
                client.Band = parts[1];
                client.Signal = detail;
                break;
        }
    }

    private static (long Total, long Other) ReadCapacity(string value, string key)
    {
        var words = Words(value);
        if (words.Length != 2)
            throw new FormatException($"Invalid telemetry field '{key}'.");
        var total = Counter(words[0], key);
        var other = Counter(words[1], key);
        if (total == 0 || other > total)
            throw new FormatException($"Invalid telemetry capacity '{key}'.");
        return (total, other);
    }

    private static bool Flag(string value, string key) => value switch
    {
        "0" => false,
        "1" => true,
        _ => throw new FormatException($"Invalid telemetry flag '{key}'.")
    };

    private static string[] Words(string value) =>
        value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static long Counter(string value, string key) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var counter)
            ? counter
            : throw new FormatException($"Invalid counter '{key}'.");

    private static double Number(string value, string key) =>
        double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number) && number >= 0
            ? number
            : throw new FormatException($"Invalid telemetry number '{key}'.");

    private static double? Rate(long current, long old, double seconds) =>
        current >= old ? (current - old) / seconds : null;

    private sealed class ClientObservation(string mac)
    {
        public string? Name { get; set; }
        public string? LeaseIp { get; set; }
        public string? NeighborIp { get; set; }
        public string? Neighbor { get; set; }
        public string? Band { get; set; }
        public string? Signal { get; set; }
        public Radio? Radio { get; set; }
        public int Generation { get; set; }
        public int? StationWidth { get; set; }
        public double? Rx { get; set; }
        public double? Tx { get; set; }
        public int? Noise, RxMcs, TxMcs, RxStreams, TxStreams;
        public long? TxRetries, TxFailed;

        public Client ToClient()
        {
            var ip = Neighbor == "REACHABLE" ? NeighborIp : LeaseIp ?? NeighborIp;
            var status = Band is not null ? "Подключён по Wi-Fi"
                : Neighbor == "REACHABLE" ? "В сети"
                : Neighbor is "STALE" or "DELAY" or "PROBE" ? "Сосед"
                : LeaseIp is not null ? "Только DHCP"
                : "Не подтверждён";

            int? snr = Noise is int floor && int.TryParse(Signal, out int dbm) && dbm >= floor ? dbm - floor : null;
            return new Client(Name ?? "—", ip ?? "—", mac, status, Band ?? "—", Signal ?? "—",
                Generation>0 ? $"Wi-Fi {Generation}" : "—", Radio?.Channel, Radio?.Frequency,
                StationWidth ?? Radio?.Width, Rx, Tx, StationWidth==null && Radio?.Width!=null,
                Band is not null ? FlintAccessPoint : "—")
            {
                RadioMetrics = Noise is null && RxMcs is null && TxMcs is null && RxStreams is null &&
                    TxStreams is null && TxRetries is null && TxFailed is null ? null :
                    new(Noise, snr, RxMcs, TxMcs, RxStreams, TxStreams, TxRetries, TxFailed)
            };
        }
    }
}
