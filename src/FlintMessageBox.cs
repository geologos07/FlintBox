// SPDX-License-Identifier: MPL-2.0
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FlintBox;

internal static class FlintMessageBox
{
    internal static MessageBoxResult Show(string messageBoxText, string caption = "FlintBox",
        MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None) =>
        Show(null, messageBoxText, caption, button, icon, defaultResult);

    internal static MessageBoxResult Show(Window? owner, string messageBoxText, string caption = "FlintBox",
        MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        if (button is not (MessageBoxButton.OK or MessageBoxButton.YesNo))
            throw new ArgumentOutOfRangeException(nameof(button));

        var confirmation = button == MessageBoxButton.YesNo;
        var safeResult = confirmation ? MessageBoxResult.No : MessageBoxResult.OK;
        if (defaultResult != MessageBoxResult.None && defaultResult != safeResult)
            throw new ArgumentOutOfRangeException(nameof(defaultResult));

        owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive);
        var dialog = new Dialog(messageBoxText, caption, confirmation, icon);
        if (owner != null)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        return GetResult(confirmation, dialog.ShowDialog());
    }

    private static MessageBoxResult GetResult(bool confirmation, bool? result)
    {
        if (!confirmation) return MessageBoxResult.OK;
        return result == true ? MessageBoxResult.Yes : MessageBoxResult.No;
    }

    private sealed class Dialog : Window
    {
        internal readonly Button SafeButton;
        internal readonly Button? YesButton;
        internal readonly ScrollViewer MessageScroll;
        internal readonly TextBlock Message;

        internal Dialog(string text, string caption, bool confirmation, MessageBoxImage icon)
        {
            var workArea = SystemParameters.WorkArea;
            Title = caption;
            Width = Math.Min(620, workArea.Width);
            MaxHeight = workArea.Height;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = false;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 14;
            UseLayoutRounding = true;
            KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);

            var panelBackground = FlintAppearance.ColorBrush("Panel");
            var header = new StackPanel();
            if (icon is MessageBoxImage.Warning or MessageBoxImage.Question)
            {
                var warning = icon == MessageBoxImage.Warning;
                header.Children.Add(new TextBlock
                {
                    Text = warning ? "Предупреждение" : "Подтверждение",
                    Foreground = FlintAppearance.ColorBrush(warning ? "Warning" : "Info"),
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 5)
                });
            }
            header.Children.Add(new TextBlock
            {
                Text = caption,
                FontSize = 19,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            var headerPanel = new Border
            {
                Background = panelBackground,
                Padding = new Thickness(16, 12, 16, 12),
                Child = header
            };

            Message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            MessageScroll = new ScrollViewer
            {
                Content = Message,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = Math.Clamp(workArea.Height - 180, 48, 350),
                Margin = new Thickness(16),
                Focusable = true,
                IsTabStop = true
            };
            AutomationProperties.SetName(MessageScroll, "Текст сообщения");

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            if (confirmation)
            {
                YesButton = new Button { Content = "Да", MinWidth = 92, Margin = new Thickness(0, 0, 8, 0) };
                KeyboardNavigation.SetTabIndex(YesButton, 1);
                YesButton.Click += (_, _) => DialogResult = true;
                buttons.Children.Add(YesButton);
            }
            SafeButton = new Button { Content = confirmation ? "Нет" : "OK", MinWidth = 92, IsDefault = true, IsCancel = true };
            SafeButton.Style = (Style)FindResource("Flint.PrimaryButton");
            KeyboardNavigation.SetTabIndex(SafeButton, 2);
            SafeButton.Click += (_, _) => DialogResult = false;
            buttons.Children.Add(SafeButton);
            var footer = new Border { Background = panelBackground, Padding = new Thickness(12), Child = buttons };

            var layout = new DockPanel { Margin = new Thickness(12) };
            DockPanel.SetDock(headerPanel, Dock.Top);
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(headerPanel);
            layout.Children.Add(footer);
            layout.Children.Add(MessageScroll);
            Content = layout;
            KeyboardNavigation.SetTabIndex(MessageScroll, 0);
            FocusManager.SetFocusedElement(this, SafeButton);
            Loaded += (_, _) => SafeButton.Focus();
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
                e.Handled = true;
                if (text.Length == 0) return;
                try { Clipboard.SetText(text); }
                catch (ExternalException) { }
            };
        }

    }

    internal static void CheckOffline()
    {
        var text = string.Join("\n\n", Enumerable.Repeat("Длинное сообщение FlintBox", 80));
        var dialog = new Dialog(text, "Подтверждение", true, MessageBoxImage.Warning);
        var layout = (FrameworkElement)dialog.Content;
        layout.Measure(new Size(dialog.Width, dialog.MaxHeight));
        layout.Arrange(new Rect(layout.DesiredSize));

        if (dialog.Message.Text != text || layout.DesiredSize.Height > dialog.MaxHeight ||
            dialog.MessageScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Auto ||
            dialog.Message.DesiredSize.Height <= dialog.MessageScroll.ActualHeight ||
            dialog.YesButton is not { IsDefault: false, IsCancel: false } ||
            !dialog.SafeButton.IsDefault || !dialog.SafeButton.IsCancel || !Equals(dialog.SafeButton.Content, "Нет") ||
            FocusManager.GetFocusedElement(dialog) != dialog.SafeButton ||
            GetResult(true, null) != MessageBoxResult.No || GetResult(true, false) != MessageBoxResult.No ||
            GetResult(true, true) != MessageBoxResult.Yes)
            throw new InvalidOperationException("Не прошла проверка диалога подтверждения FlintBox.");

        var notice = new Dialog("Сообщение", "FlintBox", false, MessageBoxImage.None);
        if (notice.YesButton != null || !notice.SafeButton.IsDefault || !notice.SafeButton.IsCancel ||
            !Equals(notice.SafeButton.Content, "OK") || GetResult(false, false) != MessageBoxResult.OK)
            throw new InvalidOperationException("Не прошла проверка информационного диалога FlintBox.");
    }
}
