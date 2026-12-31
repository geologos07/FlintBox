// SPDX-License-Identifier: MPL-2.0
global using MessageBox = FlintBox.FlintMessageBox;

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace FlintBox;

internal static class FlintAppearance
{
    static readonly DependencyProperty CaptionProperty = DependencyProperty.RegisterAttached(
        "Caption", typeof(bool), typeof(FlintAppearance), new PropertyMetadata(false, OnCaptionChanged));

    static IEnumerable<Type> WindowTypes() => typeof(FlintAppearance).Assembly.GetTypes()
        .Where(type => type.IsSubclassOf(typeof(Window))).Append(typeof(Window));

    public static void Install(Application app)
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/FlintBox;component/FlintTheme.xaml", UriKind.Relative)
        });
        var style = new Style(typeof(Window));
        style.Setters.Add(new Setter(Control.BackgroundProperty, app.FindResource("Flint.Window")));
        style.Setters.Add(new Setter(Control.ForegroundProperty, app.FindResource("Flint.Foreground")));
        style.Setters.Add(new Setter(Control.FontFamilyProperty, new FontFamily("Segoe UI")));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 14d));
        style.Setters.Add(new Setter(CaptionProperty, true));
        var icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/FlintBox;component/FlintBox.ico"));
        style.Setters.Add(new Setter(Window.IconProperty, icon));
        // WPF looks up implicit styles by the exact type, including private dialog subclasses.
        foreach (var type in WindowTypes()) app.Resources[type] = style;
    }

    internal static Brush ColorBrush(string name) => (Brush)Application.Current.FindResource("Flint." + name);

    static void OnCaptionChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Window window || !(bool)args.NewValue || SystemParameters.HighContrast) return;
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) ApplyCaption(window);
        else window.SourceInitialized += (_, _) => ApplyCaption(window);
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    static bool ApplyCaption(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        int Set(int attribute, int value) => DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        int ColorRef(string key)
        {
            var c = ((SolidColorBrush)window.FindResource(key)).Color;
            return c.R | (c.G << 8) | (c.B << 16);
        }

        // Keep native resizing, snap layouts and accessibility. Older DWM versions
        // reject unsupported attributes and keep the system caption.
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return false;
        bool dark = Set(20, 1) == 0 || Set(19, 1) == 0;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return dark;
        bool border = Set(34, ColorRef("Flint.Border")) == 0;
        bool caption = Set(35, ColorRef("Flint.Window")) == 0;
        bool text = Set(36, ColorRef("Flint.Foreground")) == 0;
        return dark && border && caption && text;
    }

    internal static void CheckOffline()
    {
        var app = Application.Current;
        foreach (var type in WindowTypes())
            if (app.TryFindResource(type) is not Style theme ||
                !theme.Setters.OfType<Setter>().Any(s => s.Property == CaptionProperty))
                throw new InvalidOperationException(type.Name);
        var button = new Button();
        var tab = new TabItem { Header = "Заголовок" };
        var tabs = new TabControl { Items = { tab, new TabItem { Header = "Вторая" } }, SelectedIndex = 0 };
        var row = new ListBoxItem { Content = "Строка" };
        var list = new ListBox { Items = { row }, SelectedIndex = 0 };
        var input = new ComboBox { IsEditable = true, Items = { "Профиль" } };
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, Height = 90,
            Columns = { new DataGridTextColumn { Header = "Имя", Width = 100, Binding = new System.Windows.Data.Binding(".") } },
            ItemsSource = new[] { "Первый", "Второй" }, SelectedIndex = 0 };
        var caption = new Label { Content = "Адрес" };
        var panel = new StackPanel { Children = { button, tabs, list, input, grid, caption } };
        var dialog = new Window { Content = panel };
        panel.Measure(new Size(450, 320));
        panel.Arrange(new Rect(0, 0, 450, 320));
        panel.UpdateLayout();
        Brush? Fill(Control control) => (control.Template?.FindName("Frame",control) as Border)?.Background;
        foreach (Window window in app.Windows)
            if (window.Background != ColorBrush("Window") || !(bool)window.GetValue(CaptionProperty))
                throw new InvalidOperationException($"Тема окна {window.GetType().Name}");
        list.IsEnabled = false;
        panel.UpdateLayout();
        if (caption.Foreground != ColorBrush("Foreground") || dialog.Icon == null ||
            list.Template.FindName("ListSurface", list) is not Border surface || surface.Background != ColorBrush("Field"))
            throw new InvalidOperationException("Подпись, значок или отключённый список профилей");
        list.IsEnabled = true;
        if (!(bool)dialog.GetValue(CaptionProperty) || dialog.Background != app.FindResource("Flint.Window")
            || button.Background != app.FindResource("Flint.ButtonFill") || tab.Template == null
            || !row.IsSelected || Fill(row) != ColorBrush("SelectionInactive")
            || Fill(tab) != ColorBrush("SelectionInactive") || tab.Foreground != ColorBrush("Foreground")
            || grid.ItemContainerGenerator.ContainerFromIndex(0) is not DataGridRow selected
            || selected.Background != ColorBrush("SelectionInactive")
            || input.Template.FindName("PART_EditableTextBox",input) is not TextBox)
            throw new InvalidOperationException("FlintBox · оформление диалога");
        tabs.SelectedIndex = 1;
        panel.UpdateLayout();
        if (Fill(tab) != ColorBrush("Panel") || tab.Foreground != ColorBrush("Muted"))
            throw new InvalidOperationException("FlintBox · оформление вкладки");
        dialog.Close();
        Console.WriteLine($"Theme: {WindowTypes().Count()-1} window types, dialogs, buttons, tabs, list and grid selections OK");
    }
}
