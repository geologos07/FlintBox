// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record LocalRadioChannel(int Number, int Mhz, decimal Power, string Flags)
{
    internal bool Usable => !Flags.Contains("disabled", StringComparison.OrdinalIgnoreCase) &&
        !Flags.Contains("no IR", StringComparison.OrdinalIgnoreCase) &&
        !Flags.Contains("radar", StringComparison.OrdinalIgnoreCase);
}

internal sealed record LocalRadioCapabilities(
    IReadOnlyList<LocalRadioChannel> Channels, IReadOnlySet<int> Powers, IReadOnlySet<string> Security,
    bool Width40, bool Width80)
{
    internal static LocalRadioCapabilities Parse(string raw, string band, bool mediaTek = false, string? country = null)
    {
        var channels = new List<LocalRadioChannel>();
        var powers = new HashSet<int>();
        var security = new HashSet<string>(StringComparer.Ordinal);
        var radioFrequencies = new HashSet<(int Channel, int Mhz)>();
        bool width40 = false, width80 = false;
        var bandChannels = new List<LocalRadioChannel>();
        bool band40 = false, band80 = false;

        foreach (string line in raw.Split('\n'))
        {
            string value = line.Trim();
            if (value.StartsWith("Band ", StringComparison.Ordinal))
            {
                EndBand();
                continue;
            }
            if (value.Contains("HT20/HT40", StringComparison.Ordinal)) band40 = true;
            if (value.StartsWith("VHT Capabilities", StringComparison.Ordinal)) band80 = true;
            var frequency = Regex.Match(value, @"\A\* ([0-9]{4}) MHz \[([0-9]{1,3})\] \(([0-9]{1,2}(?:\.[0-9]+)?) dBm\)(.*)\z");
            if (frequency.Success)
            {
                int mhz = int.Parse(frequency.Groups[1].Value, CultureInfo.InvariantCulture);
                if (band == "2g" && mhz is >= 2412 and <= 2484 || band == "5g" && mhz is >= 5000 and < 5900)
                    bandChannels.Add(new(int.Parse(frequency.Groups[2].Value, CultureInfo.InvariantCulture), mhz,
                        decimal.Parse(frequency.Groups[3].Value, CultureInfo.InvariantCulture), frequency.Groups[4].Value));
            }
            if (mediaTek)
            {
                var activeFrequency = Regex.Match(value, @"\AFREQ\s+\*?\s*([0-9])\.([0-9]{3}) GHz \(Channel ([0-9]{1,3})\)\s*\z");
                if (activeFrequency.Success)
                {
                    int mhz = int.Parse(activeFrequency.Groups[1].Value + activeFrequency.Groups[2].Value, CultureInfo.InvariantCulture);
                    radioFrequencies.Add((int.Parse(activeFrequency.Groups[3].Value, CultureInfo.InvariantCulture), mhz));
                }
            }
            var power = Regex.Match(value, @"\A(?:TX )\*?\s*([0-9]{1,2}) dBm(?:\s|\z)");
            if (!mediaTek && power.Success && int.TryParse(power.Groups[1].Value, out int dbm) && dbm > 0) powers.Add(dbm);
            if (value is "SEC psk2" or "SEC sae" or "SEC sae-mixed") security.Add(value[4..]);
        }
        EndBand();
        if (mediaTek)
            channels.RemoveAll(channel => !MediaTekChannel(channel, band, country) ||
                !radioFrequencies.Contains((channel.Number, channel.Mhz)));
        return new(channels.GroupBy(channel => channel.Number).Where(group => group.Count() == 1)
            .Select(group => group.Single()).OrderBy(channel => channel.Number).ToArray(), powers, security, width40, width80);

        void EndBand()
        {
            if (bandChannels.Count > 0)
            {
                channels.AddRange(bandChannels);
                width40 |= band40;
                width80 |= band80;
            }
            bandChannels.Clear();
            band40 = band80 = false;
        }
    }

    private static bool MediaTekChannel(LocalRadioChannel channel, string band, string? country) =>
        country == "RU" && (band == "2g" && channel.Number is >= 1 and <= 13 && channel.Mhz == 2407 + channel.Number * 5 ||
            band == "5g" && channel.Number is 36 or 40 or 44 or 48 && channel.Mhz == 5000 + channel.Number * 5);

    internal IEnumerable<string> AvailableWidths(string current)
    {
        yield return current;
        if (Channels.Count == 0) yield break;
        var match = Regex.Match(current, @"\A(HT|VHT|HE)(20|40|80|160)\z");
        if (!match.Success) yield break;
        string family = match.Groups[1].Value;
        foreach (string mode in new[] { family + "20", family + "40", family + "80" })
        {
            if (mode == current || mode.EndsWith("40", StringComparison.Ordinal) && !Width40 ||
                mode.EndsWith("80", StringComparison.Ordinal) && (!Width80 || family == "HT")) continue;
            if (Channels.Any(channel => CanUse(channel, mode))) yield return mode;
        }
    }

    internal bool CanUse(LocalRadioChannel channel, string mode)
    {
        if (!channel.Usable || channel.Number == 14) return false;
        if (mode.EndsWith("20", StringComparison.Ordinal))
            return !channel.Flags.Contains("no 20MHz", StringComparison.OrdinalIgnoreCase);
        if (mode.EndsWith("40", StringComparison.Ordinal) && Width40)
        {
            if (channel.Mhz >= 5000)
                return HasFiveGhzBlock(channel, 2, "");
            return SupportsForty(channel, "+", 20) || SupportsForty(channel, "-", -20);
        }
        return mode.EndsWith("80", StringComparison.Ordinal) && Width80 && channel.Mhz >= 5000 &&
            HasFiveGhzBlock(channel, 4, "no 80MHz");
    }

    private bool SupportsForty(LocalRadioChannel primary, string direction, int offset)
    {
        string reverse = offset > 0 ? "-" : "+";
        return !primary.Flags.Contains("no HT40" + direction, StringComparison.OrdinalIgnoreCase) &&
            Channels.Any(other => other.Usable && other.Mhz == primary.Mhz + offset &&
                !other.Flags.Contains("no HT40" + reverse, StringComparison.OrdinalIgnoreCase));
    }

    private bool HasFiveGhzBlock(LocalRadioChannel primary, int size, string restriction)
    {
        int[] starts = [36, 52, 100, 116, 132, 149];
        foreach (int start in starts)
        {
            for (int offset = 0; offset < 4; offset += size)
            {
                int first = start + 4 * offset;
                if (!Enumerable.Range(0, size).Any(index => primary.Number == first + 4 * index)) continue;
                return Enumerable.Range(0, size).All(index => Channels.Any(channel =>
                    channel.Number == first + 4 * index && channel.Usable &&
                    (restriction.Length == 0 || !channel.Flags.Contains(restriction, StringComparison.OrdinalIgnoreCase)) &&
                    SupportsForty(channel, index % 2 == 0 ? "+" : "-", index % 2 == 0 ? 20 : -20)));
            }
        }
        return false;
    }

    internal NetworkPlan Build(NetworkConfig config, string radio, string channel, string mode, string power, bool enabled)
    {
        if (LocalNetworkSettings.RadioBand(config, radio) is not string band)
            throw new InvalidDataException("Для этой операции нужен опознанный пользовательский радиомодуль Wi-Fi.");
        NetworkInput.Name(radio);
        bool mediaTek = config.Get(radio, "type") == "mtk";
        string currentChannel = config.Get(radio, "channel") ?? "auto";
        string currentMode = config.Get(radio, "htmode") ?? "";
        string currentPower = config.Get(radio, "txpower") ?? "";
        bool changingRadio = currentChannel != channel || currentMode != mode;
        var available = Channels.Where(candidate => CanUse(candidate, mode) &&
            (!mediaTek || MediaTekChannel(candidate, band, config.Get(radio, "country")))).ToArray();
        if (changingRadio && (!AvailableWidths(currentMode).Contains(mode) ||
            !(!mediaTek && channel == "auto" && available.Length > 0 ||
                available.Any(candidate => channel == ChannelName(candidate)))))
            throw new InvalidDataException("Сочетание канала и ширины не подтверждено для текущего диапазона и региона.");
        if (mediaTek && power != currentPower)
            throw new InvalidDataException("Параметр мощности MediaTek доступен только для чтения.");
        if (!mediaTek && (power != currentPower || changingRadio && power.Length != 0))
        {
            if (power.Length != 0 && (!int.TryParse(power, NumberStyles.None, CultureInfo.InvariantCulture, out int dbm) ||
                !SupportedPowers(channel, mode).Contains(dbm)))
                throw new InvalidDataException("Эта мощность не подтверждена для выбранного канала. Выберите значение из списка.");
        }
        var edit = new NetworkEdit(config).Set(radio, "disabled", enabled ? "0" : "1");
        if (channel != currentChannel) edit.Set(radio, "channel", channel);
        if (mode != currentMode) edit.Set(radio, "htmode", mode);
        if (power != currentPower)
        {
            if (power.Length == 0) edit.Delete(radio, "txpower");
            else edit.Set(radio, "txpower", power);
        }
        string description = $"Применить параметры радиомодуля {radio}? Связь со всеми его точками доступа может прерваться.";
        if (mediaTek) description += " Это может затронуть связь с узлами Mesh.";
        return edit.Build(description);
    }

    internal IEnumerable<int> SupportedPowers(string channel, string mode)
    {
        var primary = Channels.Where(item => CanUse(item, mode) && (channel == "auto" || ChannelName(item) == channel)).ToArray();
        if (primary.Length == 0) return [];
        int reach = mode.EndsWith("80", StringComparison.Ordinal) ? 60 : mode.EndsWith("40", StringComparison.Ordinal) ? 20 : 0;
        // Include neighboring frequencies of a possible bonded channel in the ceiling.
        decimal limit = Channels.Where(item => item.Usable && primary.Any(main => Math.Abs(main.Mhz - item.Mhz) <= reach))
            .Min(item => item.Power);
        return Powers.Where(power => power <= limit).Order();
    }

    internal static string ChannelName(LocalRadioChannel channel) => channel.Number.ToString(CultureInfo.InvariantCulture);
}
