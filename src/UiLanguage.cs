// SPDX-License-Identifier: MPL-2.0
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace FlintBox;

internal static class UiLanguage
{
    private const string Russian = "ru";
    private const string English = "en";
    private sealed record Caption(string Original, string Displayed);
    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, Caption>> Captions = new();
    private static readonly ConditionalWeakTable<DataGrid, object> Grids = new();
    private static readonly DependencyPropertyDescriptor HeadingText =
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
    private static readonly HashSet<TextBlock> Headings = [];
    private static readonly HashSet<TextBlock> Applying = [];
    private static bool installed;
    private static string language = Russian;
    internal static bool IsEnglish => language == English;

    internal static void Install()
    {
        if (installed) return;
        installed = true;
        try { language = LoadPreference(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        EventManager.RegisterClassHandler(typeof(Control), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => Apply(sender as DependencyObject)), true);
        EventManager.RegisterClassHandler(typeof(TextBlock), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is not TextBlock text) return;
                Apply(text);
                if (SystemHeading(text) && Headings.Add(text))
                {
                    HeadingText.AddValueChanged(text, OnHeadingChanged);
                    text.Unloaded += OnHeadingUnloaded;
                }
            }), true);
    }

    internal static void Configure(Window owner)
    {
        bool english = language == English;
        var dialog = new LanguageDialog
        {
            Owner = owner,
            Title = "Язык интерфейса",
            Width = 410,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };
        var root = new StackPanel { Margin = new(16) };
        var ru = new RadioButton { Content = "Русский", IsChecked = !english, Margin = new(0, 0, 0, 6) };
        var en = new RadioButton { Content = "English", IsChecked = english, Margin = new(0, 0, 0, 8) };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
        root.Children.Add(ru);
        root.Children.Add(en);
        root.Children.Add(note);
        var buttons = new WrapPanel();
        var apply = new Button { Content = "Применить", IsDefault = true, Margin = new(0, 0, 6, 0) };
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        dialog.Content = root;
        apply.Click += (_, _) =>
        {
            string requested = en.IsChecked == true ? English : Russian;
            try { SavePreference(requested); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                note.Text = Text("Не удалось сохранить язык интерфейса.");
                return;
            }
            language = requested;
            dialog.DialogResult = true;
            foreach (Window window in Application.Current.Windows) Refresh(window);
        };
        dialog.ShowDialog();
    }

    private sealed class LanguageDialog : Window { }

    private static string PreferencePath => Path.Combine(Profiles.DirectoryPath, "ui-language.txt");

    private static string LoadPreference()
    {
        if (!File.Exists(PreferencePath)) return Russian;
        using var stream = File.OpenRead(PreferencePath);
        Span<byte> code = stackalloc byte[2];
        if (stream.Length != code.Length) return Russian;
        stream.ReadExactly(code);
        return ParsePreference(code);
    }

    private static string ParsePreference(ReadOnlySpan<byte> code) => code.SequenceEqual("en"u8) ? English : Russian;

    private static void SavePreference(string requested)
    {
        string path = PreferencePath;
        string root = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(root);
        string pending = Path.Combine(root, $"{Guid.NewGuid():N}.language.tmp");
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(requested == English ? "en"u8 : "ru"u8);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    private static void Refresh(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (!seen.Add(node)) continue;
            Apply(node);
            foreach (var logical in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                pending.Push(logical);
            if (node is Visual)
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) pending.Push(VisualTreeHelper.GetChild(node, i));
            if (node is FrameworkElement element)
            {
                if (element.ContextMenu is { } menu) pending.Push(menu);
                if (element.ToolTip is ToolTip tip) pending.Push(tip);
            }
            if (node is Popup { Child: { } child }) pending.Push(child);
        }
    }

    private static void Apply(DependencyObject? node)
    {
        if (node is null) return;
        Replace(node, ToolTipService.ToolTipProperty);
        Replace(node, AutomationProperties.NameProperty);
        Replace(node, AutomationProperties.HelpTextProperty);
        switch (node)
        {
            case Window window when window.GetType() != typeof(Window):
                Replace(window, Window.TitleProperty, Title);
                break;
            case DataGrid grid:
                if (!Grids.TryGetValue(grid, out _))
                {
                    Grids.Add(grid, new object());
                    grid.Columns.CollectionChanged += (_, _) => ApplyColumns(grid);
                }
                ApplyColumns(grid);
                break;
            case MenuItem item:
                Replace(item, HeaderedItemsControl.HeaderProperty);
                break;
            case Expander { Name: "OnlineGroup" or "OfflineGroup" or "OtherGroup" }:
                Replace(node, HeaderedContentControl.HeaderProperty, Group);
                break;
            case TabItem or GroupBox or Expander:
                Replace(node, HeaderedContentControl.HeaderProperty);
                break;
            case ButtonBase or Label:
                Replace(node, ContentControl.ContentProperty);
                break;
            case ComboBoxItem item when ItemsControl.ItemsControlFromItemContainer(item) is { } box &&
                ReferenceEquals(box.ItemContainerGenerator.ItemFromContainer(item), item):
                Replace(item, ContentControl.ContentProperty);
                break;
            case ToolTip tip:
                Replace(tip, ContentControl.ContentProperty);
                break;
            case TextBlock text when StaticText(text) && Applying.Add(text):
                try { Replace(text, TextBlock.TextProperty); }
                finally { Applying.Remove(text); }
                break;
        }
    }

    private static void ApplyColumns(DataGrid grid)
    {
        foreach (var column in grid.Columns) Replace(column, DataGridColumn.HeaderProperty);
    }

    private static bool SystemHeading(TextBlock text) => text.Name == "Heading" && Window.GetWindow(text) is MainWindow;

    private static bool StaticText(TextBlock text)
    {
        if (SystemHeading(text) || text.Name is "PasswordLabel" or "ModeLabel") return true;
        if (text.TemplatedParent is not null) return false;
        if (text.Name.Length == 0 && Window.GetWindow(text) is LoginWindow or FirstSetupWindow)
            return text.Parent is not null;
        for (DependencyObject? current = text; current is FrameworkElement element; current = element.Parent)
        {
            if (element is Panel { Name: "Nav" } && Window.GetWindow(element) is MainWindow) return true;
            if (element is System.Windows.Window) break;
        }
        return false;
    }

    private static void OnHeadingChanged(object? sender, EventArgs e) => Apply(sender as DependencyObject);

    private static void OnHeadingUnloaded(object sender, RoutedEventArgs e)
    {
        var text = (TextBlock)sender;
        text.Unloaded -= OnHeadingUnloaded;
        HeadingText.RemoveValueChanged(text, OnHeadingChanged);
        Headings.Remove(text);
    }

    private static void Replace(DependencyObject target, DependencyProperty property, Func<string, string>? translate = null)
    {
        if (BindingOperations.IsDataBound(target, property) || target.ReadLocalValue(property) is not string current)
            return;
        if (language != English && !Captions.TryGetValue(target, out _)) return;
        var map = Captions.GetOrCreateValue(target);
        string original = map.TryGetValue(property, out var saved) && saved.Displayed == current ? saved.Original : current;
        string next = translate is null ? Text(original) : translate(original);
        if (next != current) target.SetCurrentValue(property, next);
        if (next != original) map[property] = new(original, next);
        else map.Remove(property);
    }

    internal static string Text(string caption)
    {
        if (language != English) return caption;
        string stripped = caption.Trim();
        if (EnglishCaptions.TryGetValue(stripped, out string? english)) return english;
        if (stripped.EndsWith('…') && EnglishCaptions.TryGetValue(stripped[..^1], out english)) return english + "…";
        return caption;
    }

    private static string Title(string title)
    {
        int separator = title.IndexOf(" · ", StringComparison.Ordinal);
        if (separator <= 0) return Text(title);
        string translated = Text(title);
        return translated == title ? Text(title[..separator]) + title[separator..] : translated;
    }

    private static string Group(string heading)
    {
        int separator = heading.LastIndexOf("   (", StringComparison.Ordinal);
        return separator > 0 ? Text(heading[..separator]) + heading[separator..] : Text(heading);
    }

    internal static void CheckOffline()
    {
        var previous = language;
        try
        {
            language = English;
            Require(IsEnglish && Text("Настроить столбцы…") != "Настроить столбцы…" &&
                Text("Карта сети") == "Network map" && Text("Процесс FlintBox") == "FlintBox process");
            Require(EnglishCaptions.All(pair=>!string.IsNullOrWhiteSpace(pair.Value)));
            var button = new Button { Content = "Закрыть" };
            Apply(button);
            Require(button.Content is "Close" && Text("Обновить…") == "Refresh…" &&
                Text("ssh -o BatchMode=yes") == "ssh -o BatchMode=yes" &&
                Title("Системное администрирование · Закрыть") == "System administration · Закрыть" &&
                Group("Клиенты в сети   (12)") == "Online clients   (12)" &&
                ParsePreference("en"u8) == English && ParsePreference("invalid"u8) == Russian);
            var input = new TextBox { Text = "Закрыть" };
            Apply(input);
            var field = new TextBlock { Text = "Закрыть" };
            Apply(field);
            var bound = new Button();
            bound.SetBinding(ContentControl.ContentProperty, new Binding(nameof(Button.Content)) { Source = new Button { Content = "Закрыть" } });
            Apply(bound);
            Require(input.Text == "Закрыть" && field.Text == "Закрыть" &&
                BindingOperations.IsDataBound(bound, ContentControl.ContentProperty));
            var grid = new DataGrid();
            grid.Columns.Add(new DataGridTextColumn { Header = "Устройство" });
            Apply(grid);
            grid.Columns.Add(new DataGridTextColumn { Header = "Интерфейс" });
            Require(grid.Columns[0].Header is "Device" && grid.Columns[1].Header is "Interface");
            language = Russian;
            Apply(button);
            Apply(grid);
            Require(button.Content is "Закрыть" && grid.Columns[0].Header is "Устройство");
        }
        finally { language = previous; }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("NW09 · Проверка языка интерфейса");
    }

    private static readonly Dictionary<string, string> EnglishCaptions = new(StringComparer.Ordinal)
    {
        ["* Ширина канала точки доступа"] = "* Access point channel width",
        ["Ctrl+C — прервать команду   ·   Ctrl+Shift+C — копировать   ·   Ctrl+V — вставить   ·   Ctrl+D — завершить оболочку"] = "Ctrl+C — interrupt command   ·   Ctrl+Shift+C — copy   ·   Ctrl+V — paste   ·   Ctrl+D — exit shell",
        ["FlintBox · Подключение"] = "FlintBox · Connection",
        ["GL.iNet Multi-WAN · резервирование и веса"] = "GL.iNet Multi-WAN · failover and weights",
        ["IPv6 · параметры каналов и LAN"] = "IPv6 · uplink and LAN settings",
        ["PPPoE и профиль Ethernet WAN"] = "PPPoE and Ethernet WAN profile",
        ["QR выбранной сети"] = "QR code for the selected network",
        ["QoS и списки доступа"] = "QoS and access lists",
        ["RSS · МиБ"] = "RSS · MiB",
        ["SHA-256 сертификата HTTPS"] = "HTTPS certificate SHA-256 fingerprint",
        ["SMART выбранного диска"] = "SMART for the selected disk",
        ["SSH-терминал"] = "SSH terminal",
        ["USB-накопители и резервирование"] = "USB storage and backups",
        ["_URL тестового файла HTTPS"] = "HTTPS test file _URL",
        ["_Узел"] = "_Host",
        ["Аренда DHCP или запись в кэше соседей сама по себе не подтверждает подключение."] = "A DHCP lease or neighbor cache entry alone cannot confirm a connection.",
        ["Ассоциации Wi-Fi"] = "Wi-Fi associations",
        ["Блокировка клиента"] = "Client blocking",
        ["Были сбои связи"] = "Connection issues observed",
        ["Было"] = "Before",
        ["В очередь на загрузку"] = "Queue upload",
        ["В очередь на скачивание"] = "Queue download",
        ["В режиме чтения кнопки управления недоступны."] = "Read-only mode disables management controls.",
        ["В секунду"] = "Per second",
        ["В этом сеансе раздел недоступен."] = "This view is unavailable in this session.",
        ["Вернуть выбранное поле…"] = "Revert selected field…",
        ["Вернуть предыдущий профиль"] = "Restore previous profile",
        ["Вид рейтинга"] = "Ranking type",
        ["Восстановить выбранное"] = "Restore selected",
        ["Всего"] = "Total",
        ["Выберите локальный файл oui.csv. Префикс определяет владельца блока адресов. Результат можно сохранить вручную."] = "Select a local oui.csv file. The prefix identifies the address block owner. You can save the result manually.",
        ["Выбрать…"] = "Browse…",
        ["Выполнить"] = "Run",
        ["Выполнить очередь"] = "Run queued transfers",
        ["Данные о клиентах недоступны."] = "Client data is unavailable.",
        ["Дата"] = "Date",
        ["День недели"] = "Day of week",
        ["Диагностика"] = "Diagnostics",
        ["Диагностика Ethernet…"] = "Ethernet diagnostics…",
        ["Диски"] = "Disks",
        ["Добавить локальное имя"] = "Add local name",
        ["Добавить привязку"] = "Add reservation",
        ["Добавить точку доступа IoT"] = "Add IoT access point",
        ["Доверять и подключиться"] = "Trust and connect",
        ["Домен или клиент"] = "Domain or client",
        ["Дополнительная точка MikroTik · необязательно"] = "Additional MikroTik access point · optional",
        ["Запросы"] = "Queries",
        ["Изменение"] = "Change",
        ["Имя и тип"] = "Name and type",
        ["Имя профиля"] = "Profile name",
        ["Инструменты"] = "Tools",
        ["Интервалы черновика"] = "Draft schedule intervals",
        ["Интерфейс и мост LAN"] = "LAN interface and bridge",
        ["Интерфейс или устройство"] = "Interface or device",
        ["Использовать HTTPS"] = "Use HTTPS",
        ["История на ПК недоступна"] = "Local history unavailable",
        ["История роуминга"] = "Roaming history",
        ["История сети"] = "Network history",
        ["Источники"] = "Sources",
        ["Карта сети"] = "Network map",
        ["Карточка и управление устройством"] = "Device details and management",
        ["Категория фильтра"] = "Filter category",
        ["Конец ограничения"] = "Restriction ends",
        ["Копии конфигурации Flint"] = "Flint configuration backups",
        ["Логин и пароль"] = "Username and password",
        ["Мбит/с · ГиБ"] = "Mbps · GiB",
        ["Метрики процесса недоступны."] = "Process metrics are unavailable.",
        ["На точку"] = "To access point",
        ["На уровень выше"] = "Up one level",
        ["Наблюдения за этот интервал · EasyMesh и качество связи"] = "Observations for this interval · EasyMesh and link quality",
        ["Назначение физического порта WAN"] = "Physical WAN port assignment",
        ["Назначить профиль и расписание"] = "Assign profile and schedule",
        ["Найти"] = "Find",
        ["Найти по реестру IEEE MA-L…"] = "Look up in the IEEE MA-L registry…",
        ["Накопители"] = "Storage devices",
        ["Накоплено на Flint · ↓ Получено клиентом · ↑ Отправлено"] = "Totals on Flint · ↓ Received by client · ↑ Sent by client",
        ["Настроить столбцы…"] = "Configure columns…",
        ["Настройка OpenWrt…"] = "OpenWrt setup…",
        ["Настройки DHCP"] = "DHCP settings",
        ["Настройки OpenWrt"] = "OpenWrt settings",
        ["Начало ограничения"] = "Restriction starts",
        ["Не удалось прочитать историю"] = "Could not read history",
        ["Нет данных"] = "No data",
        ["Нет наблюдений о клиентах."] = "No client observations.",
        ["Новый пароль администратора"] = "New administrator password",
        ["Новый терминал"] = "New terminal",
        ["Обезличенный экспорт"] = "Anonymized export",
        ["Обновить профили роутера"] = "Refresh router profiles",
        ["Обновить с роутера"] = "Refresh from router",
        ["Обновить снимок"] = "Refresh snapshot",
        ["Обновить состояние линии"] = "Refresh link status",
        ["Обновить состояние по SSH"] = "Refresh status via SSH",
        ["Оборудование и режимы"] = "Hardware and modes",
        ["Обследование радиоэфира"] = "Wireless site survey",
        ["Объект"] = "Item",
        ["Объём"] = "Size",
        ["Операции записи требуют отдельного подтверждения и доступны после завершения работ по обслуживанию."] = "Write operations require separate confirmation and are available after maintenance is complete.",
        ["Операция"] = "Operation",
        ["От клиента к роутеру, Мбит/с"] = "Client to router, Mbps",
        ["От роутера к клиенту, Мбит/с"] = "Router to client, Mbps",
        ["Отдельный API…"] = "Separate API…",
        ["Отдельный вход для стандартной OpenWrt. По умолчанию только чтение. Для GL.iNet используйте «Подключиться»."] = "Use this sign-in for standard OpenWrt. It defaults to read-only mode. For GL.iNet, use “Connect”.",
        ["Отключиться и выбрать профиль"] = "Disconnect and select profile",
        ["Открыть"] = "Open",
        ["Открыть /tmp"] = "Open /tmp",
        ["Открыть изображение QR"] = "Open QR code image",
        ["Открыть оболочку SSH"] = "Open SSH shell",
        ["Открыть отдельное окно интерактивного SSH"] = "Open an interactive SSH session in a new window",
        ["Открыть управление DNS-кэшем"] = "Open DNS cache settings",
        ["Отчёты"] = "Reports",
        ["Очистить вывод"] = "Clear output",
        ["Очистить очередь"] = "Clear queue",
        ["Ошибки и потери"] = "Errors and packet loss",
        ["П_орт TCP"] = "TCP _port",
        ["Панель GL.iNet · HTTPS и безопасность входа"] = "GL.iNet admin panel · HTTPS and sign-in security",
        ["Параметр"] = "Setting",
        ["Пароль SSH ·"] = "SSH password ·",
        ["Первое подключение…"] = "First-time setup…",
        ["Передано, байт"] = "Bytes sent",
        ["Переключить единицу измерения скорости  ·"] = "Switch speed units  ·",
        ["Период статистики"] = "Statistics period",
        ["Подключить ПК к сети"] = "Connect PC to network",
        ["Подсети LAN · VLAN и изоляция"] = "LAN subnets · VLANs and isolation",
        ["Поиск клиентов"] = "Search clients",
        ["Поиск по имени, IP, MAC, точке и радиолинии"] = "Search by name, IP, MAC, access point or radio link",
        ["Поиск по счётчику или интерфейсу"] = "Search by counter or interface",
        ["Показатели роутера недоступны."] = "Router metrics are unavailable.",
        ["Показать QR с данными сети"] = "Show network QR code",
        ["Показать глобальные рейтинги доменов и клиентов"] = "Show global domain and client rankings",
        ["Политики mwan3 · при наличии"] = "mwan3 policies · when available",
        ["Получить каталог GL.iNet"] = "Fetch GL.iNet firmware catalog",
        ["Пороги"] = "Thresholds",
        ["Порт Flint для диагностики"] = "Flint port to diagnose",
        ["Порядок резервирования"] = "Failover order",
        ["Правило firewall"] = "Firewall rule",
        ["Предпросмотр"] = "Preview",
        ["Принято, байт"] = "Bytes received",
        ["Проброс порта NAT"] = "NAT port forwarding",
        ["Проверить и изменить IPv4 LAN"] = "Review and edit LAN IPv4 settings",
        ["Проверить локальный образ"] = "Verify local image",
        ["Проверить модель и версию"] = "Check model and version",
        ["Проверить ограничения"] = "Preview restrictions",
        ["Проверить состояние"] = "Check status",
        ["Проверить состояние после обновления"] = "Check status after update",
        ["Профили роутера"] = "Router profiles",
        ["Профиль IPv6 ·"] = "IPv6 profile ·",
        ["Процесс"] = "Process",
        ["Процесс FlintBox"] = "FlintBox process",
        ["Прочитать профиль выбранного клиента"] = "Read selected client profile",
        ["Прошивка"] = "Firmware",
        ["Радиомодули Wi-Fi"] = "Wi-Fi radios",
        ["Раскладка"] = "Layout",
        ["Раскладка рабочего окна…"] = "Workspace layout…",
        ["Расписание радио Wi-Fi"] = "Wi-Fi radio schedule",
        ["Режим GL.iNet. В чёрном списке блокируются отмеченные устройства. В белом списке доступ разрешён только перечисленным устройствам."] = "GL.iNet mode. The blocklist blocks selected devices. The allowlist grants access only to listed devices.",
        ["Резервирование IP"] = "IP reservation",
        ["Резервирование IPv4"] = "IPv4 reservation",
        ["Резервные копии"] = "Backups",
        ["Роутеры"] = "Routers",
        ["Русский"] = "Russian",
        ["С точки"] = "From access point",
        ["Свидетельство"] = "Evidence",
        ["Сейчас"] = "Now",
        ["Секция"] = "Section",
        ["Серверы времени chrony"] = "chrony time servers",
        ["Сеть"] = "Network",
        ["Система · Память"] = "System · Memory",
        ["Система · Память ·"] = "System · Memory ·",
        ["Системное администрирование ·"] = "System administration ·",
        ["Системный DNS и локальные имена"] = "System DNS and local names",
        ["Скачать и сверить образ"] = "Download and verify image",
        ["Скорость радиолинии со стороны точки доступа в Мбит/с"] = "Link rate reported by the access point, in Mbps",
        ["Служба"] = "Service",
        ["Снять версию"] = "Capture revision",
        ["Снять показания"] = "Read counters",
        ["События ·"] = "Events ·",
        ["Создать точку доступа"] = "Create access point",
        ["Сообщение"] = "Message",
        ["Сопоставить"] = "Correlate",
        ["Состояние ACL для сценария"] = "ACL status for the scenario",
        ["Состояние служб и локального доступа"] = "Service and local access status",
        ["Сохранить QoS и списки"] = "Save QoS and access lists",
        ["Сохранить отчёт"] = "Save report",
        ["Сохранить параметры DHCP"] = "Save DHCP settings",
        ["Сохранить привязку"] = "Save reservation",
        ["Сравнить с роутером"] = "Compare with router",
        ["Стало"] = "After",
        ["Статистика через GL.iNet"] = "Statistics via GL.iNet",
        ["Статические привязки DHCP"] = "Static DHCP reservations",
        ["Статический маршрут IPv4"] = "Static IPv4 route",
        ["Текущее значение"] = "Current value",
        ["Только в этом окне. Показывает записи DHCP и кэша соседей без подтверждённого подключения."] = "Applies only to this window. Shows DHCP and neighbor cache entries without a confirmed connection.",
        ["Только для самостоятельного API AdGuard Home со своими данными входа."] = "For a standalone AdGuard Home API with its own credentials.",
        ["Только один раз"] = "Trust once",
        ["Точки доступа Wi-Fi и IoT"] = "Wi-Fi and IoT access points",
        ["Точки доступа…"] = "Access points…",
        ["Удалить привязку"] = "Delete reservation",
        ["Удалить профиль точки"] = "Delete access point profile",
        ["Уровень"] = "Level",
        ["Файлы и NAS"] = "Files and NAS",
        ["Файлы на Flint"] = "Files on Flint",
        ["Черта — нет наблюдений, флажок — были сбои, пусто — сбоев не было"] = "Dash — no observations, checked — issues observed, unchecked — no issues observed",
        ["Экспорт на ПК…"] = "Export to PC…",
        ["Язык / Language"] = "Language",
        ["Язык интерфейса…"] = "Interface language…",
        ["дд.мм.гггг чч:мм · местное время"] = "dd.MM.yyyy HH:mm · local time",
        ["↓ Приём клиентом · ↑ Отправка клиентом"] = "↓ Received by client · ↑ Sent by client",
        ["Обзор"] = "Overview",
        ["Интерфейсы"] = "Interfaces",
        ["Клиенты"] = "Clients",
        ["Система"] = "System",
        ["Подключение"] = "Connection",
        ["Отключиться"] = "Disconnect",
        ["О программе"] = "About",
        ["События"] = "Events",
        ["Инструменты ▾"] = "Tools ▾",
        ["Аналитика и диагностика"] = "Analytics and diagnostics",
        ["Язык интерфейса"] = "Interface language",
        ["Не удалось сохранить язык интерфейса."] = "Could not save your language preference.",
        ["Язык панели"] = "Admin panel language",
        ["Обновить"] = "Refresh",
        ["Пауза"] = "Pause",
        ["Продолжить"] = "Resume",
        ["Поиск"] = "Search",
        ["Закрыть"] = "Close",
        ["Отмена"] = "Cancel",
        ["Применить"] = "Apply",
        ["Проверить и применить"] = "Review and apply",
        ["Сохранить"] = "Save",
        ["Сохранить на ПК"] = "Save to this PC",
        ["Сохранить профиль"] = "Save profile",
        ["Удалить"] = "Delete",
        ["Удалить профиль"] = "Delete profile",
        ["Новый профиль"] = "New profile",
        ["＋  Новый профиль"] = "＋  New profile",
        ["＋ Добавить"] = "＋ Add",
        ["Удалить с ПК"] = "Delete from this PC",
        ["Выбрать"] = "Choose",
        ["Выбрать вручную"] = "Choose manually",
        ["Войти"] = "Sign in",
        ["Подключиться"] = "Connect",
        ["Подключиться   →"] = "Connect   →",
        ["Сохранить и подключить"] = "Save and connect",
        ["Проверить"] = "Check",
        ["Проверить SSH"] = "Check SSH",
        ["Проверить ключ устройства без входа"] = "Check device host key without signing in",
        ["Проверить ключ точки без входа"] = "Check access point host key without signing in",
        ["Прочитать показатели служб"] = "Read service metrics",
        ["Повышать права через sudo на роутере"] = "Use sudo on the router",
        ["Сохранить пароль с защитой Windows"] = "Protect saved password with Windows",
        ["Пароль"] = "Password",
        ["Запомнить пароль"] = "Remember password",
        ["Повторите пароль"] = "Repeat password",
        ["Установить пароль"] = "Set password",
        ["SSH-ключ"] = "SSH key",
        ["Автоподключение"] = "Auto-connect",
        ["Автозапуск"] = "Auto-start",
        ["Закрытый ключ OpenSSH"] = "OpenSSH private key",
        ["ПРОФИЛИ SSH"] = "SSH PROFILES",
        ["Первое подключение"] = "First connection",
        ["Начальная настройка нового Flint без SSH"] = "Set up a new Flint without SSH",
        ["Откройте сеанс мониторинга роутера по SSH"] = "Open an SSH monitoring session for your router",
        ["Название профиля"] = "Profile name",
        ["Логин"] = "Username",
        ["Интервал опроса"] = "Polling interval",
        ["Первое подключение Flint 2"] = "Set up Flint 2",
        ["Локальный IPv4-адрес роутера"] = "Router's local IPv4 address",
        ["Новый пароль администратора (root)"] = "New administrator password (root)",
        ["Подключите ПК напрямую к порту LAN роутера или к его заводской сети Wi-Fi."] =
            "Connect this PC directly to a router LAN port or to its factory Wi-Fi network.",
        ["Для самоподписанного сертификата укажите SHA-256, полученный по доверенному каналу."] =
            "For a self-signed certificate, enter the SHA-256 fingerprint obtained through a trusted channel.",
        ["Я подключён к своему Flint 2 по доверенному изолированному кабелю или Wi-Fi."] =
            "I am connected to my Flint 2 through a trusted, isolated cable or Wi-Fi network.",
        ["10–63 символа. Используйте допустимые знаки, латинские буквы и цифры, сочетая хотя бы две группы символов."] =
            "Use 10–63 characters from at least two groups of allowed symbols, Latin letters and digits.",
        ["Включайте только для учётной записи, которой уже разрешён sudo -n. Для базового чтения повышение прав обычно не требуется."] =
            "Enable only for an account already allowed to use sudo -n. Basic monitoring usually needs no elevated permissions.",
        ["FlintBox   •   Подключение"] = "FlintBox   •   Connection",
        ["FlintBox · Первое подключение"] = "FlintBox · First connection",
        ["Активный сеанс SSH"] = "Active SSH session",
        ["Выделите отпечаток и нажмите Ctrl+C"] = "Select the fingerprint and press Ctrl+C",
        ["Подключить Wi-Fi по QR или вручную"] = "Connect to Wi-Fi by QR code or manually",
        ["Часовой пояс"] = "Time zone",
        ["Возможности устройства"] = "Device capabilities",
        ["Доступ и безопасность"] = "Access and security",
        ["Журнал доступа"] = "Access log",
        ["Системное администрирование"] = "System administration",
        ["Управление платформой"] = "Platform management",
        ["Раскладка рабочего окна"] = "Workspace layout",
        ["Настроить столбцы"] = "Configure columns",
        ["Вид и разделы"] = "View and sections",
        ["В избранное"] = "Add to favorites",
        ["Без сортировки"] = "Unsorted",
        ["По убыванию"] = "Descending",
        ["Виден"] = "Visible",
        ["Столбец"] = "Column",
        ["Ширина"] = "Width",
        ["Группы клиентов"] = "Client groups",
        ["Клиенты в обзоре"] = "Clients in overview",
        ["Фильтр"] = "Filter",
        ["По умолчанию"] = "Default",
        ["По имени"] = "By name",
        ["По IP-адресу"] = "By IP address",
        ["Скорость ↓"] = "Download rate ↓",
        ["Скорость ↑"] = "Upload rate ↑",
        ["Трафик ↓"] = "Downloaded traffic ↓",
        ["Трафик ↑"] = "Uploaded traffic ↑",
        ["Сортировка клиентов"] = "Sort clients",
        ["Автоматическое удаление отключенных клиентов"] = "Automatically remove disconnected clients",
        ["Показывать неподтверждённые подключения"] = "Show unconfirmed connections",
        ["Сброс статистики трафика"] = "Reset traffic counters",
        ["Карточка клиента"] = "Client details",
        ["Обновить список"] = "Refresh list",
        ["Прочитать"] = "Read",
        ["Сбросить"] = "Reset",
        ["Сбросить правки"] = "Discard edits",
        ["Импорт"] = "Import",
        ["Экспорт"] = "Export",
        ["Экспорт CSV"] = "Export CSV",
        ["Загрузить"] = "Load",
        ["Открыть файл"] = "Open file",
        ["Показать"] = "Show",
        ["Копировать"] = "Copy",
        ["Скопировать"] = "Copy",
        ["Отмена запроса"] = "Cancel request",
        ["Остановить"] = "Stop",
        ["Запустить"] = "Start",
        ["Перезапустить"] = "Restart",
        ["Получить"] = "Get",
        ["Статус"] = "Status",
        ["Состояние"] = "Status",
        ["Сводка"] = "Summary",
        ["Карта"] = "Map",
        ["Устройство"] = "Device",
        ["Устройство / MAC"] = "Device / MAC",
        ["IPv4 / Статус"] = "IPv4 / status",
        ["Роутер"] = "Router",
        ["Интерфейс"] = "Interface",
        ["Адрес"] = "Address",
        ["Адрес IPv4"] = "IPv4 address",
        ["Адрес SSH"] = "SSH address",
        ["Адрес и порт"] = "Address and port",
        ["IP выхода"] = "Egress IP",
        ["Имя"] = "Name",
        ["Порт"] = "Port",
        ["Порты"] = "Ports",
        ["Порт назначения"] = "Destination port",
        ["Источник"] = "Source",
        ["Назначение"] = "Destination",
        ["Протокол"] = "Protocol",
        ["Интервал"] = "Interval",
        ["Интервал, с"] = "Interval, s",
        ["Сигнал"] = "Signal",
        ["Стандарт"] = "Standard",
        ["Канал"] = "Channel",
        ["Каналы"] = "Channels",
        ["Частота"] = "Frequency",
        ["Процессор"] = "CPU",
        ["Память"] = "Memory",
        ["Хранилище"] = "Storage",
        ["Точка"] = "Access point",
        ["Точка доступа"] = "Access point",
        ["Точки доступа"] = "Access points",
        ["Диагностика Ethernet"] = "Ethernet diagnostics",
        ["Файлы"] = "Files",
        ["Каталог"] = "Directory",
        ["Контрольная сумма"] = "Checksum",
        ["Версия"] = "Version",
        ["Версия и обновления"] = "Version and updates",
        ["Проверить компоненты"] = "Check components",
        ["Проверить совместимость прошивки"] = "Check firmware compatibility",
        ["Заменить"] = "Replace",
        ["Сравнить"] = "Compare",
        ["Сравнение"] = "Comparison",
        ["Трафик"] = "Traffic",
        ["Трафик WAN"] = "WAN traffic",
        ["Вход"] = "Receive",
        ["Выход"] = "Send",
        ["Принято"] = "Received",
        ["Передано"] = "Sent",
        ["Скорость"] = "Rate",
        ["Задержка"] = "Latency",
        ["Прирост"] = "Increase",
        ["Счётчик"] = "Counter",
        ["Счётчики"] = "Counters",
        ["Все"] = "All",
        ["Все устройства   →"] = "All devices   →",
        ["Подробнее   →"] = "Details   →",
        ["Настройки"] = "Settings",
        ["⚙  Настройки"] = "⚙  Settings",
        ["Включить"] = "Enable",
        ["Выключить"] = "Disable",
        ["Доступность"] = "Availability",
        ["Соединения"] = "Connections",
        ["Подключения"] = "Connections",
        ["Текущие сеансы"] = "Current sessions",
        ["Сетевые инструменты"] = "Network tools",
        ["Топология сети"] = "Network topology",
        ["FlintBox · Топология сети"] = "FlintBox · Network topology",
        ["Терминал"] = "Terminal",
        ["Журнал"] = "Log",
        ["Системный журнал и события ядра"] = "System log and kernel events",
        ["Фильтр событий"] = "Filter events",
        ["Событие"] = "Event",
        ["Время"] = "Time",
        ["Время ПК"] = "PC time",
        ["Время роутера"] = "Router time",
        ["Время записи"] = "Recorded at",
        ["Семейные сервисы"] = "Family services",
        ["Профили и расписания"] = "Profiles and schedules",
        ["Добавить интервал"] = "Add interval",
        ["Убрать выбранный"] = "Remove selected",
        ["Подтвердить"] = "Confirm",
        ["Создать копию"] = "Create backup",
        ["Проверить копию"] = "Verify backup",
        ["Проверить копию на ПК"] = "Verify local backup",
        ["Восстановить"] = "Restore",
        ["Восстановить из проверенной копии"] = "Restore from verified backup",
        ["Вернуть прежний выбор"] = "Restore previous selection",
        ["Версии конфигурации"] = "Configuration versions",
        ["Резервирование"] = "Backup",
        ["История и трафик"] = "History and traffic",
        ["Карточки и группы клиентов"] = "Client details and groups",
        ["Wi-Fi и качество связи"] = "Wi-Fi and link quality",
        ["Каналы и перекрытия"] = "Channels and overlaps",
        ["История покрытия"] = "Coverage history",
        ["Роуминг"] = "Roaming",
        ["Клиенты Wi-Fi"] = "Wi-Fi clients",
        ["Несколько роутеров"] = "Multiple routers",
        ["Начать опрос"] = "Start monitoring",
        ["Открыть показатели"] = "Open metrics",
        ["Задать группу"] = "Set group",
        ["Группа"] = "Group",
        ["Профиль"] = "Profile",
        ["Обновление"] = "Updated",
        ["Дополнительные точки доступа"] = "Additional access points",
        ["Модель маршрутов"] = "Route model",
        ["Маршрут"] = "Route",
        ["Сервер"] = "Server",
        ["Страна"] = "Country",
        ["Город"] = "City",
        ["Выше"] = "Move up",
        ["Ниже"] = "Move down",
        ["↑ Выше"] = "↑ Move up",
        ["↓ Ниже"] = "↓ Move down",
        ["SSH   /   Мониторинг"] = "SSH   /   Monitoring",
        ["SSH   /   Только чтение"] = "SSH   /   Read-only",
        ["Клиенты в сети"] = "Online clients",
        ["Отключённые клиенты"] = "Disconnected clients",
        ["Подключение не подтверждено"] = "Connection unconfirmed",
        ["Автопрокрутка"] = "Auto-scroll",
        ["Версии DNS"] = "DNS versions",
        ["Включить ежедневное расписание"] = "Enable daily schedule",
        ["Возможности платформ"] = "Platform capabilities",
        ["Войти и прочитать"] = "Sign in and read",
        ["Все уровни"] = "All levels",
        ["Вставить"] = "Paste",
        ["Вторая"] = "Secondary",
        ["Выполнять по расписанию"] = "Run on schedule",
        ["Графики, сравнение клиентов и экспорт"] = "Charts, client comparison and export",
        ["Да"] = "Yes",
        ["Нет"] = "No",
        ["Диагностика с ПК"] = "PC diagnostics",
        ["Доступные операции"] = "Available operations",
        ["Журнал и трафик"] = "Log and traffic",
        ["Заголовок"] = "Title",
        ["Закрытый ключ MikroTik"] = "MikroTik private key",
        ["Избранное"] = "Favorites",
        ["Изоляция подсети"] = "Subnet isolation",
        ["Имя, MAC, IP, группа, заметка"] = "Name, MAC, IP, group, note",
        ["История конфигурации"] = "Configuration history",
        ["К подключению"] = "Connection settings",
        ["Клиенты и точки"] = "Clients and access points",
        ["Ключ устройства SSH изменился"] = "The device's SSH host key has changed",
        ["Локальный API AdGuard Home"] = "Local AdGuard Home API",
        ["Найти по реестру IEEE MA-L"] = "Look up in the IEEE MA-L registry",
        ["Несколько устройств"] = "Multiple devices",
        ["Новый ключ устройства SSH"] = "New device SSH host key",
        ["Обновить сводку"] = "Refresh summary",
        ["Обновить сравнение"] = "Refresh comparison",
        ["Откатить"] = "Roll back",
        ["Отключить"] = "Disconnect",
        ["Открыть накопители и резервирование"] = "Open storage and backup",
        ["Открыть накопители и резервные копии"] = "Open storage and backups",
        ["Открыть файл измерений"] = "Open measurements file",
        ["Отменить"] = "Cancel",
        ["Отменить операцию"] = "Cancel operation",
        ["Пароль SSH"] = "SSH password",
        ["Подключения и IP"] = "Connections and IPs",
        ["Подключить"] = "Connect",
        ["Подключить снова"] = "Reconnect",
        ["Подтверждённые смены точки"] = "Confirmed access point changes",
        ["Пороги потребления RAM"] = "RAM usage thresholds",
        ["Применить с откатом"] = "Apply with rollback",
        ["Проверить на Flint"] = "Check on Flint",
        ["Проверить службы GL.iNet"] = "Check GL.iNet services",
        ["Просмотреть изменение"] = "Review change",
        ["Разрешать выход только MAC из списка"] = "Allow egress only for listed MAC addresses",
        ["Разрешить запись"] = "Allow write operations",
        ["Разрешить одну операцию"] = "Allow one operation",
        ["Разрешить системные изменения"] = "Allow system changes",
        ["Сводка сети"] = "Network summary",
        ["Система · Накопители и резервирование"] = "System · Storage and backup",
        ["Система → Память"] = "System → Memory",
        ["Соединения ПК"] = "PC connections",
        ["Сохранить для следующего подключения"] = "Save for the next connection",
        ["Сохранить изменение"] = "Save change",
        ["Сохранить локально"] = "Save locally",
        ["Справочник устройств"] = "Device directory",
        ["Сравнение RSSI по точкам"] = "Compare RSSI by access point",
        ["Строка"] = "Row",
        ["Убрать измерения"] = "Remove measurements",
        ["Ускоренный начальный опрос (iburst)"] = "Initial burst polling (iburst)",
        ["Формат файла"] = "File format",
        ["Формат файла измерений"] = "Measurements file format",
        ["Хранение истории"] = "History retention",
        ["Центр управления сетью"] = "Network control center",
        ["Экспорт видимых записей журнала"] = "Export visible log entries",
        ["Ядро (dmesg)"] = "Kernel (dmesg)",
        ["DHCP и соседи"] = "DHCP and neighbors",
        ["FlintBox · Вход в GL.iNet"] = "FlintBox · Sign in to GL.iNet",
        ["FlintBox · Журнал"] = "FlintBox · Log",
        ["RSSI и трафик"] = "RSSI and traffic",
        ["Wi-Fi · QR и подключение ПК"] = "Wi-Fi · QR code and PC connection"
    };
}
