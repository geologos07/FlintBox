// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record FamilyWriteValue(string? Name, string? Category, string? Schedule)
{
    internal static readonly FamilyWriteValue Empty = new(null, null, null);

    internal static FamilyWriteValue Profile(string name, string? category, IEnumerable<FamilyDowntime> schedule) =>
        new(name, category, string.Join(',', schedule.OrderBy(window => window.Day).Select(window =>
            FormattableString.Invariant($"{(int)window.Day}:{window.Start:HHmm}-{window.End:HHmm}"))));

    internal FamilyDowntime[] ReadSchedule()
    {
        if (string.IsNullOrEmpty(Schedule)) return [];
        string[] entries = Schedule.Split(',');
        if (entries.Length > 7) throw new InvalidDataException("Некорректное семейное расписание.");
        int previous = -1;
        var windows = new List<FamilyDowntime>();
        foreach (var entry in entries)
        {
            if (entry.Length != 11 || entry[1] != ':' || entry[6] != '-' ||
                entry[0] is < '0' or > '6' || entry[0] - '0' <= previous ||
                !TimeOnly.TryParseExact(entry.AsSpan(2, 4), "HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
                !TimeOnly.TryParseExact(entry.AsSpan(7, 4), "HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || start == end)
                throw new InvalidDataException("Некорректное семейное расписание.");
            previous = entry[0] - '0';
            windows.Add(new((DayOfWeek)previous, start, end));
        }
        return windows.ToArray();
    }
}

internal sealed record FamilyWriteSnapshot(FamilyRevision<FamilyWriteValue> State, bool Writable,
    FamilyAclDecision Acl, DateTimeOffset? RouterClock, string[] Categories)
{
    internal static readonly JsonSerializerOptions WireJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static bool ValidKey(string? value) => value is { Length: > 0 and <= 64 } &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant);

    internal static FamilyWriteSnapshot Parse(string json, string kind, string target, DateTimeOffset now)
    {
        if (json.Length is 0 or > 131072) throw new InvalidDataException("Недоступен адаптер семейного сервиса.");
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (kind != "profile" || root.GetProperty("schema").GetInt32() != 1 || root.GetProperty("kind").GetString() != kind ||
            root.GetProperty("target").GetString() != target || root.GetProperty("revision").GetString() is not string revision ||
            revision.Length != 64 || revision.Any(ch => !char.IsAsciiHexDigitLower(ch)))
            throw new InvalidDataException("Неизвестный формат снимка семейного сервиса.");

        var value = root.GetProperty("value").Deserialize<FamilyWriteValue>(WireJson) ??
            throw new InvalidDataException("Семейный сервис не вернул текущую настройку.");
        bool writable = root.GetProperty("writable").GetBoolean();
        bool effective = root.GetProperty("effective").GetBoolean();
        var catalog = root.GetProperty("categories").Deserialize<string[]>() ?? [];
        if (catalog.Length > 256 || catalog.Any(category => !ValidKey(category)) ||
            catalog.Distinct(StringComparer.Ordinal).Count() != catalog.Length ||
            value.Name is not null && (string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 64 ||
                value.Name.Any(char.IsControl) || value.Schedule is null ||
                value.Category is not null && !catalog.Contains(value.Category, StringComparer.Ordinal)) ||
            value.Name is null && value != FamilyWriteValue.Empty)
            throw new InvalidDataException("Некорректный снимок семейного профиля.");
        value.ReadSchedule();
        var acl = root.GetProperty("acl").GetString() switch
        {
            "allowed" => FamilyAclDecision.Allowed,
            "denied" => FamilyAclDecision.Denied,
            _ => FamilyAclDecision.Unknown
        };
        var clockInput = root.GetProperty("clock");
        DateTimeOffset? clock = clockInput.ValueKind == JsonValueKind.String && clockInput.TryGetDateTimeOffset(out var observedClock) &&
            (observedClock - now).Duration() <= TimeSpan.FromSeconds(15) ? observedClock : null;
        return new(new(revision, value, effective), writable && clock is not null && acl != FamilyAclDecision.Unknown,
            acl, clock, catalog);
    }
}

internal sealed class FamilyWriteTransport(Func<string, string, string, FamilyWriteValue?, CancellationToken, Task<string>> invoke,
    string kind, string target) : IFamilyChangeTransport<FamilyWriteValue>
{
    internal FamilyWriteSnapshot? Snapshot { get; private set; }
    internal const string Read = "read";

    async Task<FamilyRevision<FamilyWriteValue>> IFamilyChangeTransport<FamilyWriteValue>.Read(CancellationToken token)
    {
        Snapshot = null;
        var json = await invoke(kind, target, Read, null, token);
        Snapshot = FamilyWriteSnapshot.Parse(json, kind, target, DateTimeOffset.UtcNow);
        return Snapshot.State;
    }

    public async Task<FamilyWriteReply> CompareAndWrite(string expectedRevision, FamilyWriteValue value, CancellationToken token)
    {
        if (Snapshot is not { Writable: true, State.Effective: true } view)
            return FamilyWriteReply.Forbidden;
        if (value.Category is not null && !view.Categories.Contains(value.Category, StringComparer.Ordinal))
            return FamilyWriteReply.Conflict;
        return (await invoke(kind, target, expectedRevision, value, token)) switch
        {
            "FBX_FAMILY accepted" => FamilyWriteReply.Accepted,
            "FBX_FAMILY conflict" => FamilyWriteReply.Conflict,
            "FBX_FAMILY forbidden" or "FBX_FAMILY unavailable" => FamilyWriteReply.Forbidden,
            _ => throw new InvalidDataException("Не получен результат семейной операции.")
        };
    }
}

#if !FLINTBOX_TESTS
internal sealed partial class DeviceOperations
{
    internal Task<string> RunFamilyWriteAdapter(string? password, string kind, string target, string revision,
        FamilyWriteValue? value, CancellationToken token)
    {
        RequireUci(value is null ? DeviceOperation.ConfigRead : DeviceOperation.ConfigChange);
        if (value is not null && LocalObservation.BlockReason() is string block) throw new InvalidDataException(block);
        return Router.RunFamilyWriteAdapter(Connection, password, kind, target, revision, value, token);
    }
}

public sealed partial class Router
{
    internal static Task<string> RunFamilyWriteAdapter(Profile profile, string? password, string kind, string target,
        string revision, FamilyWriteValue? value, CancellationToken token)
    {
        if (kind != "profile" || target != FamilyProfilesView.CanonicalMac(target) ||
            (value is null ? revision != FamilyWriteTransport.Read : revision.Length != 64 || revision.Any(ch => !char.IsAsciiHexDigitLower(ch))))
            throw new InvalidDataException("Некорректная цель семейной операции.");
        string payload = value is null ? "-" : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value, FamilyWriteSnapshot.WireJson));
        string command = NetworkChangesScripts.Common + "\nset -- " + string.Join(' ',
            new[] { kind, target, revision, payload, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) }
            .Select(MaintenanceArg)) + "\nFLINTBOX_FAMILY_SCRIPT=" + MaintenanceArg(MaintenanceScript("family-write.lua")) +
            "\nexport FLINTBOX_FAMILY_COMMIT_GUARD=" + MaintenanceArg(NetworkChangesScripts.Common + "\n" + MaintenanceScript("family-guard.sh")) +
            "\n" + MaintenanceScript("family-write.sh");
        return RunNetworkScriptWithTimeout(profile, password, command, token, true, 44);
    }
}
#endif
