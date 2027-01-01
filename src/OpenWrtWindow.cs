// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FlintBox;

internal sealed class OpenWrtWindow : Window
{
    const string Ready = "Данные прочитаны с устройства.";
    const string ReadError = "Не удалось прочитать раздел. Проверьте подключение и обновите данные.";
    const string Reread = "Для следующего изменения обновите данные раздела.";
    static readonly string[] Groups = ["Сеть", "DHCP", "DNS", "Wi-Fi", "Клиенты"];
    static readonly TimeSpan ConfirmationTime = TimeSpan.FromSeconds(40);
    static readonly Operation[] Operations =
    [
        new("LAN и WAN", "IPv4 действующего статического LAN, активный IPv4 uplink через DHCP и его метрика", "Метрика uplink. Адрес LAN, тип WAN и параметры подключения требуют отдельной проверки схемы.",
            "Интерфейсы и настройки LAN/WAN.", "IP и маска LAN, профиль WAN, параметры IPv4/IPv6 в поддерживаемых схемах."),
        new("DHCP и привязки", "Активный пул IPv4, срок аренды, уникальные привязки MAC/IPv4", "Срок аренды и имя существующей привязки. Для границ пула и смены адреса нужна проверка подсети и коллизий.",
            "Пулы IPv4 и статические аренды.", "Границы пула и срок аренды, добавление, правка и удаление поддерживаемых привязок."),
        new("DNS", "Скалярные параметры единственного работающего dnsmasq", "TTL локальных записей, требование домена, заданный размер кэша и включение защиты от DNS rebinding. История позволяет вернуть отдельное поле TTL, домена или кэша с откатом.",
            "Системные серверы dnsmasq и поддерживаемые локальные имена.", "Системные серверы, параметры dnsmasq и локальные имена."),
        new("Wi-Fi, гости и каналы", "SSID, скрытие и настроенный канал активных точек доступа", "SSID и скрытие действующей точки доступа. Канал только для чтения. Гостевая топология, пароль и радиопараметры требуют отдельных проверок.",
            "Поддерживаемые основные и гостевые сети, радио и канал.", "Параметры существующих сетей и радио при подтверждённой схеме."),
        new("Firewall, NAT и маршруты", "В настройках OpenWrt чтение правил недоступно.", "Проверка правил и маршрутов используется для допуска других изменений. Редактор правил не квалифицирован.",
            "Поддерживаемые правила, перенаправления портов и маршруты.", "Правки поддерживаемых правил, перенаправлений и статических маршрутов с защитой отката."),
        new("Службы", "Проверка состояния dnsmasq и сетевых интерфейсов при допуске.", "Управление службами требует отдельной проверки команд и восстановления.",
            "Показатели служб, доступные в полном сеансе.", "Действия с конкретными службами доступны в их разделах при отдельном допуске."),
        new("Резервные копии", "В настройках OpenWrt просмотр копий недоступен.", "Перед записью создаётся защитный снимок пакета UCI. Экспорт и восстановление пользователем требуют отдельного адаптера.",
            "Проверка и просмотр поддерживаемых копий конфигурации.", "Создание и восстановление поддерживаемых копий через соответствующий раздел."),
        new("Журнал и терминал", "В настройках OpenWrt просмотр журнала недоступен.", "Интерактивный терминал отсутствует в сеансе настроек OpenWrt.",
            "Системный журнал и события ядра.", "Терминал открывается отдельным интерактивным SSH-сеансом.")
    ];

    readonly Func<string, CancellationToken, Task<OpenWrtPage>> read;
    readonly Func<OpenWrtPage, OpenWrtField, string, bool, Func<TimeSpan, CancellationToken, Task<bool>>,
        CancellationToken, Task<string>> apply;
    readonly Action disposeSession;
    readonly CancellationTokenSource lifetime = new();
    readonly ListBox navigation = new() { ItemsSource = Groups, SelectedIndex = 0 };
    readonly Button refresh = new() { Content = "Обновить" };
    readonly Button operations = new() { Content = "Доступные операции" };
    readonly Button revisions = new() { Content = "Версии DNS", Visibility = Visibility.Collapsed };
    readonly CheckBox writeGrant = new() { Content = "Разрешить запись" };
    readonly TextBlock mode = Label("", "Muted", 13);
    readonly TextBlock sectionTitle = Heading("", 24, AutomationHeadingLevel.Level2);
    readonly TextBlock availability = Label("", "Muted");
    readonly TextBlock status = Label("", "Muted");
    readonly DataGrid fields = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
        CanUserReorderColumns = false, SelectionMode = DataGridSelectionMode.Single,
        MinHeight = 75, MaxHeight = 340, RowHeight = 34
    };
    readonly TextBlock fieldTitle = Heading("Параметр", 18, AutomationHeadingLevel.Level3);
    readonly TextBlock fieldHint = Label("", "Muted");
    readonly TextBlock fieldRisk = Label("", "Warning");
    readonly TextBox value = new() { MaxLength = 1024, MinWidth = 160, MaxWidth = 540, HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly Button preview = new() { Content = "Просмотреть изменение" };
    readonly Border editor;
    readonly StackPanel settings;
    readonly Border review;
    readonly TextBlock reviewTitle = Heading("", 22, AutomationHeadingLevel.Level3);
    readonly TextBlock reviewDetail = Label("", "Foreground");
    readonly TextBlock reviewWarning = Label("", "Warning");
    readonly TextBlock countdown = Label("", "Warning", 18);
    readonly Button start = new() { Content = "Применить с откатом" };
    readonly Button back = new() { Content = "Отмена" };
    readonly Button keep = new() { Content = "Сохранить изменение" };
    readonly Button rollback = new() { Content = "Откатить" };
    readonly WrapPanel previewActions;
    readonly WrapPanel confirmActions;
    OpenWrtPage? page;
    PendingChange? pending;
    bool busy;
    bool closed;

    sealed record PendingChange(OpenWrtField Field, string Input);
    sealed record Operation(string Name, string OpenWrtRead, string OpenWrtWrite, string GlRead, string GlWrite);

    internal OpenWrtWindow(OpenWrtSession session, PlatformSample sample)
        : this(sample, session.ReadAsync, session.ApplyAsync, session.Dispose)
    {
        revisions.Visibility = Visibility.Visible;
        revisions.Click += async (_, _) =>
        {
            session.ShowDnsRevisions(this);
            await ReadGroupAsync();
        };
    }

    OpenWrtWindow(PlatformSample sample, Func<string, CancellationToken, Task<OpenWrtPage>> read,
        Func<OpenWrtPage, OpenWrtField, string, bool, Func<TimeSpan, CancellationToken, Task<bool>>,
            CancellationToken, Task<string>> apply, Action disposeSession)
    {
        this.read = read;
        this.apply = apply;
        this.disposeSession = disposeSession;
        Title = $"FlintBox {MainWindow.BuildNumber}  ·  Настройки OpenWrt";
        Width = 1080;
        Height = 780;
        MinWidth = 720;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowState = WindowState.Maximized;
        UseLayoutRounding = true;

        var title = Heading("Настройки OpenWrt", 30, AutomationHeadingLevel.Level1);
        var identity = Label(string.Join("  ·  ", new[] { sample.Model, sample.Firmware, sample.Board }
            .Where(item => !string.IsNullOrWhiteSpace(item)).Distinct()), "Muted");
        var logout = new Button { Content = "К подключению" };
        var headerActions = ButtonBar(refresh, operations, revisions, logout);
        headerActions.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(headerActions, Dock.Right);
        var header = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 20),
            Children = { headerActions, new StackPanel { Children = { title, identity } } }
        };
        DockPanel.SetDock(header, Dock.Top);

        navigation.Margin = new Thickness(0, 10, 0, 16);
        navigation.Padding = new Thickness(4);
        AutomationProperties.SetName(navigation, "Разделы OpenWrt");
        var side = Card(new StackPanel
        {
            Children =
            {
                Heading("Разделы", 16, AutomationHeadingLevel.Level2), navigation,
                writeGrant, Below(mode, 6), Below(Label("Разрешение действует до выхода из этого окна.", "Muted", 12), 5)
            }
        });
        side.Width = 214;
        side.Margin = new Thickness(0, 0, 20, 0);
        side.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(side, Dock.Left);

        fields.Columns.Add(Column("Параметр", nameof(OpenWrtField.Label), 1.15));
        fields.Columns.Add(Column("Интерфейс или устройство", nameof(OpenWrtField.TargetLabel), 1.3));
        fields.Columns.Add(Column("Текущее значение", nameof(OpenWrtField.Current), 1.35));
        fields.Columns.Add(Column("Операция", nameof(OpenWrtField.Access), 1));
        AutomationProperties.SetName(fields, "Текущие параметры раздела");
        AutomationProperties.SetName(value, "Новое значение параметра");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        preview.Style = (Style)FindResource("Flint.PrimaryButton");
        editor = Card(new StackPanel
        {
            Children =
            {
                fieldTitle, Below(fieldHint, 4), Below(fieldRisk, 5),
                Below(Label("Новое значение", "Muted", 13), 14),
                Below(value, 4), ButtonBar(preview)
            }
        });
        editor.Margin = new Thickness(0, 14, 0, 0);
        settings = new StackPanel { Children = { fields, editor } };

        start.Foreground = keep.Foreground = FlintAppearance.ColorBrush("Warning");
        start.BorderBrush = keep.BorderBrush = FlintAppearance.ColorBrush("Warning");
        previewActions = ButtonBar(back, start);
        confirmActions = ButtonBar(rollback, keep);
        review = Card(new StackPanel
        {
            Children =
            {
                reviewTitle, Below(reviewDetail, 14), Below(reviewWarning, 12), Below(countdown, 14),
                previewActions, confirmActions
            }
        });
        review.BorderBrush = FlintAppearance.ColorBrush("Warning");

        var body = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                MaxWidth = 1080, Margin = new Thickness(0, 0, 12, 12),
                Children = { sectionTitle, Below(availability, 5), Below(settings, 14), Below(review, 14) }
            }
        };
        var footer = Card(status);
        footer.Margin = new Thickness(0, 10, 0, 0);
        footer.Padding = new Thickness(14, 10, 14, 10);
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(24), Children = { header, footer, side, body } };

        Loaded += async (_, _) => await ReadGroupAsync();
        Closed += (_, _) => ReleaseSession();
        logout.Click += (_, _) => ReturnToLogin();
        operations.Click += (_, _) => ShowOperations(this, OperationStatus((string)navigation.SelectedItem, page,
            writeGrant.IsChecked == true));
        refresh.Click += async (_, _) => await ReadGroupAsync();
        navigation.SelectionChanged += async (_, _) => await ReadGroupAsync();
        fields.SelectionChanged += (_, _) => ShowField();
        value.TextChanged += (_, _) => UpdateControls();
        writeGrant.Checked += (_, _) => UpdateControls();
        writeGrant.Unchecked += (_, _) => UpdateControls();
        preview.Click += (_, _) => PreviewChange();
        back.Click += (_, _) => CancelPreview();
        start.Click += async (_, _) => await ApplyAsync();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || pending is null || busy) return;
            CancelPreview();
            e.Handled = true;
        };
        SetStatus("Выберите раздел для чтения.");
        ShowPage(null);
    }

    static string OperationStatus(string group, OpenWrtPage? snapshot, bool granted)
    {
        if (snapshot is null) return $"{group} · обновите раздел для проверки доступа.";
        string read = snapshot.Config is null ? "Чтение недоступно." : $"Чтение — параметров {snapshot.Fields.Count}.";
        if (snapshot.Block is string reason) return $"{group} · {read} Запись недоступна. {reason}";
        int writable = snapshot.Fields.Count(field => field.Writable);
        string write = writable == 0 ? "Запись недоступна для этих полей." : granted
            ? $"Запись с подтверждением и откатом — параметров {writable}."
            : $"Запись — требуется разрешение в сеансе. Параметров с откатом {writable}.";
        return $"{group} · {read} {write}";
    }

    internal static void ShowOperations(Window owner, string? currentStatus = null)
    {
        StackPanel Platform(bool openWrt)
        {
            var panel = new StackPanel { Margin = new Thickness(12) };
            panel.Children.Add(Label(openWrt
                ? "Доступ к полям проверяется при чтении раздела. При неизвестной схеме запись закрыта. Базовые сведения о платформе доступны в режиме мониторинга."
                : "Полный сеанс для Flint 2 GL-MT6000 на проверенной штатной версии 4.11.5 с правами root. Для изменений дополнительно проверяется схема каждого раздела. При неподтверждённой платформе работает базовый мониторинг.", "Muted"));
            if (openWrt && currentStatus is not null) panel.Children.Add(Below(Label(currentStatus, "Foreground"), 10));
            foreach (var operation in Operations)
            {
                var details = new StackPanel
                {
                    Children =
                    {
                        Heading(operation.Name, 16, AutomationHeadingLevel.Level2),
                        Below(Label("Чтение — " + (openWrt ? operation.OpenWrtRead : operation.GlRead), "Foreground"), 4),
                        Below(Label("Запись и ограничения — " + (openWrt ? operation.OpenWrtWrite : operation.GlWrite), "Muted"), 4)
                    }
                };
                panel.Children.Add(Below(Card(details), 8));
            }
            return panel;
        }

        TabItem Tab(string title, bool openWrt) => new()
        {
            Header = title,
            Content = new ScrollViewer { Content = Platform(openWrt), VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        var tabs = new TabControl { Items = { Tab("OpenWrt", true), Tab("GL.iNet", false) },
            SelectedIndex = owner is OpenWrtWindow ? 0 : 1 };
        var dialog = new Window
        {
            Owner = owner, Title = "Доступные операции", Width = 800, Height = 680, MinWidth = 540, MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = tabs
        };
        dialog.ShowDialog();
    }

    static TextBlock Label(string text, string brush, double size = 14) => new()
    {
        Text = text, Foreground = FlintAppearance.ColorBrush(brush), FontSize = size, TextWrapping = TextWrapping.Wrap
    };

    static TextBlock Heading(string text, double size, AutomationHeadingLevel level)
    {
        var heading = Label(text, "Foreground", size);
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, level);
        return heading;
    }

    static T Below<T>(T element, double gap) where T : FrameworkElement
    {
        element.Margin = new Thickness(0, gap, 0, 0);
        return element;
    }

    static Border Card(UIElement content) => new()
    {
        Background = FlintAppearance.ColorBrush("Panel"), BorderBrush = FlintAppearance.ColorBrush("Border"),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16),
        Child = content
    };

    static WrapPanel ButtonBar(params Button[] buttons)
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(0, 0, 8, 4);
            bar.Children.Add(button);
        }
        return bar;
    }

    static DataGridTextColumn Column(string label, string property, double width) => new()
    {
        Header = label, Width = new DataGridLength(width, DataGridLengthUnitType.Star),
        Binding = new Binding(property) { Mode = BindingMode.OneWay }
    };

    static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    void SetStatus(string text, string brush = "Muted")
    {
        status.Text = text;
        status.Foreground = FlintAppearance.ColorBrush(brush);
    }

    async Task ReadGroupAsync()
    {
        if (closed || busy || pending is not null || navigation.SelectedItem is not string group) return;
        busy = true;
        sectionTitle.Text = group;
        SetStatus($"Чтение раздела «{group}»…");
        ShowPage(null);
        try
        {
            var snapshot = await read(group, lifetime.Token);
            if (closed) return;
            ShowPage(snapshot);
            if (snapshot.Block is string reason) SetStatus(reason, "Warning");
            else SetStatus(Ready, "Accent");
        }
        catch (Exception)
        {
            if (!closed)
            {
                availability.Text = "Данные раздела недоступны.";
                SetStatus(ReadError, "Danger");
            }
        }
        finally
        {
            busy = false;
            if (!closed) UpdateControls();
        }
    }

    void ShowPage(OpenWrtPage? snapshot)
    {
        page = snapshot;
        sectionTitle.Text = (string)navigation.SelectedItem;
        availability.Text = snapshot?.Block ?? (snapshot is null ? "Ожидание данных раздела." :
            snapshot.Config is null ? "Раздел доступен только для чтения." : "Допуск к изменению проверен для этого раздела.");
        availability.Foreground = FlintAppearance.ColorBrush(snapshot?.Block is null ? "Muted" : "Warning");
        fields.ItemsSource = snapshot?.Fields;
        fields.Visibility = VisibleWhen(snapshot?.Fields.Count > 0);
        fields.SelectedIndex = -1;
        ShowField();
    }

    void ShowField()
    {
        var field = fields.SelectedItem as OpenWrtField;
        fieldTitle.Text = field == null ? "Параметр" : $"{field.Label} · {field.TargetLabel}";
        fieldHint.Text = field?.Hint ?? "";
        fieldRisk.Text = field?.Risk ?? "";
        fieldHint.Visibility = VisibleWhen(fieldHint.Text.Length > 0);
        fieldRisk.Visibility = VisibleWhen(fieldRisk.Text.Length > 0);
        value.Text = field?.Current ?? "";
        UpdateControls();
    }

    bool CanEdit =>
        page is { Config: not null, Block: null } &&
        fields.SelectedItem is OpenWrtField selection && page.Fields.Contains(selection) &&
        selection.Writable;

    void UpdateControls()
    {
        bool available = !closed && !busy && pending is null;
        bool writeAllowed = writeGrant.IsChecked == true;
        navigation.IsEnabled = refresh.IsEnabled = operations.IsEnabled = revisions.IsEnabled = available;
        writeGrant.IsEnabled = available &&
            (writeAllowed || page is { Config: not null, Block: null } && page.Fields.Any(field => field.Writable));
        mode.Text = writeAllowed ? "Запись разрешена в сеансе" : "Только чтение";
        mode.Foreground = FlintAppearance.ColorBrush(writeAllowed ? "Warning" : "Muted");
        settings.Visibility = VisibleWhen(pending is null);
        review.Visibility = VisibleWhen(pending is not null);
        bool editableField = CanEdit;
        editor.Visibility = VisibleWhen(editableField);
        value.IsReadOnly = !available || !writeAllowed || !editableField;
        preview.IsEnabled = !value.IsReadOnly && fields.SelectedItem is OpenWrtField field && value.Text != field.Current;
        previewActions.Visibility = VisibleWhen(pending is not null && !busy);
        start.IsEnabled = !busy;
    }

    void PreviewChange()
    {
        if (!preview.IsEnabled || page?.Config is not { } config || fields.SelectedItem is not OpenWrtField field) return;
        try
        {
            var plan = OpenWrtSettings.Plan(config, field, value.Text);
            pending = new PendingChange(field, value.Text);
            reviewTitle.Text = "Проверьте изменение";
            reviewDetail.Text = plan.Description;
            reviewWarning.Text = "Возможен разрыв связи. Устройство получит срок отката 60 секунд. " +
                "Если вы не подтвердите результат, будет запущен автоматический откат.";
            countdown.Visibility = confirmActions.Visibility = Visibility.Collapsed;
            back.IsDefault = true;
            SetStatus("Для записи подтвердите предварительный просмотр.", "Warning");
            UpdateControls();
            back.Focus();
        }
        catch (InvalidDataException error)
        {
            SetStatus(error.Message, "Danger");
        }
    }

    void CancelPreview()
    {
        if (busy) return;
        back.IsDefault = false;
        pending = null;
        SetStatus("Изменение отменено.");
        UpdateControls();
        preview.Focus();
    }

    async Task ApplyAsync()
    {
        if (closed || busy || pending is not { } request || page is not { } snapshot || writeGrant.IsChecked != true) return;
        busy = true;
        back.IsDefault = false;
        reviewTitle.Text = "Применение изменения";
        SetStatus("Проверяется состояние устройства перед записью…", "Warning");
        UpdateControls();
        string result;
        string resultColor = "Foreground";
        try
        {
            result = await apply(snapshot, request.Field, request.Input, writeGrant.IsChecked == true,
                ConfirmAsync, lifetime.Token);
        }
        catch (InvalidDataException error)
        {
            result = error.Message;
            resultColor = "Danger";
        }
        catch (Exception)
        {
            result = "Итог операции неизвестен. Проверьте настройки после истечения срока отката.";
            resultColor = "Danger";
        }
        busy = false;
        pending = null;
        if (closed) return;
        reviewDetail.Text = "";
        ShowPage(null);
        availability.Text = Reread;
        SetStatus(result, resultColor);
        refresh.Focus();
    }

    Task<bool> ConfirmAsync(TimeSpan remaining, CancellationToken token) => Dispatcher.CheckAccess()
        ? AskToKeepAsync(token, remaining)
        : Dispatcher.InvokeAsync(() => AskToKeepAsync(token, remaining)).Task.Unwrap();

    async Task<bool> AskToKeepAsync(CancellationToken token, TimeSpan timeLimit)
    {
        if (closed || token.IsCancellationRequested || pending is null) return false;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var elapsed = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
        void Tick(object? sender, EventArgs e)
        {
            var seconds = (int)Math.Ceiling((timeLimit - elapsed.Elapsed).TotalSeconds);
            countdown.Text = seconds > 0 ? $"Осталось {seconds} с" : "Время подтверждения истекло.";
            if (seconds <= 0) completion.TrySetResult(false);
        }
        void Keep(object sender, RoutedEventArgs e) =>
            completion.TrySetResult(!closed && !token.IsCancellationRequested && elapsed.Elapsed < timeLimit);
        void Revert(object sender, RoutedEventArgs e) => completion.TrySetResult(false);
        void Escape(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            completion.TrySetResult(false);
            e.Handled = true;
        }

        using var remoteCancellation = token.Register(() => completion.TrySetResult(false));
        using var windowCancellation = lifetime.Token.Register(() => completion.TrySetResult(false));
        reviewTitle.Text = "Подтвердите результат";
        reviewWarning.Text = "Сохраните изменение, если связь и работа сети в порядке. " +
            "При отмене, истечении времени или закрытии окна сработает откат.";
        countdown.Visibility = confirmActions.Visibility = Visibility.Visible;
        rollback.IsDefault = true;
        keep.Click += Keep;
        rollback.Click += Revert;
        PreviewKeyDown += Escape;
        timer.Tick += Tick;
        timer.Start();
        Tick(null, EventArgs.Empty);
        SetStatus("Ожидается подтверждение для сохранения изменения.", "Warning");
        rollback.Focus();
        try
        {
            return await completion.Task && !closed && !token.IsCancellationRequested &&
                elapsed.Elapsed < timeLimit;
        }
        finally
        {
            timer.Stop();
            keep.Click -= Keep;
            rollback.Click -= Revert;
            PreviewKeyDown -= Escape;
            rollback.IsDefault = false;
            if (!closed)
            {
                confirmActions.Visibility = countdown.Visibility = Visibility.Collapsed;
                reviewTitle.Text = "Проверка результата";
                SetStatus("Ожидается проверка итогового состояния устройства…", "Warning");
            }
        }
    }

    void ReleaseSession()
    {
        if (closed) return;
        closed = true;
        lifetime.Cancel();
        disposeSession();
        lifetime.Dispose();
        page = null;
        pending = null;
        fields.ItemsSource = null;
        value.Text = "";
    }

    void ReturnToLogin()
    {
        var notice = busy && pending is not null
            ? "Сеанс OpenWrt завершён во время операции. Проверьте настройки после истечения срока отката."
            : null;
        var login = new LoginWindow(false, notice);
        Application.Current.MainWindow = login;
        login.Show();
        Close();
    }

    internal static void CheckOffline()
    {
        const string frame = "FBX_PLATFORM_V1\nsystem Linux\nkernel 6.1\ndistro OpenWrt\nFBX_PLATFORM_END\n";
        int reads = 0;
        int writes = 0;
        int releases = 0;
        const string blocked = "Метод настройки недоступен.";
        const string reverted = "Изменение отменено, исходное состояние проверено.";
        var config = new NetworkConfig("network", new string('a', 64), new Dictionary<string, string>
        {
            ["wan"] = "interface", ["wan.proto"] = "dhcp", ["wan.metric"] = "10"
        });
        var editable = new OpenWrtPage(config, OpenWrtSettings.Fields(config), null);
        var channel = new OpenWrtField("Wi-Fi", "Настроенный канал", "radio0", "channel", "36", "", "")
            { Writable = false };
        var readOnlyConfig = new NetworkConfig("wireless", new string('b', 64), new Dictionary<string, string>());
        var readOnlyPage = new OpenWrtPage(readOnlyConfig, [channel], null);
        if (!OperationStatus("Сеть", editable, false).Contains("требуется разрешение", StringComparison.Ordinal) ||
            !OperationStatus("Сеть", editable, true).Contains("подтверждением и откатом", StringComparison.Ordinal) ||
            !OperationStatus("Сеть", editable with { Block = blocked }, true).Contains(blocked, StringComparison.Ordinal) ||
            !OperationStatus("Wi-Fi", readOnlyPage, true).Contains("Запись недоступна", StringComparison.Ordinal) ||
            !OperationStatus("DNS", null, false).Contains("обновите раздел", StringComparison.Ordinal))
            throw new InvalidOperationException("Отображение допуска и ограничений OpenWrt.");
        OpenWrtWindow window = null!;
        window = new OpenWrtWindow(PlatformSample.Parse(frame),
            (_, _) => ++reads switch
            {
                1 => Task.FromResult(editable),
                2 => Task.FromResult(new OpenWrtPage(null, [], blocked)),
                _ => Task.FromException<OpenWrtPage>(new IOException("raw remote diagnostic"))
            },
            async (page, field, input, allowed, confirm, token) =>
            {
                writes++;
                if (!ReferenceEquals(page, editable) || field.Option != "metric" || input != "020" || !allowed ||
                    await window.AskToKeepAsync(new CancellationToken(true), ConfirmationTime) ||
                    await window.AskToKeepAsync(token, TimeSpan.Zero))
                    throw new InvalidOperationException("Допуск, отмена или срок подтверждения OpenWrt.");

                var decision = confirm(ConfirmationTime, token);
                if (decision.IsCompleted || window.keep.IsDefault || !window.rollback.IsDefault ||
                    window.confirmActions.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Безопасное действие при подтверждении OpenWrt.");
                window.rollback.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (await decision)
                    throw new InvalidOperationException("Отмена подтверждения OpenWrt.");
                return reverted;
            },
            () => releases++);
        try
        {
            if (!window.fields.IsReadOnly || window.navigation.Items.Count != 5 ||
                window.WindowState != WindowState.Maximized || window.writeGrant.IsChecked == true ||
                window.writeGrant.IsEnabled || window.preview.IsEnabled)
                throw new InvalidOperationException("Начальное состояние окна OpenWrt.");

            var layout = (FrameworkElement)window.Content;
            layout.Measure(new Size(900, 620));
            layout.Arrange(new Rect(0, 0, 900, 620));
            layout.UpdateLayout();
            window.ReadGroupAsync().GetAwaiter().GetResult();
            window.fields.SelectedIndex = 0;
            if (!window.writeGrant.IsEnabled || !window.value.IsReadOnly || window.preview.IsEnabled)
                throw new InvalidOperationException("Запись отключена до явного разрешения OpenWrt.");
            window.writeGrant.IsChecked = true;
            window.value.Text = "invalid";
            window.PreviewChange();
            if (window.pending is not null || window.status.Text != editable.Fields[0].Hint)
                throw new InvalidOperationException("Проверка формата нового значения OpenWrt.");
            window.value.Text = "020";
            window.PreviewChange();
            if (window.pending is null || writes != 0 || !window.back.IsDefault || window.navigation.IsEnabled || window.operations.IsEnabled ||
                !window.reviewDetail.Text.Contains("Новое значение — «20»", StringComparison.Ordinal))
                throw new InvalidOperationException("Предварительный просмотр записи OpenWrt.");
            window.CancelPreview();
            if (window.pending is not null || writes != 0 || !window.navigation.IsEnabled)
                throw new InvalidOperationException("Отмена предварительного просмотра OpenWrt.");

            window.PreviewChange();
            var applying = window.Dispatcher.InvokeAsync(window.ApplyAsync).Task.Unwrap();
            var wait = new DispatcherFrame();
            var guard = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
                { Interval = TimeSpan.FromSeconds(3) };
            guard.Tick += (_, _) => wait.Continue = false;
            _ = applying.ContinueWith(_ => window.Dispatcher.InvokeAsync(() => wait.Continue = false),
                TaskScheduler.Default);
            guard.Start();
            try { Dispatcher.PushFrame(wait); }
            finally { guard.Stop(); }
            if (!applying.IsCompleted)
                throw new InvalidOperationException("Подтверждение OpenWrt не завершилось на стенде.");
            applying.GetAwaiter().GetResult();
            if (writes != 1 || window.status.Text != reverted || window.page is not null || window.preview.IsEnabled)
                throw new InvalidOperationException("Результат операции и сброс снимка OpenWrt.");

            window.writeGrant.IsChecked = false;
            window.ReadGroupAsync().GetAwaiter().GetResult();
            if (window.availability.Text != blocked || window.status.Text != blocked || window.preview.IsEnabled)
                throw new InvalidOperationException("Чтение раздела OpenWrt с блокировкой записи.");
            window.ReadGroupAsync().GetAwaiter().GetResult();
            if (reads != 3 || window.page is not null || window.status.Text != ReadError ||
                window.fields.Visibility != Visibility.Collapsed || window.preview.IsEnabled)
                throw new InvalidOperationException("Очистка данных OpenWrt после ошибки чтения.");
            window.ShowPage(readOnlyPage);
            window.fields.SelectedIndex = 0;
            if (window.writeGrant.IsEnabled || window.preview.IsEnabled || window.CanEdit || !window.value.IsReadOnly)
                throw new InvalidOperationException("Канал OpenWrt доступен только для чтения.");
        }
        finally { window.Close(); }
        if (releases != 1)
            throw new InvalidOperationException("Освобождение сеанса настроек OpenWrt.");
    }
}
