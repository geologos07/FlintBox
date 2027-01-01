// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record OpenWrtField(string Group, string Label, string Section, string Option,
    string Current, string Hint, string Risk)
{
    internal string Digest { get; init; } = "";
    internal bool Writable { get; init; } = true;
    public string TargetLabel { get; init; } = Section;
    public string Access => Writable ? "Запись по допуску" : "Только чтение";
}

internal static class OpenWrtSettings
{
    private const string NetworkRisk = "Сеть будет перечитана. При смене маршрута SSH может прерваться.";
    private const string DhcpRisk = "Служба DHCP будет перечитана. Изменение действует при выдаче или продлении аренды.";
    private const string DnsRisk = "Служба DNS будет перечитана. Разрешение имён может временно прерваться.";
    private const string WifiRisk = "Wi-Fi будет перечитан. Клиенты этой сети могут потерять связь.";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static IReadOnlyList<OpenWrtField> Fields(NetworkConfig config)
    {
        if (!Regex.IsMatch(config.Digest, @"\A[a-f0-9]{64}\z")) return [];

        var fields = new List<OpenWrtField>();
        switch (config.Package)
        {
            case "network":
                foreach (string section in ValidSections(config, "interface"))
                {
                    if (section == "lan" && config.Get(section, "proto") == "static")
                    {
                        Add("Сеть", "IPv4 LAN", section, "ipaddr", "Текущий настроенный адрес LAN.", "", writable: false);
                        continue;
                    }
                    if (section is "lan" or "loopback" || config.Get(section, "proto") != "dhcp" ||
                        config.Get(section, "device") == "lo" || config.Get(section, "ifname") == "lo") continue;
                    Add("Сеть", "Метрика маршрута IPv4", section, "metric", "Целое от 0 до 65535.", NetworkRisk, optional: true);
                }
                break;
            case "dhcp":
                string[] dhcp = config.Sections("dhcp").ToArray();
                foreach (string section in dhcp)
                {
                    string? iface = config.Get(section, "interface");
                    if (!IsSection(section, "dhcp") || !IsName(iface) || config.Get(section, "ignore") is not (null or "0") ||
                        config.Get(section, "dynamicdhcp") is not (null or "1") ||
                        config.Get(section, "dhcpv4") is not (null or "server") ||
                        dhcp.Count(other => config.Get(other, "interface") == iface) != 1)
                        continue;
                    if (Number(config.Get(section, "start") ?? "", 1, 65535) is null ||
                        Number(config.Get(section, "limit") ?? "", 1, 65535) is null ||
                        Canonical("leasetime", config.Get(section, "leasetime")) is null)
                        continue;

                    Add("DHCP", "Срок аренды", section, "leasetime", "От 2 минут до 365 дней. Суффиксы s, m, h, d.", DhcpRisk);
                }

                string[] dns = config.Sections("dnsmasq").ToArray();
                if (dns.Length == 1 && IsSection(dns[0], "dnsmasq"))
                {
                    Add("DNS", "TTL локальных записей", dns[0], "local_ttl", "Секунды от 0 до 86400.", DnsRisk, optional: true);
                    Add("DNS", "Требовать домен", dns[0], "domainneeded",
                        "1 — не пересылать запросы без домена, 0 — пересылать.", DnsRisk, optional: true);
                    Add("DNS", "Размер кэша DNS", dns[0], "cachesize",
                        "Число записей от 0 до 10000. 0 — отключить кэш.", DnsRisk);
                    Add("DNS", "Защита от DNS rebinding", dns[0], "rebind_protection",
                        "1 — включить защиту.", DnsRisk, writable: config.Get(dns[0], "rebind_protection") == "0");
                }

                string[] hosts = config.Sections("host").ToArray();
                foreach (string section in hosts)
                {
                    if (!IsSection(section, "host") || !IsUniqueReservation(config, hosts, section)) continue;
                    if (config.Get(section, "name") is string name && HasHostName(config, hosts, section, name)) continue;
                    Add("Клиенты", "Имя статической аренды", section, "name",
                        "Метка DNS из 1–63 латинских букв, цифр и дефисов. Дефис только внутри имени.", DhcpRisk, optional: true);
                }
                break;
            case "wireless":
                var activeRadios = new HashSet<string>(StringComparer.Ordinal);
                foreach (string section in ValidSections(config, "wifi-iface"))
                {
                    string? device = config.Get(section, "device");
                    if (config.Get(section, "disabled") is not (null or "0") ||
                        config.Get(section, "mode") != "ap" || !IsName(device) || config.Values.GetValueOrDefault(device!) != "wifi-device" ||
                        Canonical("ssid", config.Get(section, "ssid")) is null)
                        continue;
                    activeRadios.Add(device!);
                    Add("Wi-Fi", "Имя сети (SSID)", section, "ssid", "От 1 до 32 байт в UTF-8.", WifiRisk);
                    Add("Wi-Fi", "Скрывать имя сети", section, "hidden", "1 — скрывать, 0 — показывать.", WifiRisk, optional: true);
                }
                foreach (string radio in activeRadios.Order(StringComparer.Ordinal))
                    Add("Wi-Fi", "Настроенный канал", radio, "channel", "Номер канала или автоматический выбор. Фактический канал может отличаться.",
                        "", writable: false);
                break;
        }
        return fields;

        void Add(string group, string label, string section, string option, string hint, string risk,
            bool optional = false, bool writable = true)
        {
            string? current = config.Get(section, option);
            if (current is null ? optional : Canonical(option, current) is not null)
            {
                string target = group switch
                {
                    "Клиенты" => $"{config.Get(section, "ip")} · {config.Get(section, "mac")}",
                    "DHCP" => $"{config.Get(section, "interface")} · {section}",
                    "Wi-Fi" when writable => $"{config.Get(section, "device")} · {section}",
                    _ => section
                };
                fields.Add(new(group, label, section, option, current ?? "", hint, risk)
                    { Digest = config.Digest, TargetLabel = target, Writable = writable });
            }
        }
    }

    internal static NetworkPlan Plan(NetworkConfig config, OpenWrtField field, string input)
    {
        if (!field.Writable || !Fields(config).Contains(field))
            throw new InvalidDataException("Параметр отсутствует, недоступен или изменился. Обновите снимок.");

        string value = Target(field, input);
        if (field.Option == "rebind_protection" && value != "1") throw new InvalidDataException(field.Hint);
        var comparison = field.Option == "name" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Canonical(field.Option, field.Current), value, comparison))
            throw new InvalidDataException("Это значение уже установлено.");
        if (field.Option == "name" && HasHostName(config, config.Sections("host"), field.Section, value))
            throw new InvalidDataException("Это имя уже используется другой статической арендой.");

        string previous = field.Current.Length == 0 ? "не задано" : $"«{field.Current}»";
        string description = $"{field.Group} · {field.Label} ({field.TargetLabel})\n" +
            $"Текущее значение — {previous}\nНовое значение — «{value}»\n{field.Risk}";
        var expected = new Dictionary<string, string>(config.Values, StringComparer.Ordinal)
        {
            [$"{field.Section}.{field.Option}"] = value
        };
        return new NetworkEdit(config).Set(field.Section, field.Option, value).Build(description) with
        {
            Verify = latest => latest.Package == config.Package && latest.Digest != config.Digest &&
                latest.Values.Count == expected.Count &&
                expected.All(pair => latest.Values.GetValueOrDefault(pair.Key) == pair.Value) &&
                Fields(latest).Any(candidate =>
                candidate.Section == field.Section && candidate.Option == field.Option && candidate.Current == value)
        };
    }

    internal static string Target(OpenWrtField field, string input) =>
        Canonical(field.Option, input) ?? throw new InvalidDataException(field.Hint);

    private static IEnumerable<string> ValidSections(NetworkConfig config, string type) =>
        config.Sections(type).Where(section => IsSection(section, type));

    private static bool IsSection(string section, string type) => IsName(section) ||
        section.Length <= 128 && Regex.IsMatch(section, $@"\A@{type}\[(?:0|[1-9][0-9]{{0,5}})\]\z");

    private static bool IsName(string? name) => name is { Length: > 0 and <= 128 } && Regex.IsMatch(name, @"\A[A-Za-z0-9_]+\z");

    private static bool IsUniqueReservation(NetworkConfig config, string[] hosts, string section)
    {
        string? mac = config.Get(section, "mac");
        string? ip = config.Get(section, "ip");
        if (mac is null || ip is null) return false;
        try
        {
            NetworkInput.Mac(mac);
            NetworkInput.Ip4(ip);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        return !hosts.Any(other => other != section && (config.Get(other, "ip") == ip ||
            (config.Get(other, "mac") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Contains(mac, StringComparer.OrdinalIgnoreCase)));
    }

    private static bool HasHostName(NetworkConfig config, IEnumerable<string> hosts, string section, string name) =>
        hosts.Any(other => other != section && string.Equals(config.Get(other, "name"), name, StringComparison.OrdinalIgnoreCase));

    private static string? Canonical(string option, string? value)
    {
        if (value is not { Length: > 0 and <= 64 }) return null;
        return option switch
        {
            "metric" => Number(value, 0, 65535),
            "local_ttl" => Number(value, 0, 86400),
            "cachesize" => value.Length <= 5 ? Number(value, 0, 10000) : null,
            "channel" => value == "auto" ? value : Number(value, 1, 233),
            "ipaddr" => System.Net.IPAddress.TryParse(value, out var ip) &&
                ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.ToString() == value ? value : null,
            "domainneeded" or "hidden" or "rebind_protection" => value is "0" or "1" ? value : null,
            "leasetime" => LeaseTime(value),
            "ssid" => IsSsid(value) ? value : null,
            "name" => Regex.IsMatch(value, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z") ? value : null,
            _ => null
        };
    }

    private static string? Number(string value, int minimum, int maximum) =>
        Regex.IsMatch(value, @"\A[0-9]+\z") && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
        number >= minimum && number <= maximum ? number.ToString(CultureInfo.InvariantCulture) : null;

    private static string? LeaseTime(string value)
    {
        int factor = value[^1] switch { 's' => 1, 'm' => 60, 'h' => 3600, 'd' => 86400, _ => 0 };
        if (factor == 0 || Number(value[..^1], 1, 365 * 86400 / factor) is not string amount) return null;
        int seconds = int.Parse(amount, CultureInfo.InvariantCulture) * factor;
        return seconds >= 120 ? seconds.ToString(CultureInfo.InvariantCulture) + "s" : null;
    }

    private static bool IsSsid(string value)
    {
        try
        {
            if (StrictUtf8.GetByteCount(value) > 32) return false;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
        foreach (Rune rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
        return true;
    }

    internal static void CheckOffline()
    {
        var network = Fixture("network",
            ("client_uplink", "interface"), ("client_uplink.proto", "dhcp"), ("client_uplink.metric", "10"),
            ("@interface[0]", "interface"), ("@interface[0].proto", "dhcp"),
            ("@interface[01]", "interface"), ("@interface[01].proto", "dhcp"),
            ("lan", "interface"), ("lan.proto", "dhcp"), ("loopback", "interface"), ("loopback.proto", "dhcp"),
            ("static_link", "interface"), ("static_link.proto", "static"),
            ("other_link", "interface"), ("other_link.proto", "dhcp static"));
        Check(Fields(network).Count == 2, "network section admission");
        var metric = Field(network, "client_uplink", "metric");
        Check(metric.Group == "Сеть" && metric.Current == "10", "metric snapshot");
        CheckPlan(network, metric, "65535", "65535");
        CheckPlan(network, Field(network, "@interface[0]", "metric"), "0", "0");
        Reject(network, metric, "65536");
        Reject(network, metric, "0010");
        Reject(network, metric, "20\nset network.lan.proto=none");
        Reject(network, metric with { Option = "proto" }, "dhcp");
        Reject(Updated(network, "client_uplink.device", "uplink0"), metric, "20");
        Check(Fields(Updated(network, "client_uplink.metric", "10 20")).Count == 1, "list-shaped metric");
        var local = Fixture("network", ("lan", "interface"), ("lan.proto", "static"), ("lan.ipaddr", "192.0.2.1"));
        var address = Fields(local).Single();
        Check(address is { Writable: false, Option: "ipaddr" }, "active static LAN is read-only");
        Reject(local, address, "192.0.2.2");

        var dhcp = Fixture("dhcp",
            ("@dhcp[0]", "dhcp"), ("@dhcp[0].interface", "sample_net"), ("@dhcp[0].start", "20"),
            ("@dhcp[0].limit", "30"), ("@dhcp[0].leasetime", "12h"),
            ("disabled_pool", "dhcp"), ("disabled_pool.interface", "other_net"), ("disabled_pool.ignore", "1"),
            ("disabled_pool.start", "20"), ("disabled_pool.limit", "30"), ("disabled_pool.leasetime", "2h"));
        Check(Fields(dhcp).Single() is { Group: "DHCP", Option: "leasetime" }, "active DHCP pool");
        var lease = Field(dhcp, "@dhcp[0]", "leasetime");
        CheckPlan(dhcp, lease, "2m", "120s");
        CheckPlan(dhcp, lease, "365d", "31536000s");
        foreach (string value in new[] { "43200s", "119s", "366d", "infinite", "1w", "2m 3m" }) Reject(dhcp, lease, value);
        Reject(dhcp, lease with { Option = "start" }, "21");
        Reject(dhcp, lease with { Option = "limit" }, "31");
        Check(Fields(Updated(dhcp, "@dhcp[0].start", "0")).Count == 0, "invalid DHCP pool origin");
        Check(Fields(Updated(dhcp, "@dhcp[0].limit", "-1")).Count == 0, "invalid DHCP pool size");
        Check(Fields(Updated(dhcp, "disabled_pool.interface", "sample_net")).Count == 0, "duplicate DHCP pool");
        Check(Fields(Updated(dhcp, "@dhcp[0].interface", "sample_net other_net")).Count == 0, "list-shaped DHCP interface");
        Check(Fields(Updated(dhcp, "@dhcp[0].dynamicdhcp", "0")).Count == 0, "static-only DHCP pool");
        Check(Fields(Updated(dhcp, "@dhcp[0].dhcpv4", "disabled")).Count == 0, "disabled DHCPv4 pool");

        var dns = Fixture("dhcp", ("@dnsmasq[0]", "dnsmasq"), ("@dnsmasq[0].local_ttl", "60"));
        Check(Fields(dns).Count == 2 && Fields(dns).All(field => field.Group == "DNS"), "single DNS service");
        var ttl = Field(dns, "@dnsmasq[0]", "local_ttl");
        var domain = Field(dns, "@dnsmasq[0]", "domainneeded");
        CheckPlan(dns, ttl, "86400", "86400");
        CheckPlan(dns, domain, "1", "1");
        Reject(dns, ttl, "86401");
        Reject(dns, domain, "true");
        Check(Fields(Updated(dns, "@dnsmasq[1]", "dnsmasq")).Count == 0, "ambiguous DNS sections");
        Check(Fields(Updated(dns, "@dnsmasq[0].local_ttl", "60 120")).Single().Option == "domainneeded", "malformed DNS option");
        var cached = Updated(dns, "@dnsmasq[0].cachesize", "150");
        var cache = Field(cached, "@dnsmasq[0]", "cachesize");
        CheckPlan(cached, cache, "0", "0");
        CheckPlan(cached, cache, "10000", "10000");
        foreach (string value in new[] { "0150", "10001", "-1", "150 200", "150\ncommit" }) Reject(cached, cache, value);
        Check(Fields(Updated(dns, "@dnsmasq[0].cachesize", "150 200")).All(field => field.Option != "cachesize"), "unknown cache schema");
        var protection = Updated(dns, "@dnsmasq[0].rebind_protection", "0");
        var protect = Field(protection, "@dnsmasq[0]", "rebind_protection");
        CheckPlan(protection, protect, "1", "1");
        var protectedConfig = Updated(protection, "@dnsmasq[0].rebind_protection", "1");
        Check(!Field(protectedConfig, "@dnsmasq[0]", "rebind_protection").Writable, "protection remains enabled");
        Reject(protectedConfig, Field(protectedConfig, "@dnsmasq[0]", "rebind_protection"), "0");

        var wifi = Fixture("wireless", ("sample_radio", "wifi-device"), ("@wifi-iface[0]", "wifi-iface"),
            ("@wifi-iface[0].device", "sample_radio"), ("@wifi-iface[0].mode", "ap"), ("@wifi-iface[0].ssid", "Sample network"));
        Check(Fields(wifi).Count == 2 && Fields(wifi).All(field => field.Group == "Wi-Fi"), "access point schema");
        var ssid = Field(wifi, "@wifi-iface[0]", "ssid");
        const string quotedSsid = "Sample's network";
        CheckPlan(wifi, ssid, quotedSsid, quotedSsid);
        Check(Plan(wifi, ssid, quotedSsid).Batch == "set wireless.@wifi-iface[0].ssid='Sample'\\''s network'\n", "SSID apostrophe quoting");
        CheckPlan(wifi, ssid, new string('Я', 16), new string('Я', 16));
        CheckPlan(wifi, Field(wifi, "@wifi-iface[0]", "hidden"), "0", "0");
        foreach (string value in new[] { "", new string('Я', 17), "a\nset wireless.sample_radio.disabled=1", "a\u2028b", "a\ud800b" })
            Reject(wifi, ssid, value);
        Check(Fields(Updated(wifi, "@wifi-iface[0].disabled", "1")).Count == 0, "disabled AP");
        Check(Fields(Updated(wifi, "@wifi-iface[0].mode", "sta")).Count == 0, "non-AP Wi-Fi mode");
        Check(Fields(Updated(wifi, "@wifi-iface[0].device", "missing_radio")).Count == 0, "missing Wi-Fi device");
        var channelConfig = Updated(wifi, "sample_radio.channel", "auto");
        var channel = Field(channelConfig, "sample_radio", "channel");
        Check(!channel.Writable && channel.Current == "auto", "configured channel is read-only");
        Reject(channelConfig, channel, "36");
        Reject(channelConfig, channel with { Writable = true }, "36");
        Check(Fields(Updated(channelConfig, "sample_radio.channel", "auto 36")).All(field => field.Writable), "ambiguous configured channel");

        var hosts = Fixture("dhcp",
            ("@host[0]", "host"), ("@host[0].mac", "02:00:5e:10:00:01"), ("@host[0].ip", "192.0.2.10"), ("@host[0].name", "sample-a"),
            ("@host[1]", "host"), ("@host[1].mac", "02:00:5e:10:00:02"), ("@host[1].ip", "192.0.2.11"), ("@host[1].name", "sample-b"));
        Check(Fields(hosts).Count == 2 && Fields(hosts).All(field => field.Group == "Клиенты" && field.Option == "name"), "host name only");
        var host = Field(hosts, "@host[0]", "name");
        CheckPlan(hosts, host, "sample-new", "sample-new");
        var renamed = Updated(hosts, "@host[0].name", "sample-new");
        var rename = Plan(hosts, host, "sample-new");
        Check(!rename.Verify!(Updated(renamed, "@host[0].mac", "02:00:5e:10:00:09")) &&
            !rename.Verify!(Updated(renamed, "@host[0].ip", "192.0.2.14")), "reservation identity changed");
        foreach (string value in new[] { "Sample-A", "SAMPLE-B", "-sample", "sample.example", "x'" }) Reject(hosts, host, value);
        Check(Fields(Updated(hosts, "@host[1].mac", "02:00:5E:10:00:01")).Count == 0, "duplicate host MAC");
        Check(Fields(Updated(hosts, "@host[1].ip", "192.0.2.10")).Count == 0, "duplicate host IP");
        Check(Fields(Updated(hosts, "@host[1].name", "Sample-A")).Count == 0, "duplicate host name");
        Check(Fields(Updated(hosts, "@host[1].mac", "02:00:5e:10:00:01 02:00:5e:10:00:02")).Count == 0, "host MAC list");
        Check(Fields(Updated(hosts, "@host[1].ip", "2001:db8::1")).Count == 1, "host IPv4 guard");
        Check(Fields(hosts with { Package = "firewall" }).Count == 0, "unknown package");
    }

    private static NetworkConfig Fixture(string package, params (string Key, string Value)[] items) =>
        new(package, new string('a', 64), items.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal));

    private static NetworkConfig Updated(NetworkConfig config, string key, string value)
    {
        var values = new Dictionary<string, string>(config.Values, StringComparer.Ordinal) { [key] = value };
        return config with { Digest = new string(config.Digest[0] == 'b' ? 'c' : 'b', 64), Values = values };
    }

    private static OpenWrtField Field(NetworkConfig config, string section, string option) =>
        Fields(config).Single(field => field.Section == section && field.Option == option);

    private static void CheckPlan(NetworkConfig config, OpenWrtField field, string input, string expected)
    {
        var plan = Plan(config, field, input);
        string key = $"{field.Section}.{field.Option}";
        var changed = Updated(config, key, expected);
        Check(plan.Batch == $"set {config.Package}.{key}={NetworkInput.Quote(expected)}\n" && !plan.Raw &&
            plan.Description.Contains($"«{expected}»", StringComparison.Ordinal), $"preview and batch for {key}");
        Check(plan.Verify is not null && plan.Verify(changed) && !plan.Verify(config) &&
            !plan.Verify(changed with { Digest = config.Digest }) && !plan.Verify(changed with { Package = "firewall" }) &&
            !plan.Verify(Updated(config, key, field.Current)), $"reread verification for {key}");
    }

    private static void Reject(NetworkConfig config, OpenWrtField field, string input)
    {
        try { Plan(config, field, input); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"OpenWrt fixture accepted invalid {field.Option} change.");
    }

    private static void Check(bool success, string check)
    {
        if (!success) throw new InvalidOperationException($"OpenWrt fixture failed: {check}.");
    }
}
