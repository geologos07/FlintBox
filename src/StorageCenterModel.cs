// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record StorageMount(string Id, string Path, string FileSystem, string Mode,
    long? TotalKiB, long? UsedKiB, long? FreeKiB)
{
    internal int? PercentUsed => TotalKiB is > 0 && UsedKiB is long used
        ? (int)Math.Clamp(Math.Round(100d * used / TotalKiB.Value), 0, 100) : null;

    internal static string Capacity(long? kib) => kib is long size
        ? $"{size / 1_048_576d:F2} ГиБ" : "неизвестно";
}

internal sealed record StorageVolume(string Name, string Disk, string Number, string Vendor, string Model,
    string Serial, string Uuid, string Label, string FileSystem, long? CapacityKiB, double? Temperature,
    IReadOnlyList<StorageMount> Mounts)
{
    internal string Title => string.IsNullOrWhiteSpace(Label) ? $"/dev/{Name}" : Label;
    // DisplayMemberPath resolves public properties, including on an internal model.
    public string Display => (string.IsNullOrWhiteSpace(Label) ? "" : Label + "  ·  ") +
        $"/dev/{Name}  ·  " + (Mounts.Count switch
    {
        0 => "не смонтирован",
        1 => Mounts[0].Path + (Mounts[0].Mode == "ro" ? " · только чтение" : ""),
        _ => $"двойное монтирование ({Mounts.Count} точек)"
    });
}

internal sealed record StorageBackup(string Object, string Source, string? Artifact, DateTimeOffset? Date,
    long? Bytes, string Evidence)
{
    internal string DateText => Date?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "—";
    internal string SizeText => Bytes is long bytes ? $"{bytes / 1024d:N0} КиБ" : "—";

    internal bool IsStale(DateTimeOffset now) => Date is DateTimeOffset date && now - date > TimeSpan.FromDays(8);
}

internal sealed record StorageKernelIssue(double At, string Message);
internal sealed record StorageSnapshot(Guid Boot, double Uptime, IReadOnlyList<StorageVolume> Volumes,
    bool KernelAvailable, IReadOnlyList<StorageKernelIssue> KernelIssues)
{
    internal static StorageSnapshot Parse(string text)
    {
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is < 2 or > 350 || lines[^1] != "FBX_STORAGE_END") throw Malformed();
        string[] header = lines[0].Split('\t');
        if (header.Length != 4 || header[0] != "FBX_STORAGE" || header[1] != "1" ||
            !Guid.TryParseExact(header[2], "D", out var boot) || boot == Guid.Empty ||
            !double.TryParse(header[3], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double up) ||
            !double.IsFinite(up) || up < 0) throw Malformed();

        Dictionary<string,StorageVolume> devices = new(StringComparer.Ordinal);
        HashSet<string> mountIds = new(StringComparer.Ordinal);
        List<StorageKernelIssue> kernel = [];
        bool hasKernel = true;
        foreach (var line in lines[1..^1])
        {
            if (line.Length > 1650 || line.Any(c => char.IsControl(c) && c != '\t')) throw Malformed();
            var parts = line.Split('\t');
            switch (parts[0])
            {
                case "D" when parts.Length == 12 && SafeKey(parts[1]) && SafeKey(parts[2]) &&
                              Regex.IsMatch(parts[3], @"\A[0-9]{1,10}:[0-9]{1,10}\z"):
                    double? temp = int.TryParse(parts[11], out int milli) && milli is >= -50_000 and <= 200_000
                        ? milli / 1000d : null;
                    long? capacity = Number(parts[10]) / 2;
                    if (!devices.TryAdd(parts[3], new(parts[1], parts[2], parts[3], parts[4], parts[5],
                        parts[6], parts[7], parts[8], parts[9], capacity, temp, []))) throw Malformed();
                    break;
                case "M" when parts.Length == 7 && devices.TryGetValue(parts[1], out var volume) &&
                              Regex.IsMatch(parts[2], @"\A[0-9]{1,20}\z") && mountIds.Add(parts[2]) &&
                              parts[3].StartsWith('/') && parts[5] is "rw" or "ro" or "unknown":
                    string path = Regex.Replace(parts[3], @"\\(?:040|011|012|134)", m => m.Value switch
                    {
                        @"\040" => " ", @"\134" => @"\", _ => "�"
                    });
                    string[] size = parts[6].Split(' ');
                    long? total = size.Length == 3 ? Number(size[0]) : null;
                    long? used = size.Length == 3 ? Number(size[1]) : null;
                    long? free = size.Length == 3 ? Number(size[2]) : null;
                    var mount = new StorageMount(parts[2], path, parts[4], parts[5], total, used, free);
                    devices[parts[1]] = volume with { Mounts = [.. volume.Mounts, mount] };
                    break;
                case "J" when parts.Length == 2:
                    if (parts[1] == "-") { hasKernel = false; break; }
                    var issue = Regex.Match(parts[1], @"\A *\[ *(?<stamp>[0-9]+(?:\.[0-9]+)?)\]\s*(?<message>.+)\z");
                    if (issue.Success && double.TryParse(issue.Groups["stamp"].Value, NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var stamp) && stamp <= up + 1)
                        kernel.Add(new(stamp, issue.Groups["message"].Value));
                    break;
                default: throw Malformed();
            }
        }
        // A whole disk remains relevant when it has its own mount or there is no partition to represent it.
        var parents = devices.Values.Where(d => d.Name != d.Disk).Select(d => d.Disk).ToHashSet(StringComparer.Ordinal);
        var volumes = devices.Values.Where(d => !parents.Contains(d.Name) || d.Mounts.Count > 0).ToArray();
        return new(boot, up, volumes, hasKernel, kernel.Distinct().ToArray());
    }

    static bool SafeKey(string value) => Regex.IsMatch(value, @"\A[a-zA-Z0-9._-]{1,160}\z");
    static InvalidDataException Malformed() => new("Снимок USB неполон или имеет неизвестный формат.");
    static long? Number(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long number)
        ? number : null;
}

internal sealed class StorageAlerts
{
    StorageSnapshot? last;
    readonly HashSet<string> active = new(StringComparer.Ordinal);
    readonly HashSet<(Guid Boot, StorageKernelIssue Issue)> seenKernel = [];

    internal IReadOnlyList<string> Update(StorageSnapshot sample)
    {
        var notices = new List<string>();
        var newConditions = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var device in sample.Volumes)
        {
            var id = Identity(device);
            if (device.Mounts.Count > 1) newConditions.TryAdd(id+"-dup", $"Несколько точек монтирования · {device.Title}");
            if (device.Mounts.Any(m => m.Mode == "ro")) newConditions.TryAdd(id+"-ro", $"USB только для чтения · {device.Title}");
            if (device.Mounts.Any(m => m.PercentUsed >= 90)) newConditions.TryAdd(id+"-fill", $"USB заполнен на 90 % или больше · {device.Title}");
        }
        if (last?.Boot == sample.Boot)
        {
            var now = sample.Volumes.Select(Identity).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in last.Volumes.Where(x => !now.Contains(Identity(x))).DistinctBy(Identity))
                notices.Add($"USB-накопитель отключён · {gone.Title}");
            foreach (var issue in sample.KernelIssues.Where(issue => sample.KernelAvailable && issue.At >= last.Uptime - 1))
                if (seenKernel.Add((sample.Boot, issue))) notices.Add("Новая запись журнала USB · " + issue.Message);
        }
        if (last is not null)
            notices.AddRange(newConditions.Where(pair => !active.Contains(pair.Key)).Select(pair => pair.Value));
        active.Clear();
        active.UnionWith(newConditions.Keys);
        if (last?.Boot != sample.Boot || seenKernel.Count > 300) seenKernel.Clear();
        foreach (var issue in sample.KernelIssues) seenKernel.Add((sample.Boot, issue));
        last = sample;
        return notices;
    }

    static string Identity(StorageVolume device) => device.Uuid.Length > 0 ? device.Uuid :
        device.Serial.Length > 0 ? $"{device.Serial}/{device.Name}" : device.Number;
}
