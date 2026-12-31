// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

internal enum JournalLevel { Emergency, Alert, Critical, Error, Warning, Notice, Info, Debug, Unknown, Event }

internal sealed class JournalEntry(string time, JournalLevel level, string source, string service, string message)
{
    public string Time { get; } = time;
    internal JournalLevel Level { get; } = level;
    public string Source { get; } = source;
    public string Service { get; } = service;
    public string Message { get; } = message;

    public string LevelText => Level switch
    {
        JournalLevel.Emergency => "Авария",
        JournalLevel.Alert => "Тревога",
        JournalLevel.Critical => "Критический",
        JournalLevel.Error => "Ошибка",
        JournalLevel.Warning => "Предупреждение",
        JournalLevel.Notice => "Уведомление",
        JournalLevel.Info => "Информация",
        JournalLevel.Debug => "Отладка",
        JournalLevel.Event => "Событие",
        _ => "—"
    };

    internal static JournalEntry Note(string source, string message) =>
        new(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            JournalLevel.Event, source, source, message);

    internal bool Matches(string query, JournalLevel? level, string service)
    {
        if (Level == JournalLevel.Event) return true;
        return (level is null || level == Level) &&
            (service.Length == 0 || Service.Contains(service, StringComparison.OrdinalIgnoreCase) ||
                Source.Contains(service, StringComparison.OrdinalIgnoreCase)) &&
            (Time.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                Message.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                Source.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                Service.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                LevelText.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    internal string AsText() => string.Join("\t", Time, LevelText, Source, Service, Message);
}

internal sealed class JournalSanitizer(string? password)
{
    private const string Mask = "••••";
    private static Regex Pattern(string expression) => new(expression,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));

    private static readonly Regex Link = Pattern("""\b(?!https?://)[a-z][a-z0-9+.\-]*://[^\s<>"\x27]+""");
    private static readonly Regex Url = Pattern("""\bhttps?://[^\s<>"']+""");
    private static readonly Regex Authorization = Pattern("""\b(?:proxy-)?authorization["']?\s*[:=]\s*["']?(?:(?:basic|bearer)\s+)?[^\s,;"'}]+""");
    private static readonly Regex Credential = Pattern("""
        \b(?:password|passwd|passphrase|pppoe_password|psk|private[_-]?key|preshared[_-]?key|public[_-]?key|short[_-]?id|auth|secret|(?:api[_-]?|access[_-]?|refresh[_-]?)token|(?:api[_-]?)?key|client[_-]?secret|cookie|set-cookie|credential)s?["']?\s*(?:[:=]|\bis\b)\s*(?:"(?:\\.|[^"\\])*"?|'(?:\\.|[^'\\])*'?|[^\s,;}&]+)
        """);
    private static readonly Regex Uuid = Pattern("""\b[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}\b""");
    private static readonly Regex KeyLine = Pattern("""(?:^|:\s+)[A-Za-z0-9+/]{48,}={0,2}\s*$""");
    private static readonly Regex Ansi = Pattern("""\x1b(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\))""");
    private bool inPrivateKey;

    internal string Clean(string line)
    {
        // Includes unencrypted and encrypted private key formats.
        bool begin = line.Contains("-----BEGIN", StringComparison.OrdinalIgnoreCase) &&
            line.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase);
        bool end = line.Contains("-----END", StringComparison.OrdinalIgnoreCase) &&
            line.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase);
        if (begin) inPrivateKey = true;
        if (inPrivateKey || end)
        {
            if (end) inPrivateKey = false;
            return Mask;
        }

        try
        {
            if (!string.IsNullOrEmpty(password))
                line = line.Replace(password, Mask, StringComparison.Ordinal);
            line = Ansi.Replace(line, "");
            line = string.Concat(line.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? ' ' : c));
            line = Link.Replace(line, Mask);
            line = Url.Replace(line, match => MaskUrl(match.Value));
            line = Authorization.Replace(line, "authorization=" + Mask);
            line = Credential.Replace(line, match => match.Value[..match.Value.IndexOfAny([':', '=', ' ', '"', '\''])] + "=" + Mask);
            line = Uuid.Replace(line, Mask);
            return KeyLine.Replace(line, Mask);
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    private static string MaskUrl(string value)
    {
        // Subscription paths, query strings and fragments can carry tokens without a parameter name.
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Host.Length == 0)
            return Mask;
        string host = url.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return url.AbsolutePath == "/" && url.Query.Length == 0 && url.Fragment.Length == 0
            ? host : host + "/" + Mask;
    }
}

internal static class JournalParser
{
    private static readonly Regex OpenWrt = new(
        """^(?<time>[A-Z][a-z]{2} [A-Z][a-z]{2} +\d{1,2} \d\d:\d\d:\d\d \d{4}) (?:\[\d+\.\d+\] )?(?<facility>[^.\s]+)\.(?<level>\w+)\s+(?<message>.*)$""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Kernel = new(
        """^(?:<(?<level>\d{1,3})>)?\[\s*(?<time>\d+(?:\.\d+)?)\]\s*(?<message>.*)$""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Tag = new(
        """^(?<source>[\w./-]{1,80})(?:\[\d+\])?:(?:\s+|$)(?<message>.*)$""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static JournalEntry Parse(string raw, JournalSanitizer sanitizer, bool kernel)
    {
        if (raw == JournalLineReader.Oversized)
            return JournalEntry.Note(kernel ? "dmesg" : "logread", raw);
        var match = (kernel ? Kernel : OpenWrt).Match(raw);
        string time = "—";
        string source = kernel ? "kernel" : "logread";
        string message = raw;
        var level = JournalLevel.Unknown;
        if (match.Success)
        {
            var stamp = match.Groups["time"].Value;
            time = kernel ? "+" + stamp + " с" : stamp;
            level = ParseLevel(match.Groups["level"].Value);
            source = kernel ? "kernel" : match.Groups["facility"].Value;
            message = match.Groups["message"].Value;
        }
        var cleaned = sanitizer.Clean(message);
        if (!kernel && match.Success)
        {
            var tag = Tag.Match(cleaned);
            if (tag.Success)
            {
                source = tag.Groups["source"].Value;
                cleaned = tag.Groups["message"].Value;
            }
        }
        return new(time, level, source, ServiceName(source, cleaned), cleaned);
    }

    private static JournalLevel ParseLevel(string level)
    {
        if (int.TryParse(level, NumberStyles.None, CultureInfo.InvariantCulture, out int priority))
            return (JournalLevel)(priority & 7);
        return level.ToLowerInvariant() switch
        {
            "emerg" or "panic" => JournalLevel.Emergency,
            "alert" => JournalLevel.Alert,
            "crit" => JournalLevel.Critical,
            "err" or "error" => JournalLevel.Error,
            "warn" or "warning" => JournalLevel.Warning,
            "notice" => JournalLevel.Notice,
            "info" => JournalLevel.Info,
            "debug" => JournalLevel.Debug,
            _ => JournalLevel.Unknown
        };
    }

    private static string ServiceName(string source, string message)
    {
        string tag = source.ToLowerInvariant();
        bool Mentions(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (tag.StartsWith("ppp") || (tag == "netifd" && Mentions("pppoe"))) return "WAN/PPPoE";
        if (tag.StartsWith("odhcp") || tag.StartsWith("udhc") || tag.Contains("dhcp") ||
            (tag.StartsWith("dnsmasq") && Mentions("DHCP"))) return "DHCP";
        if (tag.Contains("dns") || tag == "unbound") return "DNS";
        if (tag.StartsWith("hostapd") || tag.StartsWith("wpa") || tag.Contains("wifi") ||
            (tag == "kernel" && (Mentions("wlan") || Mentions("mt76") || Mentions("mt798")))) return "Wi-Fi";
        if (tag.Contains("firewall") || tag is "fw3" or "fw4" or "nft" ||
            (tag == "kernel" && (Mentions("DROP ") || Mentions("REJECT ") || Mentions(" IN=")))) return "Firewall";
        if (tag.Contains("usb") || tag is "block" or "mountd" or "fstab" ||
            (tag == "kernel" && (Mentions("usb ") || Mentions("xhci") || Mentions("scsi ")))) return "USB";
        if (tag == "netifd" && Mentions("wan")) return "WAN/PPPoE";
        return source;
    }
}

internal sealed class JournalHistory(int limit = 3000)
{
    internal const int ReplayLimit = 800;
    private readonly Queue<JournalEntry> rows = new();
    private readonly Queue<string> tail = new();
    internal int Count => rows.Count;
    internal long Version { get; private set; }
    internal long Evicted { get; private set; }

    internal static string Key(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    internal void Add(JournalEntry row, string? key = null)
    {
        if (rows.Count == limit)
        {
            rows.Dequeue();
            Evicted++;
        }
        rows.Enqueue(row);
        Version++;
        if (key is null) return;
        if (tail.Count == ReplayLimit) tail.Dequeue();
        tail.Enqueue(key);
    }

    // Do not mistake a network pause partway through the old log for a gap.
    // Once the last known row arrives, Recover can select the longest suffix.
    internal bool PartialOverlap(IReadOnlyList<(JournalEntry Row, string Key)> replay)
    {
        if (replay.Count == 0 || tail.Count == 0) return false;
        var previous = tail.ToArray();
        if (replay.Any(item => item.Key == previous[^1])) return false;
        for (int end = previous.Length - 2; end >= 0; end--)
        {
            int length = Math.Min(end + 1, replay.Count);
            int i = 0;
            while (i < length && previous[end - i] == replay[replay.Count - 1 - i].Key) i++;
            if (i == length) return true;
        }
        return false;
    }

    internal void Recover(IReadOnlyList<(JournalEntry Row, string Key)> replay)
    {
        int skip = 0;
        var previous = tail.ToArray();
        // A replay starts at the beginning of the fetched remote buffer, which can include rows
        // preceding the oldest entry kept on this PC. Match a suffix ending at the last seen row.
        int bestLength = 0;
        for (int end = 0; end < replay.Count; end++)
        {
            int matched = 0;
            while (matched <= end && matched < previous.Length &&
                   replay[end - matched].Key == previous[previous.Length - matched - 1])
                matched++;
            if (matched <= bestLength) continue;
            bestLength = matched;
            skip = end + 1;
            if (bestLength == previous.Length) break;
        }

        if (skip == 0 && previous.Length > 0)
        {
            Add(JournalEntry.Note("logread", "Ранее прочитанная запись отсутствует в кольцевом журнале. Часть событий могла быть потеряна."));
            tail.Clear();
        }
        for (int i = skip; i < replay.Count; i++)
            Add(replay[i].Row, replay[i].Key);
    }

    internal JournalEntry[] Snapshot() => rows.ToArray();
}
