// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;

namespace FlintBox;

internal sealed record LocalAccessState(bool? ForceHttps, bool? SecurityRule, int? SessionSeconds, int? FailedAttempts, int? LockoutSeconds)
{
    internal static LocalAccessState Read(NetworkConfig config)
    {
        if (config.Package != "oui-httpd" || config.Values.GetValueOrDefault("main") != "oui-httpd" ||
            config.Get("main", "inited") != "1")
            throw new InvalidDataException("Настройки доступны для инициализированной панели GL.iNet с известным форматом UCI.");

        return new(
            ReadFlag(config.Get("main", "redirect_https")),
            ReadFlag(config.Get("main", "security_rule")),
            ReadNumber(config.Get("main", "session_timeout"), 300),
            ReadNumber(config.Get("main", "max_login_fail"), 10),
            ReadNumber(config.Get("main", "login_fail_wait"), 600));
    }

    internal static NetworkPlan RequireHttps(NetworkConfig config)
    {
        if (Read(config).ForceHttps != false)
            throw new InvalidDataException("Изменение доступно при явно выключенном перенаправлении на HTTPS.");

        return new NetworkEdit(config).Set("main", "redirect_https", "1")
            .Build("Перенаправлять HTTP на HTTPS в панели GL.iNet? Проверьте вход по HTTPS до сохранения. Текущий сеанс панели может завершиться.");
    }

    internal static NetworkPlan Session(NetworkConfig config, string minutes)
    {
        var current = Read(config);
        int seconds = BoundedNumber(minutes, 1, 180, "Укажите от 1 до 180 минут.") * 60;
        if (seconds == current.SessionSeconds)
            throw new InvalidDataException("Панель уже использует этот таймаут.");

        return new NetworkEdit(config).Set("main", "session_timeout", seconds.ToString(CultureInfo.InvariantCulture))
            .Build("Применить таймаут автовыхода? Текущие сеансы панели могут завершиться.");
    }

    internal static NetworkPlan LoginLimits(NetworkConfig config, string attempts, string waitSeconds)
    {
        var current = Read(config);
        int maxFailed = BoundedNumber(attempts, 3, 10, "Укажите от 3 до 10 попыток входа.");
        int wait = BoundedNumber(waitSeconds, 60, 1800, "Укажите задержку от 60 до 1800 секунд.");
        if (current.FailedAttempts is not int currentAttempts || current.LockoutSeconds is not int currentWait ||
            maxFailed > currentAttempts || wait < currentWait)
            throw new InvalidDataException("Порог можно уменьшить, а время блокировки увеличить относительно текущих значений.");
        if (maxFailed == current.FailedAttempts && wait == current.LockoutSeconds)
            throw new InvalidDataException("Панель уже использует эти ограничения.");

        var edit = new NetworkEdit(config);
        if (maxFailed != current.FailedAttempts)
            edit.Set("main", "max_login_fail", maxFailed.ToString(CultureInfo.InvariantCulture));
        if (wait != current.LockoutSeconds)
            edit.Set("main", "login_fail_wait", wait.ToString(CultureInfo.InvariantCulture));

        return edit.Build($"Применить блокировку после {maxFailed} неудачных попыток входа с ожиданием {wait} с? Текущие сеансы панели могут завершиться.");
    }

    private static bool? ReadFlag(string? value) => value switch { "1" => true, "0" => false, _ => null };

    private static int? ReadNumber(string? value, int defaultValue)
    {
        if (value is null) return defaultValue;
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number > 0 ? number : null;
    }

    private static int BoundedNumber(string value, int minimum, int maximum, string error) =>
        ReadNumber(value, 0) is int number && number >= minimum && number <= maximum
            ? number : throw new InvalidDataException(error);
}
