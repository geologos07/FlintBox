// SPDX-License-Identifier: MPL-2.0
using System.Globalization;

namespace FlintBox;

internal sealed record PlatformLink(string Name, ulong RxBytes, ulong TxBytes);

internal sealed record PlatformSample
{
    private const string Header = "FBX_PLATFORM_V1";
    private const string Footer = "FBX_PLATFORM_END";
    private const int MaxFrameLength = 32 * 1024;
    private const int MaxLineLength = 512;
    private const int MaxInterfaces = 256;

    private sealed record Identity(string System, string Kernel, string Architecture, uint? Uid,
        string Board, string Model, string Gl, string Distro, string Release, string Os, string Version);

    private readonly Identity identity;
    private readonly ulong[] cpuCounters;

    private PlatformSample(Identity identity, ulong[] cpuCounters)
    {
        this.identity = identity;
        this.cpuCounters = cpuCounters;
    }

    internal bool StandardOpenWrt => Family == "OpenWrt" && identity.Gl.Length == 0 &&
        !identity.Board.StartsWith("glinet,", StringComparison.OrdinalIgnoreCase) && Kernel.Length > 0;
    internal bool Administrative => identity.Uid == 0;
    public bool FullAccess { get; private init; }
    public string Model => identity.Model;
    public string Board => identity.Board;
    public string Family { get; private init; } = "";
    public string Firmware { get; private init; } = "";
    public string Kernel => identity.Kernel;
    public string Architecture => identity.Architecture;
    public string Reason { get; private init; } = "";
    public IReadOnlyList<string> Tools { get; private init; } = [];
    public TimeSpan? Uptime { get; private init; }
    public double? CpuPercent { get; private init; }
    public long? TotalKiB { get; private init; }
    public long? AvailableKiB { get; private init; }
    public IReadOnlyList<PlatformLink> Interfaces { get; private init; } = [];

    public static PlatformSample Parse(string raw, PlatformSample? previous = null)
    {
        if (raw is null || raw.Length > MaxFrameLength)
            throw InvalidFrame();

        string[] lines = raw.Split('\n');
        if (lines.Length < 3 || lines[0] != Header || lines[^2] != Footer || lines[^1] != "")
            throw InvalidFrame();

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var tools = new List<string>();
        var links = new Dictionary<string, PlatformLink>(StringComparer.Ordinal);
        for (int i = 1; i < lines.Length - 2; i++)
        {
            string line = lines[i];
            int separator = line.IndexOf(' ');
            if (separator <= 0 || line.Length > MaxLineLength)
                throw InvalidFrame();

            string key = line[..separator];
            string value = line[(separator + 1)..];
            if (value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) ||
                value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)))
                throw InvalidFrame();

            switch (key)
            {
                case "tool":
                    if (value == "")
                        break;
                    if (value is not ("uci" or "ubus" or "iwinfo" or "ethtool" or "logread") || tools.Contains(value))
                        throw InvalidFrame();
                    tools.Add(value);
                    break;
                case "net":
                    if (value == "")
                        break;
                    var link = ParseLink(value);
                    if (links.Count >= MaxInterfaces || !links.TryAdd(link.Name, link))
                        throw InvalidFrame();
                    break;
                case "system" or "kernel" or "arch" or "uid" or "board" or "model" or "gl" or
                     "distro" or "release" or "os" or "version" or "uptime" or "cpu" or "total" or "available":
                    if (!fields.TryAdd(key, value))
                        throw InvalidFrame();
                    break;
                default:
                    throw InvalidFrame();
            }
        }

        string Value(string key) => fields.GetValueOrDefault(key, "");
        string uidText = Value("uid");
        uint? uid = uidText == "" ? null : uint.TryParse(uidText, NumberStyles.None, CultureInfo.InvariantCulture,
            out uint numericUid) ? numericUid : throw InvalidFrame();
        var identity = new Identity(Value("system"), Value("kernel"), Value("arch"), uid, Value("board"),
            Value("model"), Value("gl"), Value("distro"), Value("release"), Value("os"), Value("version"));

        bool gl = identity.Gl.Length > 0 && char.IsAsciiDigit(identity.Gl[0]) && identity.Gl.All(IsNameCharacter) &&
            identity.Board.StartsWith("glinet,", StringComparison.Ordinal) && identity.Board.Length > "glinet,".Length &&
            identity.Board["glinet,".Length..].All(IsNameCharacter);
        bool openWrt = identity.Distro.Equals("OpenWrt", StringComparison.OrdinalIgnoreCase) ||
            identity.Os.Equals("openwrt", StringComparison.OrdinalIgnoreCase);
        if (identity.System != "Linux" || !(gl || openWrt))
            throw new FormatException("Не удалось подтвердить, что устройство работает под управлением GL.iNet или OpenWrt.");
        if (previous != null && previous.identity != identity)
            throw new FormatException("Сведения о платформе изменились после подключения.");

        bool full = GlProfile.Identify(identity.Board, identity.Gl) == GlProfile.Flint && uid == 0 &&
            identity.Kernel.Length > 0;
        var counters = ParseCpu(Value("cpu"));
        var uptime = ParseUptime(Value("uptime"));
        var total = ParseMemory(Value("total"));
        var available = ParseMemory(Value("available"));
        if (available > total)
            throw InvalidFrame();

        return new PlatformSample(identity, counters)
        {
            FullAccess = full,
            Family = gl ? "GL.iNet" : "OpenWrt",
            Firmware = gl ? identity.Gl : identity.Release != "" ? identity.Release : identity.Version,
            Reason = full ? "" : gl
                ? "Управление недоступно. Для основной панели необходимы Flint 2 (GL-MT6000), прошивка 4.11.5, подтверждённое ядро Linux и права UID 0."
                : "Это окно предназначено для наблюдения. Для проверки доступных настроек стандартной OpenWrt используйте отдельный вход «Настройка OpenWrt…».",
            Tools = tools.AsReadOnly(),
            Uptime = uptime,
            CpuPercent = CalculateCpu(counters, uptime, previous),
            TotalKiB = total,
            AvailableKiB = available,
            Interfaces = Array.AsReadOnly(links.Values.ToArray())
        };
    }

    private static PlatformLink ParseLink(string value)
    {
        string[] parts = value.Split(' ');
        if (parts.Length != 3 || parts[0].Length is 0 or > 15 || parts[0] is "." or ".." ||
            System.Text.Encoding.UTF8.GetByteCount(parts[0]) > 15 ||
            parts[0].Any(c => char.IsWhiteSpace(c) || c is '/' or ':'))
            throw InvalidFrame();

        return new PlatformLink(parts[0], ParseCounter(parts[1]), ParseCounter(parts[2]));
    }

    private static bool IsNameCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+';

    private static ulong ParseCounter(string value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong counter)
            ? counter : throw InvalidFrame();

    private static ulong[] ParseCpu(string value)
    {
        if (value == "")
            return [];
        string[] parts = value.Split(' ');
        if (parts.Length is < 4 or > 10)
            throw InvalidFrame();
        return Array.ConvertAll(parts, ParseCounter);
    }

    private static double? CalculateCpu(ulong[] current, TimeSpan? uptime, PlatformSample? previous)
    {
        if (previous == null || current.Length == 0 || current.Length != previous.cpuCounters.Length ||
            uptime < previous.Uptime)
            return null;

        UInt128 total = 0;
        UInt128 idle = 0;
        // Guest counters are already included in user and nice time.
        for (int i = 0; i < Math.Min(current.Length, 8); i++)
        {
            ulong prior = previous.cpuCounters[i];
            if (current[i] < prior)
                return null;
            ulong delta = current[i] - prior;
            total += delta;
            if (i is 3 or 4)
                idle += delta;
        }

        return total == 0 ? null : 100 * (double)(total - idle) / (double)total;
    }

    private static TimeSpan? ParseUptime(string value)
    {
        if (value == "")
            return null;
        if (!char.IsAsciiDigit(value[0]) || !char.IsAsciiDigit(value[^1]) ||
            !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds) ||
            seconds > (decimal)TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond)
            throw InvalidFrame();
        return TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond));
    }

    private static long? ParseMemory(string value) => value == "" ? null :
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long kib) ? kib : throw InvalidFrame();

    private static FormatException InvalidFrame() => new("Некорректный ответ проверки платформы.");
}
