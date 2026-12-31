// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

internal partial class FamilyWindow
{
    private readonly Func<CancellationToken, Task<FamilyAghHealth>>? readHealth;
    private readonly Func<Window, bool, CancellationToken, Task<FamilyAghView>>? readPanel;
    private DateTimeOffset? healthAt;
    private bool healthRequested;

    private void FirstHealth()
    {
        if (!healthRequested && !closed && Sections.IsEnabled && readHealth is not null)
            ReadHealth(this, new());
    }

    private void ClearHealth(string text)
    {
        healthAt = null;
        AghHealth.Text = text;
    }

    private async void ReadHealth(object sender, RoutedEventArgs e)
    {
        if (closed || readHealth is null || !Sections.IsEnabled) return;
        healthRequested = true;
        await Refresh(ClearHealth, readHealth, snapshot =>
        {
            healthAt = DateTimeOffset.Now;
            AghHealth.Text = $"Сводка SSH · {healthAt:T}\n{snapshot.Description}";
        });
    }

    internal static string? PanelPassword(Window? owner, string address, bool details)
    {
        var dialog = new Window
        {
            Title = "FlintBox · Вход в GL.iNet", Owner = owner, Width = 470,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        var body = new StackPanel { Margin = new Thickness(22) };
        dialog.Content = body;
        void Note(string text) => body.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        Note($"Панель GL.iNet · {address} · администратор");
        Note(details ? "Будут прочитаны общая статистика и рейтинги доменов и клиентов всей сети." :
            "Будет прочитана общая статистика сети без передачи доменов и клиентов на ПК.");
        Note("Введите пароль панели роутера. Он передаётся по SSH только для этого запроса и не сохраняется. Вход может завершить другой сеанс панели.");
        var input = new PasswordBox { MaxLength = 256 };
        System.Windows.Automation.AutomationProperties.SetName(input, "Пароль панели GL.iNet");
        body.Children.Add(input);
        var actions = new WrapPanel { Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        var submit = new Button { Content = "Войти и прочитать", IsDefault = true, IsEnabled = false, Margin = new Thickness(0,0,8,0) };
        actions.Children.Add(submit);
        actions.Children.Add(new Button { Content = "Отмена", IsCancel = true });
        body.Children.Add(actions);
        input.PasswordChanged += (_, _) => { using var value = input.SecurePassword; submit.IsEnabled = value.Length > 0; };
        submit.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { dialog.Activate(); input.Focus(); };
        try { return dialog.ShowDialog() == true ? input.Password : null; }
        finally { input.Clear(); }
    }

    private static void CheckPanelOffline()
    {
        int calls = 0, panels = 0;
        var fixture = new FamilyWindow("Стенд", () => true, () => [],
            _ => throw new InvalidOperationException(),
            (_, _, _) => throw new InvalidOperationException(), () => false, () => { },
            openAdGuard: true, health: _ =>
            {
                calls++;
                return Task.FromResult(new FamilyAghHealth(true, true, [(123, 1024)],
                    AghListenerOwners.AdGuardHome, AghListenerOwners.AdGuardHome, true, true));
            },
            panel: (_, details, _) =>
            {
                if (!details) panels++;
                return Task.FromException<FamilyAghView>(new AdGuardAccessException());
            });
        try
        {
            fixture.FirstHealth();
            fixture.FirstHealth();
            if (calls != 1 || panels != 0 || !fixture.AghHealth.Text.Contains("PID 123"))
                throw new InvalidOperationException("Сводка SSH должна открываться без входа в панель.");
            fixture.ReadAgh(fixture.PanelStatistics, new());
            if (panels != 1 || !fixture.AghHealth.Text.Contains("PID 123") ||
                !fixture.AghState.Text.Contains("отклонил доступ") || fixture.AghSummary.Text != "")
                throw new InvalidOperationException("Независимая сводка при отказе панели.");
            fixture.healthAt = DateTimeOffset.Now - SnapshotLifetime;
            fixture.Expire();
            if (fixture.AghHealth.Text.Contains("PID")) throw new InvalidOperationException("Устаревший снимок SSH.");
        }
        finally { fixture.Close(); }
    }
}
