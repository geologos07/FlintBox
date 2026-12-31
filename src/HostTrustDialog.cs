// SPDX-License-Identifier: MPL-2.0
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FlintBox;

internal sealed class HostTrustDialog : Window
{
    const string UnknownTitle = "Новый ключ устройства SSH";
    const string ChangedTitle = "Ключ устройства SSH изменился";
    const string ChangedWarning =
        "Устройство предъявило другой ключ. Это возможно после переустановки, замены устройства или при подключении к чужому устройству. Продолжайте только после независимой сверки нового отпечатка.";

    readonly Button cancel;
    readonly Button remember;
    readonly Button once;
    readonly CheckBox verified;
    readonly TextBlock? warning;
    readonly TextBox currentFingerprint;
    readonly TextBox? previousFingerprint;
    bool rememberKey;

    HostTrustDialog(HostState state, string endpoint, string algorithm, string fingerprint, string? previous, bool sendsPassword)
    {
        bool changed = state == HostState.Changed;
        var area = SystemParameters.WorkArea;
        Title = changed ? ChangedTitle : UnknownTitle;
        Width = Math.Min(650, area.Width);
        MaxHeight = area.Height;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "Flint.Window");
        SetResourceReference(ForegroundProperty, "Flint.Foreground");
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = Title, FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        });
        if (changed)
        {
            warning = new TextBlock
            {
                Text = sendsPassword ? ChangedWarning + "\nПосле подтверждения FlintBox передаст пароль по SSH." : ChangedWarning,
                Foreground = FlintAppearance.ColorBrush("Warning"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0)
            };
            body.Children.Add(warning);
        }

        body.Children.Add(new TextBlock
        {
            Text = $"Адрес и порт   {endpoint}\nТип ключа   {algorithm}",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0)
        });
        if (previous != null)
            previousFingerprint = AddFingerprint(body, "Предыдущий отпечаток", previous);
        currentFingerprint = AddFingerprint(body, changed ? "Новый отпечаток" : "Отпечаток устройства", fingerprint);
        body.Children.Add(new TextBlock
        {
            Text = "Сверьте отпечаток с данными устройства или запросите его у администратора по доверенному каналу.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = FlintAppearance.ColorBrush("Muted"),
            Margin = new Thickness(0, 12, 0, 6)
        });
        verified = new CheckBox
        {
            Content = new TextBlock { Text = "Я сверил отпечаток", TextWrapping = TextWrapping.Wrap },
            Foreground = FlintAppearance.ColorBrush("Foreground"),
            Margin = new Thickness(0, 4, 0, 4)
        };
        body.Children.Add(verified);

        remember = MakeButton("Доверять и подключиться");
        once = MakeButton("Только один раз");
        cancel = MakeButton("Отмена");
        cancel.IsDefault = true;
        cancel.IsCancel = true;
        remember.IsEnabled = once.IsEnabled = false;
        verified.Checked += (_, _) => remember.IsEnabled = once.IsEnabled = true;
        verified.Unchecked += (_, _) => remember.IsEnabled = once.IsEnabled = false;
        remember.Click += (_, _) => Accept(true);
        once.Click += (_, _) => Accept(false);
        cancel.Click += (_, _) => DialogResult = false;

        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        footer.Children.Add(remember);
        footer.Children.Add(once);
        footer.Children.Add(cancel);
        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var layout = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(scroll);
        Content = layout;
        FocusManager.SetFocusedElement(this, cancel);
        Loaded += (_, _) => cancel.Focus();
    }

    static Button MakeButton(string label) => new()
    {
        Content = label,
        Padding = new Thickness(12, 8, 12, 8),
        Margin = new Thickness(6, 4, 0, 0)
    };

    static TextBox AddFingerprint(Panel body, string label, string fingerprint)
    {
        var value = new TextBox
        {
            Text = fingerprint, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(value, label);
        var copy = MakeButton("Копировать");
        System.Windows.Automation.AutomationProperties.SetName(copy, "Копировать. " + label);
        copy.Margin = new Thickness(8, 0, 0, 0);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = FlintAppearance.ColorBrush("Muted") };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(fingerprint);
                message.Text = "Отпечаток скопирован.";
            }
            catch (ExternalException)
            {
                message.Text = "Буфер обмена занят. Выделите отпечаток и повторите копирование.";
            }
        };
        var row = new DockPanel();
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);
        row.Children.Add(value);
        body.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 12, 0, 4) });
        body.Children.Add(row);
        body.Children.Add(message);
        return value;
    }

    void Accept(bool save)
    {
        if (verified.IsChecked != true) return;
        rememberKey = save;
        DialogResult = true;
    }

    internal static bool Authorize(Window owner, HostInspection inspection, Profile candidate, out Profile authorized)
    {
        authorized = candidate;
        if (inspection.State == HostState.Known) { authorized = inspection.Apply(candidate, true); return true; }
        var dialog = new HostTrustDialog(inspection.State, inspection.Endpoint, inspection.Algorithm,
            inspection.Fingerprint, inspection.PreviousFingerprint, candidate.PasswordMode) { Owner = owner };
        if (dialog.ShowDialog() != true) return false;
        authorized = inspection.Apply(candidate, dialog.rememberKey);
        return true;
    }

    internal static string Describe(HostInspection inspection)
    {
        string status = inspection.State switch
        {
            HostState.Known => "Ключ SSH совпадает с доверенным.",
            HostState.Changed => "Ключ SSH изменился. Сверьте новый отпечаток перед подключением.",
            _ => "Ключ SSH ещё не подтверждён. Сверьте отпечаток перед подключением."
        };
        string details = $"{inspection.Endpoint} · {inspection.Algorithm} · {inspection.Fingerprint}";
        if (inspection.PreviousFingerprint is { } previous)
            details += $"\nПредыдущий отпечаток   {previous}";
        return status + "\n" + details;
    }

    internal static void CheckOffline()
    {
        const string previous = "SHA256:previous";
        const string current = "SHA256:current";
        var changed = new HostTrustDialog(HostState.Changed, "192.0.2.1:2222", "ssh-ed25519", current, previous, true);
        var unknown = new HostTrustDialog(HostState.Unknown, "192.0.2.2:22", "ssh-ed25519", current, null, false);
        foreach (var dialog in new[] { changed, unknown })
        {
            if (!dialog.cancel.IsDefault || !dialog.cancel.IsCancel ||
                FocusManager.GetFocusedElement(dialog) != dialog.cancel ||
                dialog.once.IsDefault || dialog.remember.IsDefault ||
                dialog.once.IsEnabled || dialog.remember.IsEnabled ||
                dialog.currentFingerprint.Text != current || !dialog.currentFingerprint.IsReadOnly)
                throw new InvalidOperationException("Не прошла проверка безопасного состояния диалога SSH.");
            dialog.verified.IsChecked = true;
            if (!dialog.once.IsEnabled || !dialog.remember.IsEnabled)
                throw new InvalidOperationException("Диалог SSH не разрешил выбор после сверки отпечатка.");
            dialog.verified.IsChecked = false;
            if (dialog.once.IsEnabled || dialog.remember.IsEnabled)
                throw new InvalidOperationException("Диалог SSH разрешил выбор без сверки отпечатка.");
        }
        if (changed.warning?.Text.Contains("передаст пароль", StringComparison.Ordinal) != true ||
            changed.previousFingerprint?.Text != previous ||
            unknown.warning != null || unknown.previousFingerprint != null)
            throw new InvalidOperationException("Не прошла проверка различения нового и сменившегося ключа SSH.");
    }
}
