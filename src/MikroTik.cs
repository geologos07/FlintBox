// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace FlintBox;

public static class MikroTik
{
    // Wireless and WiFi are package-specific menus. Parse them separately so that
    // the absence of one menu cannot prevent polling the other.
    internal static readonly string Command = """
        :local flintEmit do={
            :put ("station\t" . [:tostr ($1->"mac-address")] . "\t" . [:tostr ($1->"interface")] . "\t" . [:tostr $2] . "\t" . [:tostr ($1->"rx-rate")] . "\t" . [:tostr ($1->"tx-rate")]);
        };
        :local flintOk false;
        :do {
            :local flintRead [:parse ":return [/interface wireless registration-table print stats as-value]"];
            :foreach flintEntry in=[$flintRead] do={
                :if (($flintEntry->"ap") != true) do={ $flintEmit $flintEntry ($flintEntry->"signal-strength"); };
            };
            :set flintOk true;
        } on-error={};
        :do {
            :local flintEntries;
            :do {
                :local flintRead [:parse ":return [/interface wifi registration-table print stats as-value where authorized=yes]"];
                :set flintEntries [$flintRead];
            } on-error={
                :local flintRead [:parse ":return [/interface wifi registration-table print detail as-value where authorized=yes]"];
                :set flintEntries [$flintRead];
            };
            :foreach flintEntry in=$flintEntries do={ $flintEmit $flintEntry ($flintEntry->"signal"); };
            :set flintOk true;
        } on-error={};
        :if ($flintOk) do={ :put "end"; };
        """.Replace("\r", "").Replace("\n", " ");

    private static readonly Regex SignalPattern = new(@"^(-[0-9]+)(?:$|\s|dBm|@)", RegexOptions.IgnoreCase);
    private static readonly Regex RatePattern = new(@"^([0-9]+(?:\.[0-9]+)?)\s*([KMG])(?:bps|bit/s)(?:$|\s|[-/])", RegexOptions.IgnoreCase);

    public static IReadOnlyList<Client> Parse(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var stations = new Dictionary<string, (string Interface, Client Client)>(StringComparer.Ordinal);
        using var reader = new StringReader(raw);
        while (reader.ReadLine() is { } line)
        {
            if (line == "end")
                return stations.Values.Select(station => station.Client).ToArray();
            if (!line.StartsWith("station\t", StringComparison.Ordinal))
                continue;

            var fields = line.Split('\t');
            if (fields.Length != 6 || string.IsNullOrWhiteSpace(fields[2]) ||
                !PhysicalAddress.TryParse(fields[1], out var address) || address.GetAddressBytes().Length != 6)
                throw new FormatException("Некорректная запись о Wi-Fi клиенте MikroTik.");

            var mac = string.Join(":", address.GetAddressBytes().Select(octet => octet.ToString("X2")));
            var client = new Client("—", "—", mac, "Подключён по Wi-Fi", "—", Signal(fields[3]),
                "—", null, null, null, Rate(fields[4]), Rate(fields[5]), false, "MikroTik AP");
            if (!stations.TryAdd(mac, (fields[2], client)) && stations[mac] != (fields[2], client))
                stations[mac] = ("", client with { Signal = "—", RxMbps = null, TxMbps = null, AccessPoint = "Не определена" });
        }
        throw new FormatException("MikroTik не вернул полную таблицу Wi-Fi клиентов. Проверьте права SSH и доступность меню Wireless или WiFi.");
    }

    private static string Signal(string value)
    {
        var match = SignalPattern.Match(value.Trim());
        return int.TryParse(match.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var dbm)
            && dbm is < 0 and >= -127 ? dbm.ToString(CultureInfo.InvariantCulture) : "—";
    }

    private static double? Rate(string value)
    {
        // A 1 Tbps ceiling leaves room above Wi-Fi link rates and rejects implausible input.
        const double maxLinkMbps = 1_000_000;
        value = value.Trim();
        if (value.Length == 0 || value.Any(char.IsControl)) return null;
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var bitsPerSecond))
        {
            var numericMbps = bitsPerSecond / 1_000_000d;
            return numericMbps is > 0 and <= maxLinkMbps ? numericMbps : null;
        }

        var match = RatePattern.Match(value);
        if (!double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate))
            return null;

        var mbps = match.Groups[2].Value.ToUpperInvariant() switch
        {
            "K" => rate / 1000,
            "G" => rate * 1000,
            _ => rate
        };
        return mbps is > 0 and <= maxLinkMbps ? mbps : null;
    }
}
