// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;

public partial class MainWindow
{
    private void AppendLocalAccess(NetworkSettingsDialog dialog)
    {
        dialog.Button("Панель GL.iNet · HTTPS и безопасность входа", async token =>
        {
            var config = await dialog.Read("oui-httpd", token);
            var settings = LocalAccessState.Read(config);
            dialog.Explain($"Перенаправление HTTP на HTTPS · {Flag(settings.ForceHttps)}");
            dialog.Explain($"Правило безопасности входа · {Flag(settings.SecurityRule)}");

            if (settings.ForceHttps == false)
                dialog.ApplyButton("Включить перенаправление на HTTPS", () => LocalAccessState.RequireHttps(config));

            string? existingMinutes = settings.SessionSeconds is int seconds && seconds % 60 == 0 ? (seconds / 60).ToString() : null;
            if (existingMinutes is null && settings.SessionSeconds is int nonstandard)
                dialog.Explain($"Текущий таймаут автовыхода · {nonstandard} с");
            var timeout = dialog.Field("Автовыход из панели после закрытия или приостановки страницы, 1–180 мин", existingMinutes);
            dialog.ApplyButton("Сохранить таймаут автовыхода", () => LocalAccessState.Session(config, timeout.Text));

            dialog.Explain("Порог можно уменьшить, а время блокировки увеличить. После применения может потребоваться снова войти в панель.");
            var attempts = dialog.Field("Порог неудачных попыток входа, 3–10", settings.FailedAttempts?.ToString());
            var wait = dialog.Field("Ожидание после блокировки, 60–1800 с", settings.LockoutSeconds?.ToString());
            dialog.ApplyButton("Сохранить ограничения входа", () => LocalAccessState.LoginLimits(config, attempts.Text, wait.Text));
        });
    }

    private static string Flag(bool? value) => value switch { true => "включено", false => "выключено", _ => "не определено" };
}
