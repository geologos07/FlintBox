// SPDX-License-Identifier: MPL-2.0
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record FamilyGroupView(string Name, bool Enabled, string[] Macs, string[] Categories,
    bool ScheduleEnabled, FamilyDowntime[] Schedule)
{
    internal bool GroupTarget { get; init; }
    public override string ToString() => $"{Name} · {(Enabled ? "включён" : "выключен")} · " +
        (GroupTarget ? "группа устройств" : $"устройств: {Macs.Length}");
}

internal sealed record FamilyProfilesView(bool Enabled, FamilyGroupView[] Groups, string[] Categories)
{
    internal static FamilyProfilesView Read(string config, string catalog)
    {
        using var settings = FamilyWire.Parse(config);
        using var apps = FamilyWire.Parse(catalog);
        var root = settings.RootElement;
        var groups = FamilyWire.List(root.GetProperty("groups"), 10).Select(ReadGroup).ToArray();
        return new(FamilyWire.Flag(root, "enable"), groups, FamilyWire.List(apps.RootElement, 256)
            .Select(c => FamilyWire.Label(c, 64)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    private static FamilyGroupView ReadGroup(JsonElement item)
    {
        var days = FamilyWire.Label(item.GetProperty("schedules_days"), 16);
        if (days is not ("everyday" or "customize"))
            throw new InvalidDataException("Неизвестный режим расписания.");
        var schedule = new List<FamilyDowntime>();
        var seen = new HashSet<int>();
        foreach (var window in FamilyWire.List(item.GetProperty("schedules"), 7))
        {
            long number = FamilyWire.Count(window.GetProperty("week"));
            if ((days == "everyday" ? number != 0 : number is < 1 or > 7) || !seen.Add((int)number))
                throw new InvalidDataException("Некорректный день расписания.");
            if (!FamilyWire.Flag(window, "enabled"))
                continue;
            var start = TimeOnly.ParseExact(FamilyWire.Label(window.GetProperty("begin"), 5), "HH:mm", CultureInfo.InvariantCulture);
            var end = TimeOnly.ParseExact(FamilyWire.Label(window.GetProperty("end"), 5), "HH:mm", CultureInfo.InvariantCulture);
            if (number == 0)
                schedule.AddRange(Enum.GetValues<DayOfWeek>().Select(day => new FamilyDowntime(day, start, end)));
            else
                schedule.Add(new((DayOfWeek)(number % 7), start, end));
        }
        var macs = FamilyWire.List(item.GetProperty("macs"), 256)
            .Select(m => CanonicalMac(FamilyWire.Label(m, 17)) ?? throw new InvalidDataException("Некорректный MAC.")).ToArray();
        if (macs.Distinct(StringComparer.Ordinal).Count() != macs.Length)
            throw new InvalidDataException("Повтор MAC в профиле.");
        return new(FamilyWire.Label(item.GetProperty("name"), 64), FamilyWire.Flag(item, "enabled"), macs,
            FamilyWire.List(item.GetProperty("category"), 256).Select(c => FamilyWire.Label(c, 64)).ToArray(),
            FamilyWire.Flag(item, "schedules_enabled"), [.. schedule])
            { GroupTarget = item.TryGetProperty("groupTarget", out var target) && target.GetBoolean() };
    }

    internal static string? CanonicalMac(string value)
    {
        if (!Regex.IsMatch(value, @"\A(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\z", RegexOptions.CultureInvariant) ||
            (Convert.ToInt32(value[..2], 16) & 1) != 0 || value == "00:00:00:00:00:00")
            return null;
        return value.ToUpperInvariant();
    }
}

internal enum FamilyRanking { Domains, Clients, BlockedDomains }

internal sealed record FamilyAghView(int RetentionDays, string Unit, long Total, long Blocked, long[] Buckets,
    ImmutableDictionary<FamilyRanking, ImmutableArray<AghRankingRow>> Rankings)
{
    private const long DayMs=86400000;
    internal long RetentionMilliseconds { get; init; } = RetentionDays*DayMs;
    internal string RetentionLabel => RetentionMilliseconds%DayMs==0 ? $"{RetentionMilliseconds/DayMs} дн." :
        RetentionMilliseconds%3600000==0 ? $"{RetentionMilliseconds/3600000} ч" :
        TimeSpan.FromMilliseconds(RetentionMilliseconds).ToString("c",CultureInfo.InvariantCulture);

    private static long Interval(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {
            if(value.EnumerateObject().Count()!=1 || !value.TryGetProperty("intervalMs",out var field))
                throw new InvalidDataException("Период статистики AdGuard Home неизвестен.");
            return FamilyWire.Count(field);
        }
        long days=FamilyWire.Count(value);
        return days<=3650 ? days*DayMs : 0;
    }

    internal static FamilyAghView Read(string before, string statistics, string after, AghStatisticsAccess access)
    {
        if (access.ProfileId is not null || !access.ReadAggregate)
            throw new InvalidOperationException("Сеанс не разрешает глобальную статистику AdGuard Home.");
        using var info = FamilyWire.Parse(before);
        using var confirmed = FamilyWire.Parse(after);
        long period = Interval(info.RootElement);
        if (period is < 1 or > 3650*DayMs || info.RootElement.ValueKind!=confirmed.RootElement.ValueKind ||
            period!=Interval(confirmed.RootElement))
            throw new InvalidDataException("Период AdGuard Home изменился или не распознан.");
        using var stats = FamilyWire.Parse(statistics);
        var root = stats.RootElement;
        var unit = FamilyWire.Label(root.GetProperty("time_units"), 5);
        if (unit is not ("hours" or "days"))
            throw new InvalidDataException("Неизвестная единица отчёта AdGuard Home.");
        long total = FamilyWire.Count(root.GetProperty("num_dns_queries"));
        long blocked = FamilyWire.Count(root.GetProperty("num_blocked_filtering"));
        if (blocked > total)
            throw new InvalidDataException("Счётчики AdGuard Home противоречат друг другу.");
        var buckets = FamilyWire.List(root.GetProperty("dns_queries"), 4096).Select(FamilyWire.Count).ToArray();
        var rankings = ImmutableDictionary.CreateBuilder<FamilyRanking, ImmutableArray<AghRankingRow>>();
        if (access.ReadDetails)
        {
            foreach (var (type, key) in new[] { (FamilyRanking.Domains, "top_queried_domains"),
                         (FamilyRanking.Clients, "top_clients"), (FamilyRanking.BlockedDomains, "top_blocked_domains") })
            {
                var rows = FamilyWire.List(root.GetProperty(key), 2048).Select(entry =>
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Неизвестная строка рейтинга AdGuard Home.");
                    var fields = entry.EnumerateObject().Take(2).ToArray();
                    if (fields.Length != 1)
                        throw new InvalidDataException("Неизвестная строка рейтинга AdGuard Home.");
                    return new AghRankingRow(FamilyWire.ValidateLabel(fields[0].Name, 253), FamilyWire.Count(fields[0].Value));
                }).OrderByDescending(row => row.Count).ThenBy(row => row.Label, StringComparer.Ordinal).ToImmutableArray();
                rankings.Add(type, rows);
            }
        }
        return new((int)(period/DayMs), unit, total, blocked, buckets, rankings.ToImmutable()) { RetentionMilliseconds=period };
    }

    internal decimal RecentQueries(int buckets)
    {
        if (buckets <= 0 || buckets > Buckets.Length)
            throw new ArgumentOutOfRangeException(nameof(buckets));
        decimal total = 0;
        foreach (long count in Buckets.AsSpan(Buckets.Length - buckets))
            total += count;
        return total;
    }
}

internal static class FamilyWire
{
    internal static JsonDocument Parse(string response)
    {
        if (response.Length is < 1 or > 131072)
            throw new InvalidDataException("Ответ семейного сервиса недоступен.");
        return JsonDocument.Parse(response, new JsonDocumentOptions { MaxDepth = 12 });
    }

    internal static JsonElement.ArrayEnumerator List(JsonElement source, int max)
    {
        if (source.ValueKind != JsonValueKind.Array || source.GetArrayLength() > max)
            throw new InvalidDataException("Неизвестный формат списка семейного сервиса.");
        return source.EnumerateArray();
    }

    internal static bool Flag(JsonElement root, string key) => root.GetProperty(key).GetBoolean();

    internal static long Count(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Number || !source.TryGetInt64(out long value) || value < 0)
            throw new InvalidDataException("Неизвестный формат счётчика семейного сервиса.");
        return value;
    }

    internal static string Label(JsonElement source, int max) => ValidateLabel(source.GetString(), max);

    internal static string ValidateLabel(string? value, int max)
    {
        if (value is null || value.Length > max || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new InvalidDataException("Неизвестный формат подписи семейного сервиса.");
        return value;
    }
}
