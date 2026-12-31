// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace FlintBox;

internal enum SystemTimerKind { Led, Reboot }

internal sealed record SystemTimerSchedule(bool Enabled, TimeOnly First, TimeOnly? Last, int Days)
{
    internal bool RunsOn(DayOfWeek day) => (Days & (1 << (int)day)) != 0;

    internal static TimeOnly ParseTime(string value) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time : throw new InvalidDataException("Укажите время в формате ЧЧ:ММ (00:00–23:59).");

    internal DateTime Next(DateTime localNow)
    {
        for (int day = 0; day <= 7; day++)
        {
            var date = localNow.Date.AddDays(day);
            var occurrence = date.Add(First.ToTimeSpan());
            if (RunsOn(date.DayOfWeek) && occurrence >= localNow) return occurrence;
        }
        throw new InvalidDataException("Выберите хотя бы один день недели.");
    }
}

internal sealed record SystemTimerData(NetworkConfig Config, DateTimeOffset Clock, bool Active, bool RuntimeMatches,
    SystemTimerSchedule Led, SystemTimerSchedule Reboot)
{
    internal const string Package = "gl_timer";

    internal static SystemTimerData Parse(string response)
    {
        var lines = response.Split('\n');
        if (lines.Length != 7 || lines[^1] != "FBX_TIMER OK" ||
            !Regex.IsMatch(lines[0], @"\Adigest [a-f0-9]{64}\z") ||
            !lines[1].StartsWith("clock ", StringComparison.Ordinal) ||
            !DateTimeOffset.TryParseExact(lines[1][6..], "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var clock) ||
            lines[2] is not ("global 0" or "global 1") || lines[3] is not ("runtime 0" or "runtime 1"))
            throw new InvalidDataException("Не удалось подтвердить формат настроек и часы штатного планировщика GL.iNet.");

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var led = ReadSchedule(lines[4], "led", true, values);
        var reboot = ReadSchedule(lines[5], "reboot", false, values);
        return new(new(Package, lines[0][7..], values), clock, lines[2] == "global 1", lines[3] == "runtime 1", led, reboot);
    }

    private static SystemTimerSchedule ReadSchedule(string row, string section, bool led, Dictionary<string, string> values)
    {
        var fields = row.Split(' ');
        int weekIndex = led ? 6 : 4;
        if (fields.Length != weekIndex + 1 || fields[0] != section || fields[1] is not ("0" or "1"))
            throw new InvalidDataException("Формат расписания на роутере не поддерживается.");

        TimeOnly ReadTime(string hourName, string minuteName, int hourIndex)
        {
            if (!int.TryParse(fields[hourIndex], NumberStyles.None, CultureInfo.InvariantCulture, out int hour) ||
                !int.TryParse(fields[hourIndex + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int minute) ||
                hour is < 0 or > 23 || minute is < 0 or > 59 ||
                fields[hourIndex].Length > 2 || fields[hourIndex + 1].Length > 2)
                throw new InvalidDataException("На роутере найдено некорректное время расписания.");
            values[$"{section}.{hourName}"] = fields[hourIndex];
            values[$"{section}.{minuteName}"] = fields[hourIndex + 1];
            return new(hour, minute);
        }

        int days = 0;
        foreach (var day in fields[weekIndex].Split(','))
        {
            if (day.Length != 1 || day[0] is < '0' or > '6' || (days & (1 << (day[0] - '0'))) != 0)
                throw new InvalidDataException("На роутере найден непредусмотренный набор дней недели.");
            days |= 1 << (day[0] - '0');
        }
        TimeOnly first = led ? ReadTime("turnon_hour", "turnon_min", 2) : ReadTime("hour", "min", 2);
        TimeOnly? last = led ? ReadTime("turnoff_hour", "turnoff_min", 4) : null;
        if (fields[1] == "1" && first == last)
            throw new InvalidDataException("Действующее расписание LED содержит совпадающие времена.");
        values[$"{section}.week"] = fields[weekIndex].Replace(',', ' ');
        values[$"{section}.enable"] = fields[1];
        return new(fields[1] == "1", first, last, days);
    }

    internal NetworkPlan Plan(SystemTimerKind kind, SystemTimerSchedule proposed, DateTimeOffset now, string device)
    {
        if (!Active || !RuntimeMatches)
            throw new InvalidDataException("Изменение доступно при работающем согласованном планировщике GL.iNet.");
        if (proposed.Days is < 1 or > 127)
            throw new InvalidDataException("Выберите хотя бы один день недели.");
        var current = kind switch
        {
            SystemTimerKind.Led => Led,
            SystemTimerKind.Reboot => Reboot,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (proposed.Enabled && kind == SystemTimerKind.Led && (proposed.Last is null || proposed.First == proposed.Last))
            throw new InvalidDataException("Укажите разные времена включения и выключения светодиодов.");
        if ((proposed with { Last = kind == SystemTimerKind.Reboot ? null : proposed.Last }) == current ||
            !proposed.Enabled && !current.Enabled)
            throw new InvalidDataException("Расписание уже имеет эти параметры.");

        string section = kind == SystemTimerKind.Led ? "led" : "reboot";
        var edit = new NetworkEdit(Config).Set(section, "enable", proposed.Enabled ? "1" : "0");
        string heading = kind == SystemTimerKind.Led ? "Расписание светодиодов" : "Расписание перезагрузки";
        string description = $"{device}\n{heading} · отключить";
        if (proposed.Enabled)
        {
            string week = string.Join(" ", Enumerable.Range(0, 7).Where(d => proposed.RunsOn((DayOfWeek)d)));
            edit.Set(section, "week", week);
            string dayLabels = string.Join(", ", Enumerable.Range(1, 7).Select(day => day % 7)
                .Where(day => proposed.RunsOn((DayOfWeek)day)).Select(day => DayLabels[day]));
            if (kind == SystemTimerKind.Led)
            {
                ApplyTime("turnon_hour", "turnon_min", proposed.First);
                ApplyTime("turnoff_hour", "turnoff_min", proposed.Last!.Value);
                description = $"{device}\n{heading} · {dayLabels}\n" +
                    $"Включение {FormatTime(proposed.First)}, выключение {FormatTime(proposed.Last.Value)} по времени роутера.";
            }
            else
            {
                DateTime localNow = now.ToOffset(Clock.Offset).DateTime;
                var next = proposed.Next(localNow);
                if (next - localNow < TimeSpan.FromMinutes(5))
                    throw new InvalidDataException("Выберите время следующей перезагрузки не раньше чем через 5 минут.");
                ApplyTime("hour", "min", proposed.First);
                description = $"{device}\n{heading} · {dayLabels}, {FormatTime(proposed.First)} по времени роутера\n" +
                    $"Ближайшее срабатывание по текущему UTC-смещению · {next:dd.MM.yyyy HH:mm}. Связь со всеми клиентами временно прервётся.";
            }
        }
        return edit.Build(description);

        void ApplyTime(string hour, string minute, TimeOnly time)
        {
            edit.Set(section, hour, time.Hour.ToString("00", CultureInfo.InvariantCulture));
            edit.Set(section, minute, time.Minute.ToString("00", CultureInfo.InvariantCulture));
        }
    }

    internal static string FormatTime(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    internal static readonly string[] DayLabels = ["Вс", "Пн", "Вт", "Ср", "Чт", "Пт", "Сб"];
}
