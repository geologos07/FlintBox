// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record TopologyRoam(string Mac, string Name, string From, string To,
    DateTimeOffset ObservedAt, string Sources);

internal sealed class TopologyHistory
{
    internal const string Flint = "Flint 2";
    internal const string MikroTik = "MikroTik AP";
    private const int Limit = 200;

    private sealed record Association(string At, DateTimeOffset LastSeen, string Name, string? Pending = null);
    private readonly Dictionary<string, Association> previous = new(StringComparer.Ordinal);
    private readonly List<TopologyRoam> events = [];
    private DateTimeOffset? lastPair;
    internal IReadOnlyList<TopologyRoam> Events => events;

    internal void BreakContinuity() { previous.Clear(); lastPair = null; }
    internal void Reset() { BreakContinuity(); events.Clear(); }

    // Receive only fresh pairs. Keep the prior association through a short gap or overlap,
    // but require a new independent pair to settle any switch.
    internal void ObservePair(IReadOnlyList<Client> flint, IReadOnlyList<Client> mikroTik,
        DateTimeOffset now, TimeSpan maxGap)
    {
        if (lastPair is { } time && (time >= now || now - time > maxGap))
            BreakContinuity();
        lastPair = now;

        var byFlint = Registered(flint, Flint);
        var byMikroTik = Registered(mikroTik, MikroTik);
        foreach (var mac in previous.Keys.ToArray())
        {
            var old = previous[mac];
            bool local = byFlint.TryGetValue(mac, out var fromFlint);
            bool remote = byMikroTik.TryGetValue(mac, out var fromMikroTik);
            if (now - old.LastSeen > maxGap)
                previous.Remove(mac);
            else if (local == remote || (local ? fromFlint : fromMikroTik) == null)
                previous[mac] = old with { Pending = null };
        }

        foreach (var mac in byFlint.Keys.Concat(byMikroTik.Keys).Distinct(StringComparer.Ordinal))
        {
            bool local = byFlint.TryGetValue(mac, out var fromFlint);
            bool remote = byMikroTik.TryGetValue(mac, out var fromMikroTik);
            if (local == remote || (local ? fromFlint : fromMikroTik) is not { } client) continue;
            var at = local ? Flint : MikroTik;
            if (!previous.TryGetValue(mac, out var old) || old.At == at)
            {
                previous[mac] = new(at, now, client.Name == "—" && old != null ? old.Name : client.Name);
                continue;
            }

            if (old.Pending != at)
            {
                previous[mac] = old with { Pending = at };
                continue;
            }

            var name = client.Name == "—" ? old.Name : client.Name;
            events.Insert(0, new(mac, name == "—" ? mac : name, old.At, at, now, "Flint iwinfo и RouterOS"));
            if (events.Count > Limit) events.RemoveAt(Limit);
            previous[mac] = new(at, now, name);
        }
    }

    private static Dictionary<string, Client?> Registered(IReadOnlyList<Client> rows, string accessPoint)
    {
        var result = new Dictionary<string, Client?>(StringComparer.Ordinal);
        foreach (var item in rows)
        {
            if (item.AccessPoint != accessPoint && item.AccessPoint != "Не определена") continue;
            if (!PhysicalAddress.TryParse(item.Mac, out var address) || address.GetAddressBytes().Length != 6) continue;
            var mac = string.Join(":", address.GetAddressBytes().Select(octet => octet.ToString("X2")));
            if (!result.TryAdd(mac, item.AccessPoint == accessPoint ? item : null))
                result[mac] = null;
        }
        return result;
    }
}

internal sealed record TopologyFeatures(string? Role, bool? Bluetooth, bool? Modem, bool? Display,
    string? LearnedPort, string? AgentIp, string? LanProto, string? WanProto)
{
    internal static TopologyFeatures Parse(string raw)
    {
        var values = TopologyWire.Read(raw, "topology-flint-end");
        var role = values.GetValueOrDefault("role");
        if (role is not ("Multi-AP-Controller-and-Agent" or "Multi-AP-Agent" or "Multi-AP-Controller" or "Not-Multi-AP"))
            role = null;
        string? learnedPort = values.GetValueOrDefault("learned-port");
        if (learnedPort is null || !Regex.IsMatch(learnedPort, @"\Alan[0-9]{1,3}\z"))
            learnedPort = null;
        string? agentIp = values.GetValueOrDefault("agent-ip");
        if (agentIp is null || !IPAddress.TryParse(agentIp, out var parsed) || parsed.ToString() != agentIp)
            learnedPort = agentIp = null;
        string? Protocol(string key) => values.GetValueOrDefault(key) switch
        {
            "static" => "Статический",
            "dhcp" => "DHCP",
            "dhcpv6" => "DHCPv6",
            "pppoe" => "PPPoE",
            "none" => "Не задан",
            "qmi" => "QMI",
            "mbim" => "MBIM",
            _ => null
        };
        return new(role, TopologyWire.Flag(values, "bluetooth"), TopologyWire.Flag(values, "modem"),
            TopologyWire.Flag(values, "display"), learnedPort, agentIp, Protocol("lan-proto"), Protocol("wan-proto"));
    }
}

internal sealed record TopologyAgent(string? Model, string? Firmware, string? Mesh,
    string? Port, string? Link, string? Rate, string? Duplex, ulong? RxErrors, ulong? TxErrors)
{
    internal static TopologyAgent Parse(string raw)
    {
        var values = TopologyWire.Read(raw, "topology-agent-end");
        string? RadioLabel(string key) => values.GetValueOrDefault(key) is { Length: >0 and <=70 } value &&
            Regex.IsMatch(value, key == "model" ? @"\A[A-Za-z0-9 .()+_^-]+\z" : @"\A[A-Za-z0-9 .()+_-]+\z")
                ? value : null;
        string? EnumValue(string key, params string[] allowed) =>
            values.TryGetValue(key, out string? value) && allowed.Contains(value) ? value : null;
        ulong? Counter(string key) => ulong.TryParse(values.GetValueOrDefault(key), NumberStyles.None,
            CultureInfo.InvariantCulture, out var value) ? value : null;
        string? port = RadioLabel("port");
        if (!EthernetSample.ValidPort(port)) port = null;
        var agent = new TopologyAgent(RadioLabel("model"), RadioLabel("firmware"), EnumValue("mesh",
            "wired-backhaul-connected", "wireless-backhaul-connected", "disconnected", "disabled",
            "not-connected", "searching", "connecting"),
            port, port is null ? null : EnumValue("link", "link-ok", "no-link"),
            port is null ? null : RadioLabel("rate"), port is null ? null : EnumValue("duplex", "true", "false"),
            port is null ? null : Counter("rx-errors"), port is null ? null : Counter("tx-errors"));
        if (agent is { Model: null, Firmware: null, Mesh: null, Port: null })
            throw new FormatException("MikroTik не вернул данные топологии.");
        return agent;
    }
}

internal static class TopologyWire
{
    internal static Dictionary<string, string> Read(string raw, string terminator)
    {
        if (raw.Length > 8192) throw new FormatException("Снимок топологии слишком велик.");
        var lines = raw.TrimEnd('\r', '\n').Split('\n');
        if (lines.Length > 48 || lines[^1].TrimEnd('\r') != terminator)
            throw new FormatException("Неполный ответ топологии.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines[..^1])
        {
            string row = line.TrimEnd('\r');
            int split = row.IndexOf('\t');
            if (split <= 0 || !values.TryAdd(row[..split], row[(split + 1)..]))
                throw new FormatException("Некорректное поле топологии.");
        }
        return values;
    }

    internal static bool? Flag(Dictionary<string, string> values, string key) =>
        values.GetValueOrDefault(key) switch { "yes" => true, "no" => false, _ => null };

    internal static string CounterText(EthernetReport report, string name, string source)
    {
        var counter = report.Counters.FirstOrDefault(x => x is { Role: "port" } && x.Source == source && x.Name == name);
        if (counter is null) return "нет данных";
        return counter.Total.ToString("N0", CultureInfo.CurrentCulture) +
            (counter.Delta is ulong delta ? $" (+{delta:N0} за интервал)" : " (исходный снимок)");
    }
}
