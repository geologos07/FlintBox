// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record EthernetInterface(
    string Name, int Index, string? OperState = null, bool? Carrier = null,
    int? SpeedMbps = null, string? Duplex = null);

internal sealed record EthernetObservation(
    DateTimeOffset Start, DateTimeOffset End, ulong? Ieee1905, ulong? Lldp, bool? LinkImpaired);

internal sealed record EthernetCounter(
    string Role, string Source, string Name, ulong Total, ulong? Delta, double? PerSecond);

internal sealed record EthernetSample(
    string Port, DateTimeOffset Time, string? Boot, double? UptimeSeconds,
    IReadOnlyDictionary<string, EthernetInterface> Interfaces,
    IReadOnlyDictionary<(string Role, string Source), bool> Sources,
    IReadOnlyDictionary<(string Role, string Source, string Name), ulong> Counters)
{
    internal static bool ValidPort(string? port) =>
        port is not null && port is not ("." or "..") &&
        Regex.IsMatch(port, @"\A[A-Za-z0-9._+][A-Za-z0-9._+-]{0,14}\z");

    internal static EthernetSample Parse(string raw, string port, DateTimeOffset now)
    {
        if (!ValidPort(port)) throw new ArgumentException("Недопустимое имя интерфейса.", nameof(port));

        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToArray();
        if (lines.Length < 3 || lines[0] != $"ethernet {port}" || lines[^1] != "ethernet-end")
            throw new FormatException("Неполный ответ диагностики Ethernet.");

        var interfaces = new Dictionary<string, EthernetInterface>(StringComparer.Ordinal);
        var links = new Dictionary<(string Role, string Field), string>();
        var counters = new Dictionary<(string Role, string Source, string Name), ulong>();
        var ambiguous = new HashSet<(string Role, string Source, string Name)>();
        var sources = new Dictionary<(string Role, string Source), bool>();
        string? boot = null;
        double? uptime = null;
        foreach (var line in lines.Skip(1).SkipLast(1))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            var role = fields[1];
            switch (fields[0])
            {
                case "epoch" when fields.Length == 2 && long.TryParse(fields[1], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var epoch) && epoch is > 0 and < 253402214400:
                    now = DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime();
                    break;
                case "boot" when fields.Length == 2 && Guid.TryParse(fields[1], out var id):
                    boot = id.ToString("N");
                    break;
                case "uptime" when fields.Length == 2 &&
                    double.TryParse(fields[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) &&
                    double.IsFinite(seconds):
                    uptime = seconds;
                    break;
                case "iface" when fields.Length == 4 && IsRole(role) && ValidPort(fields[2]) &&
                    int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index > 0:
                    if (!interfaces.TryAdd(role, new(fields[2], index)))
                        throw new FormatException("Повторная запись интерфейса Ethernet.");
                    break;
                case "link" when fields.Length == 4 && IsRole(role):
                    links.TryAdd((role, fields[2]), fields[3]);
                    break;
                case "source" when fields.Length == 4 && IsRole(role) && IsSource(fields[2]) &&
                    fields[3] is "available" or "unavailable":
                    sources.TryAdd((role, fields[2]), fields[3] == "available");
                    break;
                case "counter" when fields.Length == 5 && IsRole(role) && IsSource(fields[2]) &&
                    Regex.IsMatch(fields[3], @"\A[A-Za-z0-9_.:+-]{1,128}\z") &&
                    ulong.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var total):
                    var key = (role, fields[2], fields[3]);
                    if (!counters.TryAdd(key, total)) ambiguous.Add(key);
                    break;
            }
        }

        if (!interfaces.TryGetValue("port", out var selected) || selected.Name != port)
            throw new FormatException("Интерфейс отсутствует в ответе диагностики Ethernet.");

        foreach (var (role, current) in interfaces.ToArray())
        {
            var operState = links.GetValueOrDefault((role, "operstate"));
            var duplex = links.GetValueOrDefault((role, "duplex"));
            int? speed = int.TryParse(links.GetValueOrDefault((role, "speed")), NumberStyles.None,
                CultureInfo.InvariantCulture, out int mbps) && mbps > 0 ? mbps : null;
            interfaces[role] = current with
            {
                OperState = operState is "up" or "down" or "unknown" or "dormant" or "lowerlayerdown" or "testing" or "notpresent"
                    ? operState : null,
                Carrier = links.GetValueOrDefault((role, "carrier")) switch { "1" => true, "0" => false, _ => null },
                SpeedMbps = speed,
                Duplex = duplex?.ToLowerInvariant() switch { "full" => "full", "half" => "half", _ => null }
            };
        }

        foreach (var key in counters.Keys.ToArray())
        {
            if (ambiguous.Contains(key) || !interfaces.ContainsKey(key.Role) ||
                !sources.GetValueOrDefault((key.Role, key.Source), true))
                counters.Remove(key);
            else
                sources.TryAdd((key.Role, key.Source), true);
        }

        return new(port, now, boot, uptime, interfaces, sources, counters);
    }

    private static bool IsRole(string role) => role is "port" or "parent" or "bridge";
    private static bool IsSource(string source) => source is "linux" or "driver" or "queue";
}

internal sealed record EthernetReport(
    double? IntervalSeconds, IReadOnlyList<EthernetCounter> Counters,
    IReadOnlyList<string> LinkChanges, string Finding, bool Warning, bool NewBaseline)
{
    internal static EthernetReport Compare(
        EthernetSample? previous, EthernetSample current, EthernetObservation? observation = null)
    {
        bool comparable = previous is not null && previous.Port == current.Port &&
            current.Boot is not null && current.Boot == previous.Boot &&
            current.UptimeSeconds is double uptime && previous.UptimeSeconds is double oldUptime &&
            uptime > oldUptime && SameInterface(previous, current, "port");
        double? interval = comparable ? current.UptimeSeconds!.Value - previous!.UptimeSeconds!.Value : null;
        var counters = new List<EthernetCounter>();
        bool newBaseline = !comparable;

        foreach (var (key, total) in current.Counters)
        {
            ulong? delta = null;
            if (comparable && SameInterface(previous!, current, key.Role) &&
                previous!.Counters.TryGetValue(key, out var old))
            {
                if (total >= old) delta = total - old;
                else newBaseline = true;
            }
            counters.Add(new(key.Role, key.Source, key.Name, total, delta, delta / interval));
        }

        var changes = new List<string>();
        bool linkFault = false;
        if (comparable)
        {
            foreach (var role in new[] { "port", "parent", "bridge" })
            {
                var before = previous!.Interfaces.GetValueOrDefault(role);
                var after = current.Interfaces.GetValueOrDefault(role);
                if (!SameInterface(previous, current, role))
                {
                    if (before is not null || after is not null)
                    {
                        changes.Add($"Связь интерфейсов: {before?.Name ?? "—"} → {after?.Name ?? "—"}");
                        newBaseline = true;
                    }
                    continue;
                }

                string name = after!.Name;
                if (before!.OperState is { } oldState && after.OperState is { } state && oldState != state)
                {
                    changes.Add($"{name}: состояние {oldState} → {state}");
                    linkFault |= oldState == "up" && state is "down" or "lowerlayerdown";
                }
                if (before.Carrier is bool oldCarrier && after.Carrier is bool carrier && oldCarrier != carrier)
                {
                    changes.Add($"{name}: сигнал линии {(carrier ? "появился" : "пропал")}");
                    linkFault |= !carrier;
                }
                if (before.SpeedMbps is int oldSpeed && after.SpeedMbps is int speed && oldSpeed != speed)
                {
                    changes.Add($"{name}: скорость {oldSpeed} → {speed} Мбит/с");
                    linkFault |= speed < oldSpeed;
                }
                if (before.Duplex is { } oldDuplex && after.Duplex is { } duplex && oldDuplex != duplex)
                {
                    changes.Add($"{name}: дуплекс {oldDuplex} → {duplex}");
                    linkFault |= duplex == "half";
                }
                var carrierChanges = counters.FirstOrDefault(x =>
                    x.Role == role && x.Source == "linux" && x.Name == "carrier_changes")?.Delta;
                var carrierDown = counters.FirstOrDefault(x =>
                    x.Role == role && x.Source == "linux" && x.Name == "carrier_down_count")?.Delta;
                if (carrierChanges is > 0) changes.Add($"{name}: изменений сигнала линии +{carrierChanges}");
                linkFault |= carrierDown is > 0 || carrierChanges is > 0;
            }
        }

        bool observed = comparable && observation is not null &&
            observation.Start == previous!.Time && observation.End == current.Time;
        bool impaired = observed && observation!.LinkImpaired == true;
        bool lineDown = current.Interfaces.Values.Any(x =>
            x.Carrier == false || x.OperState is "down" or "lowerlayerdown" or "notpresent");
        ulong? dropped = Delta(counters, "port", "linux", "rx_dropped");
        var crc = counters.Where(IsCrc).ToArray();
        var driverCrc = crc.Where(x => x.Source == "driver").ToArray();
        var driverDrops = counters.Where(x => x.Source == "driver" && DriverName(x.Name) is "rxdrop" or "rxdropped" or "rxdrops").ToArray();
        var ingressDrops = counters.Where(x => x.Source == "driver" && DriverName(x.Name) is "rxingressdrop" or "rxingressdrops" or "rxingressdropped").ToArray();
        var otherErrors = counters.Where(x =>
            x.Source == "linux" && (x.Name.EndsWith("_errors", StringComparison.Ordinal) ||
            x.Name == "tx_dropped" || x.Role != "port" && x.Name == "rx_dropped") ||
            x.Source == "queue" && x.Name.EndsWith(":dropped", StringComparison.Ordinal) ||
            x.Source == "driver" && DriverName(x.Name).StartsWith("rx", StringComparison.Ordinal) &&
            (DriverName(x.Name).Contains("drop", StringComparison.Ordinal) ||
            DriverName(x.Name).Contains("err", StringComparison.Ordinal))).ToArray();
        bool errorsGrowing = otherErrors.Any(x => x.Delta is > 0);
        bool crcGrowing = crc.Any(x => x.Delta is > 0);

        if (linkFault || (impaired || lineDown) && (dropped is > 0 || errorsGrowing) ||
            crcGrowing && (dropped is > 0 || impaired))
            return new(interval, counters, changes, "Есть признаки ухудшения связи", true, newBaseline);
        if (crcGrowing || errorsGrowing)
            return new(interval, counters, changes, "Растут счётчики ошибок или потерь", false, newBaseline);
        if (dropped == 0)
            return new(interval, counters, changes, "RX Dropped не увеличился", false, newBaseline);
        if (dropped is > 0 && observed && observation!.LinkImpaired == false && !lineDown && !newBaseline &&
            previous!.Interfaces["port"] is { Carrier: true, OperState: "up" } &&
            current.Interfaces["port"] is { Carrier: true, OperState: "up" } &&
            observation!.Ieee1905 is ulong ieee && observation.Lldp is ulong lldp &&
            ieee <= dropped.Value && lldp == dropped.Value - ieee &&
            KnownZero(driverCrc) && KnownZero(driverDrops) && KnownZero(ingressDrops) &&
            Delta(counters, "parent", "linux", "rx_errors") == 0 &&
            Delta(counters, "bridge", "linux", "rx_errors") == 0)
            return new(interval, counters, changes, "Возможен служебный трафик", false, newBaseline);
        return new(interval, counters, changes, "Причина не определена", false, newBaseline);
    }

    private static bool SameInterface(EthernetSample previous, EthernetSample current, string role) =>
        previous.Interfaces.TryGetValue(role, out var before) && current.Interfaces.TryGetValue(role, out var after) &&
        before.Name == after.Name && before.Index == after.Index;

    private static ulong? Delta(IEnumerable<EthernetCounter> counters, string role, string source, string name) =>
        counters.FirstOrDefault(x => x.Role == role && x.Source == source && x.Name == name)?.Delta;

    private static bool KnownZero(IReadOnlyCollection<EthernetCounter> counters) =>
        counters.Count > 0 && counters.All(x => x.Delta == 0);

    private static bool IsCrc(EthernetCounter counter) =>
        counter.Source == "linux" && counter.Name == "rx_crc_errors" ||
        counter.Source == "driver" && DriverName(counter.Name) is "crc" or "crcerrors" or "rxcrc" or "rxcrcerr" or "rxcrcerrs" or "rxcrcerrors";

    private static string DriverName(string name) =>
        name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal)
            .Replace(".", "", StringComparison.Ordinal).ToLowerInvariant();
}
