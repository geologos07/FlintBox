// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlintBox;

internal sealed record TelemetryJournalClientPoint(string Key, double? RssiDbm, string? AccessPoint,
    double? RxMbps, double? TxMbps, double? TrafficRxMbps, double? TrafficTxMbps,
    ulong? ReceivedBytes, ulong? SentBytes, bool BreakBefore);

internal sealed record TelemetryJournalPoint(DateTimeOffset From, DateTimeOffset At, int Samples, bool BreakBefore,
    double? CpuPercent, double? RamPercent, double? WanRxMbps, double? WanTxMbps, double? ConfirmedClients,
    ulong? WanReceivedBytes, ulong? WanSentBytes, IReadOnlyList<TelemetryJournalClientPoint> Clients);

internal sealed partial class TelemetryJournal
{
    internal const long DefaultMaxBytes = 64 * 1024 * 1024;
    internal const long MinimumMaxBytes = 4 * 1024;
    internal const int MaximumRetentionDays = 30;
    private const int SlotMinutes = 15;
    private const int AggregateMinutes = 5;
    private const string SegmentFormat = "yyyyMMddHHmm";
    private const string SegmentSuffix = ".json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record Segment(int Version, bool Compacted, Guid Writer, TelemetryJournalPoint[] Points);
    private sealed record DiskSegment(string Path, DateTimeOffset Start, long Size);
    private sealed record Observation(DateTimeOffset At, double Uptime, Link? Wan, Dictionary<string, string?> Clients);
    private readonly string directory;
    private readonly string clientKeyScope;
    internal bool LimitsDamaged { get; }
    private readonly int retentionDays;
    private readonly long maxBytes;
    private readonly Guid writer = Guid.NewGuid();
    private readonly object queue = new();
    private Task tail = Task.CompletedTask;
    private Observation? previous;
    private DateTimeOffset? previousPanelAt;
    private DateTimeOffset panelFloor = DateTimeOffset.MinValue;
    private Dictionary<string, ClientPanelEntry> previousPanel = new(StringComparer.Ordinal);
    private DateTimeOffset? lastMaintenance;

    internal TelemetryJournal(string edition, string profileId, int retentionDays = MaximumRetentionDays,
        long maxBytes = DefaultMaxBytes, string? root = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(edition);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentOutOfRangeException.ThrowIfLessThan(retentionDays, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(retentionDays, MaximumRetentionDays);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, MinimumMaxBytes);
        string editionKey = Hash(edition.Trim().ToUpperInvariant());
        string profileKey = Hash(profileId);
        clientKeyScope = editionKey + profileKey;
        directory = Path.Combine(RequireDPath(root ?? DefaultRoot()), editionKey, profileKey);
        if(root==null && retentionDays==MaximumRetentionDays && maxBytes==DefaultMaxBytes)
        {
            try { var limits=LoadLimits(); retentionDays=limits.Days; maxBytes=(long)limits.Capacity*MiB; }
            catch(InvalidDataException){ LimitsDamaged=true; }
        }
        this.retentionDays = retentionDays;
        this.maxBytes = maxBytes;
    }

    internal string? ClientKey(string mac) =>
        PhysicalAddress.TryParse(mac, out var address) && address.GetAddressBytes().Length == 6
            ? Hash(clientKeyScope + address)
            : null;

    internal Task RecordAsync(Snapshot snapshot, TimeSpan pollingInterval, DateTimeOffset? capturedAt = null,
        IReadOnlyList<Client>? clients = null, ClientPanelSnapshot? clientPanel = null, DateTimeOffset? clientPanelAt = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pollingInterval, TimeSpan.Zero);
        var at = (capturedAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
        return Enqueue(() =>
        {
            try
            {
                Record(snapshot, pollingInterval, at, clients ?? snapshot.Clients, clientPanel,
                    clientPanelAt?.ToUniversalTime());
            }
            catch
            {
                ResetBaseline();
                throw;
            }
            return true;
        });
    }

    internal Task MarkGapAsync(DateTimeOffset? at = null) => Enqueue(() =>
    {
        if (at is null || previous is null || previous.At <= at.Value)
        {
            panelFloor = at ?? DateTimeOffset.UtcNow;
            ResetBaseline();
        }
        return true;
    });

    internal Task<IReadOnlyList<TelemetryJournalPoint>> ReadAsync(DateTimeOffset since,
        CancellationToken cancellationToken = default) => Enqueue<IReadOnlyList<TelemetryJournalPoint>>(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        RejectReparseDirectories(directory);
        if (!Directory.Exists(directory)) return [];
        using var store = OpenStore(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        Maintain(now, cancellationToken);
        var cutoff = now.AddDays(-retentionDays);
        var points = new List<TelemetryJournalPoint>();
        bool missing = true;
        foreach (var file in Segments().Where(file => file.Start.AddMinutes(SlotMinutes) > since))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segment = ReadSegment(file.Path);
            if (segment is null)
            {
                missing = true;
                continue;
            }
            foreach (var point in segment.Points.Where(point => point.At >= since && point.From >= cutoff))
            {
                points.Add(missing ? point with { BreakBefore = true } : point);
                missing = false;
            }
        }
        return points.AsReadOnly();
    });

    // Capture arguments at call time, serialize work in that order, and keep it off the dispatcher.
    private Task<T> Enqueue<T>(Func<T> action)
    {
        lock (queue)
        {
            var operation = tail.ContinueWith(_ => action(), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            tail = operation.ContinueWith(_ => { }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return operation;
        }
    }

    private void Record(Snapshot snapshot, TimeSpan interval, DateTimeOffset at, IReadOnlyList<Client> clients,
        ClientPanelSnapshot? panel, DateTimeOffset? panelAt)
    {
        var now = DateTimeOffset.UtcNow;
        if (at < now.AddDays(-retentionDays) || at > now.AddMinutes(2)) return;
        using var store = OpenStore(CancellationToken.None);
        Maintain(now, CancellationToken.None);
        string path = SegmentPath(at);
        var segment = ReadSegment(path);
        if (segment is { Compacted: true } || segment is { Points.Length: > 0 } && segment.Points[^1].At >= at) return;

        var elapsed = at - previous?.At;
        var uptime = snapshot.Uptime - previous?.Uptime;
        double allowedGap = Math.Max(10, interval.TotalSeconds * 3);
        bool continuous = previous is { } baseline && elapsed?.TotalSeconds is > 0 &&
            elapsed.Value.TotalSeconds <= allowedGap && uptime is > 0 &&
            Math.Abs(uptime.Value - elapsed.Value.TotalSeconds) <= Math.Max(5, elapsed.Value.TotalSeconds * .2) &&
            OwnsBaseline(path, segment, baseline.At);
        if (!continuous)
        {
            panelFloor = at;
            ResetBaseline();
        }

        Link? wan = FindWan(snapshot);
        Link? oldWan = previous?.Wan;
        bool sameWan = wan is not null && oldWan is not null && wan.Name == oldWan.Name &&
            wan.Received >= oldWan.Received && wan.Sent >= oldWan.Sent;
        ulong? rx = sameWan ? (ulong)(wan!.Received - oldWan!.Received) : null;
        ulong? tx = sameWan ? (ulong)(wan!.Sent - oldWan!.Sent) : null;
        var clientPoints = CaptureClients(clients, at, panel, panelAt, allowedGap);
        var point = new TelemetryJournalPoint(at, at, 1,
            !continuous || (wan is not null || oldWan is not null) && !sameWan,
            Percent(snapshot.Cpu), snapshot.RamTotal > 0 ? Percent(snapshot.RamUsed / snapshot.RamTotal * 100) : null,
            Speed(rx, uptime), Speed(tx, uptime), clientPoints.Length, rx, tx, clientPoints);

        var points = (segment?.Points ?? []).Append(point).ToArray();
        WriteSegment(path, new(1, false, writer, points));
        TrimSize();
        previous = new(at, snapshot.Uptime, wan,
            clientPoints.ToDictionary(client => client.Key, client => client.AccessPoint, StringComparer.Ordinal));
    }

    private bool OwnsBaseline(string path, Segment? current, DateTimeOffset baseline)
    {
        if (current is { Points.Length: > 0 })
            return current.Writer == writer && current.Points[^1].At == baseline;
        string baselinePath = SegmentPath(baseline);
        return baselinePath != path && ReadSegment(baselinePath) is { Points.Length: > 0 } preceding &&
            preceding.Writer == writer && preceding.Points[^1].At == baseline;
    }

    private TelemetryJournalClientPoint[] CaptureClients(IReadOnlyList<Client> clients, DateTimeOffset at,
        ClientPanelSnapshot? panel, DateTimeOffset? panelAt, double allowedGap)
    {
        var current = new Dictionary<string, Client>(StringComparer.Ordinal);
        foreach (var client in clients)
        {
            if ((client.Status is "Подключён по Wi-Fi" or "В сети" || PointLabel(client.AccessPoint) is not null) &&
                ClientKey(client.Mac) is { } key)
                current.TryAdd(key, client);
        }

        // A displayed panel snapshot may be reused by several monitor samples.
        // Only a new, recent panel observation can contribute another traffic delta.
        var freshPanel = new Dictionary<string, ClientPanelEntry>(StringComparer.Ordinal);
        bool panelRecent = panel is not null && panelAt is { } measured && measured >= panelFloor && measured <= at &&
            (at - measured).TotalSeconds <= allowedGap;
        bool panelNew = panelRecent && (previousPanelAt is null || panelAt > previousPanelAt);
        var panelElapsed = (panelAt - previousPanelAt)?.TotalSeconds;
        if (panelRecent)
        {
            foreach (var entry in panel!.Clients)
                if (entry.Online && ClientKey(entry.Mac) is { } key)
                    freshPanel.TryAdd(key, entry);
        }
        else
        {
            previousPanelAt = null;
            previousPanel.Clear();
        }

        var result = new List<TelemetryJournalClientPoint>();
        foreach (string key in current.Keys.Union(freshPanel.Keys, StringComparer.Ordinal))
        {
            current.TryGetValue(key, out var client);
            freshPanel.TryGetValue(key, out var entry);
            previousPanel.TryGetValue(key, out var old);
            bool adjacent = panelNew && panelElapsed is > 0 && panelElapsed <= allowedGap && old is not null;
            bool reset = adjacent && (Decreased(entry?.TotalRx, old?.TotalRx) || Decreased(entry?.TotalTx, old?.TotalTx));
            ulong? rx = adjacent && !reset ? Delta(entry?.TotalRx, old?.TotalRx) : null;
            ulong? tx = adjacent && !reset ? Delta(entry?.TotalTx, old?.TotalTx) : null;
            string? accessPoint = PointLabel(client?.AccessPoint);
            bool continuous = previous?.Clients.TryGetValue(key, out string? previousPoint) == true &&
                previousPoint == accessPoint;
            result.Add(new(key, Signal(client?.Signal), accessPoint,
                Nonnegative(client?.RxMbps), Nonnegative(client?.TxMbps),
                panelNew ? Nonnegative(entry?.Rx / 125_000d) ?? Speed(rx, panelElapsed) : null,
                panelNew ? Nonnegative(entry?.Tx / 125_000d) ?? Speed(tx, panelElapsed) : null,
                rx, tx, reset || !continuous));
        }
        if (panelNew)
        {
            previousPanelAt = panelAt;
            previousPanel = freshPanel;
        }
        return result.ToArray();
    }

    private void ResetBaseline()
    {
        previous = null;
        previousPanel.Clear();
        previousPanelAt = null;
    }

    private static Link? FindWan(Snapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.Wan) || snapshot.Wan is "-" or "—") return null;
        var matches = snapshot.Interfaces.Where(link => link.Address.Split('/', 2)[0] == snapshot.Wan &&
            link.Received >= 0 && link.Sent >= 0).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private void Maintain(DateTimeOffset now, CancellationToken token)
    {
        DateTimeOffset cutoff = now.AddDays(-retentionDays);
        DateTimeOffset rawCutoff = now.AddDays(-1);
        DateTimeOffset slot = Bucket(now, SlotMinutes);
        if (lastMaintenance == slot) return;
        foreach (var file in Segments())
        {
            token.ThrowIfCancellationRequested();
            DateTimeOffset end = file.Start.AddMinutes(SlotMinutes);
            if (end <= cutoff)
            {
                File.Delete(file.Path);
                continue;
            }
            if (file.Start >= cutoff && end > rawCutoff) continue;
            if (ReadSegment(file.Path) is not { } segment) continue;
            var points = segment.Points.Where(point => point.From >= cutoff).ToArray();
            bool compact = !segment.Compacted && end <= rawCutoff;
            if (points.Length == 0) File.Delete(file.Path);
            else if (compact || points.Length != segment.Points.Length)
                WriteSegment(file.Path, segment with { Compacted = segment.Compacted || compact,
                    Points = compact ? PointsInBuckets(points).ToArray() : points });
        }
        TrimSize();
        lastMaintenance = slot;
    }

    private static IEnumerable<TelemetryJournalPoint> PointsInBuckets(TelemetryJournalPoint[] points)
    {
        int first = 0;
        for (int end = 1; end <= points.Length; end++)
        {
            if (end < points.Length && !points[end].BreakBefore && !points[end].Clients.Any(client => client.BreakBefore) &&
                Bucket(points[first].At, AggregateMinutes) == Bucket(points[end].At, AggregateMinutes))
                continue;
            yield return Combine(points[first..end]);
            first = end;
        }
    }

    private static TelemetryJournalPoint Combine(TelemetryJournalPoint[] points)
    {
        if (points.Length == 1) return points[0];
        var first = points[0];
        var clients = points.SelectMany(p => p.Clients).GroupBy(c => c.Key, StringComparer.Ordinal).Select(group =>
        {
            var list = group.ToArray();
            var locations = list.Select(p => p.AccessPoint).Distinct().ToArray();
            return new TelemetryJournalClientPoint(group.Key, Average(list.Select(p => p.RssiDbm)),
                locations.Length == 1 ? locations[0] : null, Average(list.Select(p => p.RxMbps)),
                Average(list.Select(p => p.TxMbps)), Average(list.Select(p => p.TrafficRxMbps)),
                Average(list.Select(p => p.TrafficTxMbps)), Sum(list.Select(p => p.ReceivedBytes)),
                Sum(list.Select(p => p.SentBytes)), list.Length != points.Length || locations.Length != 1 ||
                list.Any(p => p.BreakBefore));
        }).ToArray();
        return new(first.From, points[^1].At, points.Sum(p => p.Samples), first.BreakBefore,
            Average(points.Select(p => p.CpuPercent)), Average(points.Select(p => p.RamPercent)),
            Average(points.Select(p => p.WanRxMbps)), Average(points.Select(p => p.WanTxMbps)),
            Average(points.Select(p => p.ConfirmedClients)), Sum(points.Select(p => p.WanReceivedBytes)),
            Sum(points.Select(p => p.WanSentBytes)), clients);
    }

    private IEnumerable<DiskSegment> Segments() => new DirectoryInfo(directory).EnumerateFiles("*" + SegmentSuffix)
        .Select(file => DateTimeOffset.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), SegmentFormat,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start) &&
            !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? new DiskSegment(file.FullName, start.ToUniversalTime(), file.Length) : null)
        .OfType<DiskSegment>().OrderBy(file => file.Start);

    private Segment? ReadSegment(string path)
    {
        if (!File.Exists(path)) return null;
        RejectReparseFile(path);
        using var stream = File.OpenRead(path);
        try
        {
            var segment = JsonSerializer.Deserialize<Segment>(stream, JsonOptions);
            return segment is { Version: 1, Points: not null } &&
                segment.Points.All(p => p is { Samples: > 0, Clients: not null } && p.From <= p.At &&
                    SegmentPath(p.At) == path && p.Clients.All(c => c is not null && c.Key is { Length: 64 }))
                ? segment
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteSegment(string path, Segment segment)
    {
        // Same-directory replacement leaves the preceding complete segment readable
        // after a failed write or a process interruption.
        string temp = Path.Combine(directory, "pending");
        RejectReparseFile(temp);
        while (true)
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, segment, JsonOptions);
                if (stream.Length <= maxBytes)
                {
                    stream.Flush(flushToDisk: true);
                    break;
                }
            }
            if (segment.Points.Length <= 1)
            {
                File.Delete(temp);
                throw new IOException("Одна точка телеметрии превышает лимит журнала.");
            }
            segment = segment with { Points = segment.Points[(segment.Points.Length / 2)..] };
        }
        RejectReparseFile(path);
        File.Move(temp, path, overwrite: true);
    }

    private void TrimSize()
    {
        var files = Segments().ToArray();
        long remaining = files.Sum(file => file.Size);
        foreach (var file in files)
        {
            if (remaining <= maxBytes) break;
            File.Delete(file.Path);
            remaining -= file.Size;
        }
    }

    private FileStream OpenStore(CancellationToken token)
    {
        RejectReparseDirectories(directory);
        Directory.CreateDirectory(directory);
        RejectReparseDirectories(directory);
        string guard = Path.Combine(directory, "writer");
        RejectReparseFile(guard);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            FileStream stream;
            try
            {
                stream = new(guard, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) == 32 && timer.Elapsed < TimeSpan.FromSeconds(2))
            {
                Thread.Sleep(20);
                continue;
            }
            try
            {
                string pending = Path.Combine(directory, "pending");
                RejectReparseFile(pending);
                File.Delete(pending);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
    }

    private string SegmentPath(DateTimeOffset time) => Path.Combine(directory,
        Bucket(time, SlotMinutes).ToString(SegmentFormat, CultureInfo.InvariantCulture) + SegmentSuffix);

    private static DateTimeOffset Bucket(DateTimeOffset time, int minutes)
    {
        long ticks = time.UtcTicks;
        long width = TimeSpan.TicksPerMinute * minutes;
        return new(ticks - ticks % width, TimeSpan.Zero);
    }

    private static string DefaultRoot()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string user = identity.User?.Value ?? throw new IOException("Не удалось определить пользователя Windows.");
        return LocalData.Child("Telemetry",Hash(user));
    }

    private static string RequireDPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !LocalData.OnDisk(path))
            throw new IOException("Журнал телеметрии должен находиться на локальном диске.");
        return Path.GetFullPath(path);
    }

    private static void RejectReparseDirectories(string path)
    {
        for (DirectoryInfo? info = new(path); info is not null; info = info.Parent)
            if (IsReparse(info.FullName))
                throw new IOException("Переадресованный каталог журнала телеметрии недоступен.");
    }

    private static void RejectReparseFile(string path)
    {
        if (IsReparse(path)) throw new IOException("Переадресованный файл журнала телеметрии недоступен.");
    }

    private static bool IsReparse(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string? PointLabel(string? name) => name is "Flint 2" or "MikroTik AP" ? name : null;
    private static double? Signal(string? value) => int.TryParse(value, NumberStyles.Integer,
        CultureInfo.InvariantCulture, out int signal) && signal is >= -127 and < 0 ? signal : null;
    private static double? Percent(double? value) => value is >= 0 and <= 100 ? value : null;
    private static double? Nonnegative(double? value) => value is >= 0 and < double.PositiveInfinity ? value : null;
    private static double? Speed(ulong? delta, double? seconds) => delta.HasValue && seconds is > 0
        ? Nonnegative(delta.Value / seconds.Value / 125_000d) : null;
    private static bool Decreased(ulong? current, ulong? old) => current < old;
    private static ulong? Delta(ulong? current, ulong? old) => current >= old ? current - old : null;
    private static double? Average(IEnumerable<double?> values) => values.Average();

    private static ulong? Sum(IEnumerable<ulong?> values)
    {
        ulong? sum = null;
        foreach (ulong value in values.OfType<ulong>())
            sum = value > ulong.MaxValue - (sum ?? 0) ? ulong.MaxValue : (sum ?? 0) + value;
        return sum;
    }

    internal static void CheckOffline()
    {
        string parent = RequireDPath(Path.GetTempPath());
        RejectReparseDirectories(parent);
        string root = Path.Combine(parent, "flint-telemetry-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException("Путь автономной проверки телеметрии уже занят.");
        Directory.CreateDirectory(root);
        try { CheckStore(root).GetAwaiter().GetResult(); }
        finally
        {
            if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(parent))
                throw new IOException("Каталог автономной проверки находится вне временного каталога.");
            RejectReparseDirectories(root);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckStore(string root)
    {
        string mac = SyntheticMac(1);
        const string profileId = "test-router.example";
        var journal = new TelemetryJournal("test-edition", profileId, root: root);
        var t = Bucket(DateTimeOffset.UtcNow.AddHours(-2), SlotMinutes).AddMinutes(1);
        var interval = TimeSpan.FromSeconds(5);
        var wifi = new Client("test-wifi-device", "192.0.2.2", mac, "Подключён по Wi-Fi",
            "5", "-55", "Wi-Fi 6", 36, 5180, 80, 600, 400, false, "Flint 2");
        var lease = wifi with { Mac = SyntheticMac(2), Status = "Только DHCP", AccessPoint = "—" };
        var data = new Snapshot("test", "1", "test", 100, 25, 50, 100, 10, 100,
            false, "192.0.2.1", "-", "-", [new("eth0", "up", "192.0.2.1/24", null, null, 100, 200)],
            [wifi, lease]);
        var client = new ClientPanelEntry(mac, wifi.Name, wifi.Ip, true, 1, 125_000, 250_000, 100, 200);
        ClientPanelSnapshot Panel(ClientPanelEntry entry) => new([entry], null, null, null, null, null);
        Snapshot Advance(double uptime, long rx, long tx) => data with
        {
            Uptime = uptime, Interfaces = [data.Interfaces[0] with { Received = rx, Sent = tx }]
        };
        void Check(bool success, string scenario)
        {
            if (!success) throw new InvalidOperationException("Ошибка проверки журнала телеметрии: " + scenario);
        }

        await journal.RecordAsync(data, interval, t, clientPanel: Panel(client), clientPanelAt: t).ConfigureAwait(false);
        await journal.RecordAsync(Advance(105, 625_100, 1_250_200), interval, t.AddSeconds(5),
            clientPanel: Panel(client with { TotalRx = 300, TotalTx = 500 }), clientPanelAt: t.AddSeconds(5)).ConfigureAwait(false);
        await journal.RecordAsync(Advance(110, 625_200, 1_250_300), interval, t.AddSeconds(10),
            clientPanel: Panel(client with { TotalRx = 300, TotalTx = 500 }), clientPanelAt: t.AddSeconds(5)).ConfigureAwait(false);
        await journal.RecordAsync(Advance(110, 1, 1), interval, t.AddSeconds(10)).ConfigureAwait(false);
        await journal.MarkGapAsync(t.AddSeconds(11)).ConfigureAwait(false);
        await journal.RecordAsync(Advance(115, 625_300, 1_250_400), interval, t.AddSeconds(15)).ConfigureAwait(false);
        await journal.RecordAsync(Advance(120, 10, 20), interval, t.AddSeconds(20)).ConfigureAwait(false);
        await journal.RecordAsync(Advance(3, 900, 2_000), interval, t.AddSeconds(25)).ConfigureAwait(false);
        var reopened = new TelemetryJournal("test-edition", profileId, root: root);
        var points = await reopened.ReadAsync(t).ConfigureAwait(false);
        string? key = journal.ClientKey(mac);
        Check(points.Count == 6 && points[0].BreakBefore && points[0].WanReceivedBytes is null &&
            points[0].ConfirmedClients == 1 && points[0].CpuPercent == 25 && points[0].RamPercent == 50, "исходный снимок");
        Check(!points[1].BreakBefore && points[1].WanReceivedBytes == 625_000 && points[1].WanSentBytes == 1_250_000 &&
            points[1].WanRxMbps == 1 && points[1].WanTxMbps == 2, "WAN, байты и скорость");
        Check(key is not null && key == reopened.ClientKey(mac.Replace(':', '-')) && points[1].Clients.Single() is
            { AccessPoint: "Flint 2", RssiDbm: -55, RxMbps: 600, TxMbps: 400, ReceivedBytes: 200, SentBytes: 300,
                TrafficRxMbps: 1, TrafficTxMbps: 2 } detail && detail.Key == key &&
            points[2].Clients.Single().ReceivedBytes is null, "клиент и повтор снимка панели");
        Check(points.Skip(3).All(p => p.BreakBefore && p.WanReceivedBytes is null), "пауза и сбросы");
        foreach (var other in new[]
        {
            new TelemetryJournal("another-edition", profileId, root: root),
            new TelemetryJournal("test-edition", "another-profile", root: root)
        })
            Check((await other.ReadAsync(t).ConfigureAwait(false)).Count == 0 && other.ClientKey(mac) != key, "изоляция");

        string segmentPath = reopened.SegmentPath(t);
        string contents = File.ReadAllText(segmentPath);
        Check(!contents.Contains(mac, StringComparison.OrdinalIgnoreCase) && !contents.Contains(wifi.Name) &&
            !contents.Contains(wifi.Ip) && !segmentPath.Contains(profileId), "псевдонимы");
        string pending = Path.Combine(reopened.directory, "pending");
        File.WriteAllText(pending, "incomplete");
        Check((await reopened.ReadAsync(t).ConfigureAwait(false)).Count == 6 && !File.Exists(pending), "незавершённая запись");
        using (reopened.OpenStore(CancellationToken.None))
            reopened.Maintain(t.AddDays(2), CancellationToken.None);
        points = await reopened.ReadAsync(t).ConfigureAwait(false);
        Check(points.Count == 4 && points[0].Samples == 3 && points[0].WanReceivedBytes == 625_100 &&
            points[0].Clients.Single().ReceivedBytes == 200 && points.Skip(1).All(p => p.BreakBefore), "укрупнение");

        var damaged = new TelemetryJournal("test-edition", "corrupt-profile", root: root);
        await damaged.RecordAsync(data, interval, t).ConfigureAwait(false);
        File.WriteAllText(damaged.SegmentPath(t), "{");
        Check((await damaged.ReadAsync(t).ConfigureAwait(false)).Count == 0, "неполный сегмент");
        await damaged.RecordAsync(Advance(105, 300, 400), interval, t.AddSeconds(5)).ConfigureAwait(false);
        var afterDamage = (await damaged.ReadAsync(t).ConfigureAwait(false)).Single();
        Check(afterDamage.BreakBefore && afterDamage.WanReceivedBytes is null, "восстановление после повреждения");

        var overlapping = new TelemetryJournal("test-edition", "overlapping-profile", root: root);
        var otherWriter = new TelemetryJournal("test-edition", "overlapping-profile", root: root);
        await overlapping.RecordAsync(data, interval, t).ConfigureAwait(false);
        await otherWriter.RecordAsync(Advance(105, 300, 400), interval, t.AddSeconds(5)).ConfigureAwait(false);
        await overlapping.RecordAsync(Advance(110, 500, 600), interval, t.AddSeconds(10)).ConfigureAwait(false);
        Check((await overlapping.ReadAsync(t).ConfigureAwait(false)).All(p => p.BreakBefore && p.WanReceivedBytes is null),
            "соседние сеансы опроса");

        var month=new TelemetryJournal("duration-test",profileId,root:root);
        var origin=Bucket(DateTimeOffset.UtcNow.AddDays(-29).AddHours(-22),SlotMinutes);
        for(int i=0;i<30;i++){
            var stamp=origin.AddDays(i);
            for(int j=0;j<3;j++)
                await month.RecordAsync(Advance(50+j*5,200+j*20,400+j*10),interval,
                    stamp.AddSeconds(j*5)).ConfigureAwait(false);
        }
        var monthReopened=new TelemetryJournal("duration-test",profileId,root:root);
        var span=await monthReopened.ReadAsync(origin).ConfigureAwait(false);
        Check(span.Select(point=>point.At.UtcDateTime.Date).Distinct().Count()==30 &&
            span.Any(p=>p.Samples>1) && span[^1].At==origin.AddDays(29).AddSeconds(10),
            "30 календарных дат, свёртка и последняя точка");

        var limited = new TelemetryJournal("test-edition", profileId, 1, MinimumMaxBytes, root);
        var old = t.AddDays(-2);
        File.Copy(segmentPath, limited.SegmentPath(old));
        using (limited.OpenStore(CancellationToken.None))
            limited.Maintain(DateTimeOffset.UtcNow, CancellationToken.None);
        Check(!File.Exists(limited.SegmentPath(old)), "срок хранения");
        var fresh = Bucket(DateTimeOffset.UtcNow.AddHours(-1), SlotMinutes).AddMinutes(1);
        for (int i = 0; i < 16; i++)
            await limited.RecordAsync(Advance(100 + i * 5, 100 + i, 200 + i), interval,
                fresh.AddSeconds(i * 5)).ConfigureAwait(false);
        points = await limited.ReadAsync(fresh).ConfigureAwait(false);
        Check(points.Count is > 0 and < 16 && points[^1].At == fresh.AddSeconds(75) &&
            limited.Segments().Sum(f => f.Size) <= MinimumMaxBytes, "лимит объёма");
    }

    private static string SyntheticMac(byte suffix) => string.Join(':',
        new byte[] { 2, 0, 0, 0, 0, suffix }.Select(value => value.ToString("X2", CultureInfo.InvariantCulture)));
}
