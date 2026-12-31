// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private NetworkSettingsDialog? timerWindow;

    private void OpenSystemTimers()
    {
        if (timerWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var dialog = CreateNetworkDialog($"Система · Расписания · {profile.Name}");
        timerWindow = dialog;
        dialog.Closed += (_, _) => timerWindow = null;
        Display(null);
        dialog.Show();

        void Display(SystemTimerData? snapshot)
        {
            dialog.Clear();
            dialog.Button("Обновить с роутера", Refresh);
            if (snapshot is null) return;

            dialog.Explain($"Время роутера при чтении · {snapshot.Clock:dd.MM.yyyy HH:mm:ss zzz}");
            if (!snapshot.Active)
                dialog.Explain("Штатный планировщик отключён глобально. Доступен просмотр сохранённых параметров.");
            else if (!snapshot.RuntimeMatches)
                dialog.Explain("Проверьте службу GL.iNet, действующий cron и возможные дубли заданий. До устранения расхождений доступен просмотр.");
            bool clockAligned = (DateTimeOffset.UtcNow - snapshot.Clock).Duration() <= TimeSpan.FromMinutes(2);
            if (!clockAligned) dialog.Explain("Время роутера расходится с часами ПК. Перед изменением расписания проверьте часы.");
            string? observation = LocalObservation.BlockReason();
            if (observation is not null) dialog.Explain(observation);

            bool editable = CanEditNetwork() && snapshot.Active && snapshot.RuntimeMatches && clockAligned && observation is null;
            AddSchedule("Светодиоды", SystemTimerKind.Led, snapshot.Led);
            AddSchedule("Перезагрузка", SystemTimerKind.Reboot, snapshot.Reboot);

            void AddSchedule(string title, SystemTimerKind kind, SystemTimerSchedule current)
            {
                dialog.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new(0, 14, 0, 4) });
                var enabled = new CheckBox { Content = "Выполнять по расписанию", IsChecked = current.Enabled, IsEnabled = editable };
                dialog.Add(enabled);
                bool led = kind == SystemTimerKind.Led;
                if (led) dialog.Explain("В выбранные дни срабатывают обе команды. Для ночного отключения укажите выключение вечером и включение утром.");

                var first = dialog.Field(led ? "Включение (ЧЧ:ММ)" : "Перезагрузка (ЧЧ:ММ)", SystemTimerData.FormatTime(current.First));
                first.MaxLength = 5;
                TextBox? last = null;
                if (current.Last is TimeOnly off)
                {
                    last = dialog.Field("Выключение (ЧЧ:ММ)", SystemTimerData.FormatTime(off));
                    last.MaxLength = 5;
                }

                var weekdays = new WrapPanel { Margin = new(0, 4, 0, 2) };
                var checks = new CheckBox[7];
                for (int day = 1; day <= 7; day++)
                {
                    int index = day % 7;
                    var box = new CheckBox { Content = SystemTimerData.DayLabels[index], Margin = new(0, 0, 12, 4),
                        IsChecked = current.RunsOn((DayOfWeek)index) };
                    checks[index] = box;
                    weekdays.Children.Add(box);
                }
                dialog.Add(weekdays);

                void UpdateFields()
                {
                    first.IsEnabled = editable && enabled.IsChecked == true;
                    if (last is not null) last.IsEnabled = first.IsEnabled;
                    weekdays.IsEnabled = first.IsEnabled;
                }
                enabled.Checked += (_, _) => UpdateFields();
                enabled.Unchecked += (_, _) => UpdateFields();
                UpdateFields();

                if (!editable) return;
                dialog.Button(led ? "Сохранить расписание LED" : "Сохранить расписание перезагрузки", async token =>
                {
                    var requested = current with { Enabled = false };
                    if (enabled.IsChecked == true)
                    {
                        int days = 0;
                        for (int day = 0; day < checks.Length; day++)
                            if (checks[day].IsChecked == true) days |= 1 << day;
                        requested = new(true, SystemTimerSchedule.ParseTime(first.Text),
                            last is null ? null : SystemTimerSchedule.ParseTime(last.Text), days);
                    }
                    string destination = $"{profile.Name} · {profile.Address}";
                    var plan = snapshot.Plan(kind, requested, DateTimeOffset.UtcNow, destination);
                    string result = await dialog.Apply(dialog, plan, token);
                    Display(null);
                    dialog.ShowMessage(result + " Для просмотра действующего состояния обновите расписания.");
                });
            }
        }

        async Task Refresh(CancellationToken token)
        {
            if (session is null || failed || deviceOperation)
                throw new InvalidOperationException("Дождитесь подключения и завершения текущей операции.");
            var activeSession = session;
            if (!GetOperationPassword(out var password)) throw new OperationCanceledException();
            var snapshot = await Operations.ReadSystemTimers(password, token);
            token.ThrowIfCancellationRequested();
            if (failed || session != activeSession)
                throw new InvalidOperationException("Сеанс изменился. Обновите расписания.");
            Display(snapshot);
        }
    }
}
