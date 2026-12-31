// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FlintBox;

internal sealed class AboutWindow : Window
{
    const string Repository = "https://github.com/geologos07/FlintBox";
    static readonly string PublicVersion = typeof(AboutWindow).Assembly.GetName().Version!.ToString(3);
    static readonly string PublicSource = Repository + "/tree/v" + PublicVersion;
    const string MissingDocument = "Документ недоступен. Проверьте комплект поставки приложения.";
    static readonly string[] Documents = ["LICENSE", "NOTICE.md", "THIRD-PARTY-NOTICES.md"];
    static readonly string RunningVersion = typeof(AboutWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? MainWindow.BuildNumber;

    readonly TextBlock versionLabel;
    readonly TextBox repositoryAddress;
    readonly TextBox? sourceAddress;
    readonly WrapPanel documentButtons;

    internal AboutWindow() : this(RunningVersion) { }

    AboutWindow(string version)
    {
        Title = "О программе";
        Width = Math.Min(650, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);

        var body = new StackPanel();
        versionLabel = AddText(body, $"FlintBox {version}", 0);
        versionLabel.FontSize = 23;
        versionLabel.FontWeight = FontWeights.SemiBold;
        AddText(body, "Независимый проект. Сопровождающий — geologos07.", 8);
        AddText(body, "FlintBox распространяется по Mozilla Public License 2.0 (MPL 2.0).", 8);
        AddText(body, "Сторонний компонент ZXing.Net 0.16.11 распространяется по Apache License 2.0 (Apache-2.0).", 6);

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = FlintAppearance.ColorBrush("Muted") };
        repositoryAddress = AddAddress(body, "Официальный репозиторий", Repository, status);
        if (version == PublicVersion + "-public")
            sourceAddress = AddAddress(body, "Исходный код этой редакции", PublicSource, status);
        body.Children.Add(status);

        AddText(body, "Документы из папки приложения", 12).FontWeight = FontWeights.SemiBold;
        documentButtons = new WrapPanel();
        foreach (var name in Documents)
        {
            var button = MakeButton(name);
            button.Margin = new Thickness(0, 6, 8, 0);
            AutomationProperties.SetName(button, "Открыть " + name);
            button.Click += (_, _) =>
            {
                var window = CreateDocumentWindow(name, out _);
                window.Owner = this;
                window.ShowDialog();
            };
            documentButtons.Children.Add(button);
        }
        body.Children.Add(documentButtons);

        var close = MakeCloseButton(this);
        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var layout = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(close, Dock.Bottom);
        layout.Children.Add(close);
        layout.Children.Add(scroll);
        Content = layout;
    }

    static TextBlock AddText(Panel panel, string text, double top)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        panel.Children.Add(label);
        return label;
    }

    static TextBox AddAddress(Panel body, string label, string address, TextBlock status)
    {
        AddText(body, label, 12);
        var value = new TextBox
        {
            Text = address, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(value, label);
        var copy = MakeButton("Копировать");
        copy.Margin = new Thickness(8, 0, 0, 0);
        AutomationProperties.SetName(copy, "Копировать. " + label);
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(address);
                status.Text = "Адрес скопирован.";
            }
            catch (ExternalException)
            {
                status.Text = "Буфер обмена занят. Выделите адрес и повторите копирование.";
            }
        };
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);
        row.Children.Add(value);
        body.Children.Add(row);
        return value;
    }

    static Button MakeButton(string label) => new() { Content = label, Padding = new Thickness(12, 7, 12, 7) };

    static Button MakeCloseButton(Window window)
    {
        var close = MakeButton("Закрыть");
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.IsCancel = true;
        close.Click += (_, _) => window.Close();
        return close;
    }

    Window CreateDocumentWindow(string name, out TextBox viewer)
    {
        var area = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = name, Width = Math.Min(760, area.Width), Height = Math.Min(620, area.Height),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, UseLayoutRounding = true
        };
        viewer = new TextBox
        {
            Text = ReadDocument(name), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"), Padding = new Thickness(10),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 10)
        };
        AutomationProperties.SetName(viewer, name);
        var close = MakeCloseButton(window);
        var layout = new DockPanel { Margin = new Thickness(16), Children = { close, viewer } };
        DockPanel.SetDock(close, Dock.Bottom);
        window.Content = layout;
        return window;
    }

    static string ReadDocument(string name)
    {
        try
        {
            return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MissingDocument;
        }
    }

    internal static void CheckOffline()
    {
        var current = new AboutWindow();
        var working = new AboutWindow(MainWindow.BuildNumber);
        var publicEdition = new AboutWindow(PublicVersion + "-public");
        if (current.versionLabel.Text != $"FlintBox {RunningVersion}" ||
            (current.sourceAddress != null) != (RunningVersion == PublicVersion + "-public") ||
            working.sourceAddress != null || publicEdition.sourceAddress?.Text != PublicSource ||
            publicEdition.sourceAddress is not { IsReadOnly: true, Focusable: true } ||
            current.repositoryAddress is not { Text: Repository, IsReadOnly: true, Focusable: true } ||
            current.Background != FlintAppearance.ColorBrush("Window"))
            throw new InvalidOperationException("Проверка версии, ссылок или темы окна «О программе».");

        var layout = (FrameworkElement)current.Content;
        layout.Measure(new Size(620, 480));
        layout.Arrange(new Rect(0, 0, 620, 480));
        layout.UpdateLayout();
        if (!current.documentButtons.Children.OfType<Button>().All(button => button.Focusable && button.ActualWidth > 0) ||
            !current.documentButtons.Children.OfType<Button>().Select(button => button.Content).SequenceEqual(Documents))
            throw new InvalidOperationException("Кнопки просмотра документов в окне «О программе» недоступны.");

        foreach (var name in Documents)
        {
            var document = current.CreateDocumentWindow(name, out var viewer);
            if (!viewer.IsReadOnly || string.IsNullOrWhiteSpace(viewer.Text) || viewer.Text == MissingDocument)
                throw new InvalidOperationException($"Не удалось прочитать {name} из папки приложения.");
            document.Close();
        }
        if (ReadDocument("FLINTBOX-ABOUT-MISSING-TEST.txt") != MissingDocument)
            throw new InvalidOperationException("Проверка сообщения об отсутствующем документе.");
        current.Close();
        working.Close();
        publicEdition.Close();
        Console.WriteLine($"About WPF: {RunningVersion}, edition-specific links and three local documents OK");
    }
}
