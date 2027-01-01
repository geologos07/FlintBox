// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace FlintBox;

internal sealed class BasicMonitorWindow : Window
{
    const string Unavailable = "Нет данных";
    const string Disconnected = "Связь потеряна. Для нового сеанса вернитесь к подключению.";

    readonly Func<CancellationToken, Task<string>> read;
    readonly Action disposeSession;
    readonly Func<PlatformSample, CancellationToken, Task<string>>? queryGl;
    readonly Button glRead = new() { Content = "Проверить службы GL.iNet" };
    readonly TextBlock glInfo = Label("", "Foreground");
    readonly TextBlock glTime = Label("", "Muted", 12);
    readonly Border glCard;
    readonly CancellationTokenSource lifetime = new();
    readonly DispatcherTimer timer;
    readonly TextBlock status = Label("", "Accent");
    readonly TextBlock lastSample = Label("", "Muted", 12);
    readonly TextBlock restriction = Label("", "Warning");
    readonly TextBlock platform = Label("", "Foreground");
    readonly TextBlock tools = Label("", "Foreground");
    readonly TextBlock uptime = Label("", "Foreground", 21);
    readonly TextBlock cpu = Label("", "Foreground", 21);
    readonly TextBlock memory = Label("", "Foreground", 21);
    readonly TextBlock linkAvailability = Label("", "Muted", 13);
    readonly DataGrid links = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
        SelectionMode = DataGridSelectionMode.Single, MinHeight = 100, MaxHeight = 380, RowHeight = 31
    };
    readonly Button pause = new() { Content = "Пауза" };
    readonly Button refresh = new() { Content = "Обновить" };
    PlatformSample? previous;
    DateTime? lastRead;
    bool busy;
    bool paused;
    bool disconnected;
    bool closed;

    internal BasicMonitorWindow(Profile profile, DeviceMonitor session, PlatformSample first)
        : this(profile, first, session.Read, session.Dispose, session.ReadGlStatus) { }

    BasicMonitorWindow(Profile profile, PlatformSample first, Func<CancellationToken, Task<string>> read,
        Action disposeSession, Func<PlatformSample, CancellationToken, Task<string>>? queryGl = null)
    {
        this.queryGl = queryGl;
        this.read = read;
        this.disposeSession = disposeSession;
        Title = $"FlintBox {MainWindow.BuildNumber}  ·  Базовый мониторинг";
        Width = 1040;
        Height = 780;
        MinWidth = 660;
        MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowState = WindowState.Maximized;
        UseLayoutRounding = true;

        timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(Math.Max(1, profile.Seconds))
        };
        timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += (_, _) => SchedulePoll();
        Closed += (_, _) =>
        {
            closed = true;
            ReleaseSession();
            lifetime.Dispose();
        };

        pause.Click += async (_, _) => await TogglePauseAsync();
        refresh.Click += async (_, _) => await RefreshAsync();
        refresh.Style = (Style)FindResource("Flint.PrimaryButton");
        var logout = new Button { Content = "К подключению" };
        logout.Click += (_, _) => ReturnToLogin();
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(links, "Сетевые интерфейсы");
        links.Columns.Add(Column("Интерфейс", nameof(PlatformLink.Name), 1.2));
        links.Columns.Add(Column("Принято, байт", nameof(PlatformLink.RxBytes), 1, "{0:N0}"));
        links.Columns.Add(Column("Передано, байт", nameof(PlatformLink.TxBytes), 1, "{0:N0}"));

        var toolbar = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        foreach (var button in new[] { refresh, pause, logout })
        {
            button.Margin = new Thickness(0, 0, 8, 4);
            toolbar.Children.Add(button);
        }
        var heading = Label("Базовый мониторинг", "Foreground", 32);
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        var connection = Label($"SSH  ·  {profile.Address}  ·  порт {profile.Port}", "Muted");
        connection.Margin = new Thickness(0, 4, 0, 0);
        lastSample.Margin = new Thickness(0, 3, 0, 0);
        var connectionState = new StackPanel
        {
            Margin = new Thickness(12, 4, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Children = { status, lastSample }
        };
        var header = new DockPanel();
        DockPanel.SetDock(connectionState, Dock.Right);
        header.Children.Add(connectionState);
        header.Children.Add(new StackPanel { Children = { heading, connection, toolbar } });

        var access = Card(Section("Только чтение", restriction));
        access.BorderBrush = FlintAppearance.ColorBrush("Warning");
        var metrics = new UniformGrid { Columns = 3 };
        var uptimeCard = Card(Section("Время работы", uptime));
        var cpuCard = Card(Section("Загрузка CPU", cpu));
        uptimeCard.Margin = cpuCard.Margin = new Thickness(0, 0, 12, 0);
        metrics.Children.Add(uptimeCard);
        metrics.Children.Add(cpuCard);
        metrics.Children.Add(Card(Section("Доступная память", memory)));

        var identity = new Grid();
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        var platformCard = Card(Section("Платформа", platform));
        platformCard.Margin = new Thickness(0, 0, 12, 0);
        var toolsCard = Card(Section("Обнаруженные инструменты", tools));
        Grid.SetColumn(toolsCard, 1);
        identity.Children.Add(platformCard);
        identity.Children.Add(toolsCard);

        linkAvailability.Margin = new Thickness(0, 0, 0, 8);
        glRead.Click += async (_, _) => await RefreshGlAsync();
        glRead.Margin = new Thickness(0, 0, 12, 4);
        glTime.VerticalAlignment = VerticalAlignment.Center;
        glCard = Card(Section("Службы GL.iNet", new StackPanel
        {
            Children = { new WrapPanel { Children = { glRead, glTime } }, glInfo }
        }));
        var network = Card(Section("Сетевые интерфейсы",
            new StackPanel { Children = { linkAvailability, links } }));
        var page = new StackPanel { Margin = new Thickness(24), MaxWidth = 1200 };
        foreach (var element in new FrameworkElement[] { header, access, metrics, identity, glCard, network })
        {
            if (element != header) element.Margin = new Thickness(0, 14, 0, 0);
            page.Children.Add(element);
        }
        Content = new ScrollViewer
        {
            Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Present(first);
    }

    static TextBlock Label(string text, string brush, double size = 14) => new()
    {
        Text = text, Foreground = FlintAppearance.ColorBrush(brush), FontSize = size, TextWrapping = TextWrapping.Wrap
    };

    static StackPanel Section(string title, UIElement content)
    {
        var heading = Label(title, "Muted", 13);
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(0, 0, 0, 7);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return new StackPanel { Children = { heading, content } };
    }

    static Border Card(UIElement content) => new()
    {
        Background = FlintAppearance.ColorBrush("Panel"), BorderBrush = FlintAppearance.ColorBrush("Border"),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(15),
        Child = content
    };

    static DataGridTextColumn Column(string label, string property, double width, string? format = null)
    {
        var path = "Value." + property;
        return new DataGridTextColumn
        {
            Header = label, Width = new DataGridLength(width, DataGridLengthUnitType.Star),
            Binding = new Binding(path) { Mode = BindingMode.OneWay, StringFormat = format }, SortMemberPath = path
        };
    }

    void Present(PlatformSample sample)
    {
        previous = sample;
        lastRead = DateTime.Now;
        restriction.Text = Description(sample.Reason, "Управление устройством недоступно в базовом режиме.");
        platform.Text = $"Модель  ·  {Description(sample.Model)}\n" +
            $"Плата  ·  {Description(sample.Board)}\n" +
            $"Система  ·  {Description(sample.Family)}\n" +
            $"Прошивка  ·  {Description(sample.Firmware)}\n" +
            $"Ядро  ·  {Description(sample.Kernel)}\n" +
            $"Архитектура  ·  {Description(sample.Architecture)}";
        tools.Text = sample.Tools.Count == 0 ? Unavailable : string.Join("  ·  ", sample.Tools);
        uptime.Text = sample.Uptime is { } elapsed
            ? $"{(int)elapsed.TotalDays} д {elapsed.Hours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}" : "—";
        cpu.Text = sample.CpuPercent is { } load ? $"{load:F1} %" : "—";
        memory.Text = sample.AvailableKiB is { } available && sample.TotalKiB is { } total
            ? $"{available / 1024d:N0} из {total / 1024d:N0} МиБ" : "—";
        var profile = GlProfile.Manual(sample);
        glCard.Visibility = profile != null && queryGl != null ? Visibility.Visible : Visibility.Collapsed;
        if (glCard.Visibility != Visibility.Visible)
            glTime.Text = glInfo.Text = "";
        else
        {
            restriction.Text = $"{profile!.Name}  ·  Службы можно проверить вручную. Настройки, порты, прошивка и восстановление недоступны.";
            if (glTime.Text.Length == 0)
                glInfo.Text = "Сводка по данным роутера. Обновляется только по кнопке.";
        }
        RenderLinks(sample.Interfaces);
        UpdateStatus();
    }

    static string Description(string value, string fallback = "—") =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    void RenderLinks(IReadOnlyList<PlatformLink> snapshot)
    {
        LiveRows.Sync(links, snapshot, link => link.Name);
        linkAvailability.Text = snapshot.Count == 0 ? Unavailable : "Накопленные счётчики приёма и передачи";
        links.Visibility = snapshot.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void UpdateStatus()
    {
        status.Text = disconnected ? Disconnected : paused ? "Пауза" : "Подключено";
        status.Foreground = FlintAppearance.ColorBrush(disconnected ? "Danger" : paused ? "Warning" : "Accent");
        lastSample.Text = lastRead is { } time
            ? $"Снимок в {time:HH:mm:ss}  ·  интервал {timer.Interval.TotalSeconds:N0} с" : "";
        pause.Content = paused ? "Продолжить" : "Пауза";
        pause.IsEnabled = !disconnected;
        glRead.IsEnabled = glCard.Visibility == Visibility.Visible && !busy && !disconnected;
        refresh.IsEnabled = !busy && !disconnected;
        refresh.Content = busy ? "Обновление…" : "Обновить";
    }

    void SchedulePoll()
    {
        if (IsLoaded && !closed && !disconnected && !paused && !busy) timer.Start();
    }

    async Task TogglePauseAsync()
    {
        if (closed || disconnected) return;
        paused = !paused;
        timer.Stop();
        UpdateStatus();
        if (!paused) await RefreshAsync();
    }

    async Task RefreshAsync()
    {
        if (closed || disconnected || busy) return;
        timer.Stop();
        busy = true;
        UpdateStatus();
        var token = lifetime.Token;
        try
        {
            var raw = await read(token);
            if (closed) return;
            var sample = PlatformSample.Parse(raw, previous);
            if (sample.FullAccess) LoseConnection();
            else Present(sample);
        }
        catch (Exception) when (closed) { }
        catch (Exception) { LoseConnection(); }
        finally
        {
            busy = false;
            if (!closed)
            {
                UpdateStatus();
                SchedulePoll();
            }
        }
    }

    async Task RefreshGlAsync()
    {
        if (closed || disconnected || busy || queryGl == null || previous is not { } sample ||
            GlProfile.Manual(sample) is not { } profile) return;
        timer.Stop();
        busy = true;
        glInfo.Text = "Проверка служб…";
        glTime.Text = "";
        UpdateStatus();
        try
        {
            var frame = await queryGl(sample, lifetime.Token);
            if (closed) return;
            glInfo.Text = GlStatus.Parse(profile, frame).Describe(profile);
            glTime.Text = $"Ручная проверка  ·  {DateTime.Now:dd.MM.yyyy HH:mm:ss}";
        }
        catch (Exception) when (closed) { }
        catch (Exception) { LoseConnection(); }
        finally
        {
            busy = false;
            if (!closed)
            {
                UpdateStatus();
                SchedulePoll();
            }
        }
    }

    void LoseConnection()
    {
        glTime.Text = glInfo.Text = "";
        glCard.Visibility = Visibility.Collapsed;
        disconnected = true;
        previous = null;
        lastRead = null;
        restriction.Text = "Мониторинг остановлен.";
        platform.Text = tools.Text = Unavailable;
        uptime.Text = cpu.Text = memory.Text = "—";
        RenderLinks([]);
        ReleaseSession();
    }

    void ReleaseSession()
    {
        timer.Stop();
        if (lifetime.IsCancellationRequested) return;
        lifetime.Cancel();
        disposeSession();
    }

    void ReturnToLogin()
    {
        var login = new LoginWindow(false, disconnected ? Disconnected : null);
        Application.Current.MainWindow = login;
        login.Show();
        Close();
    }

    static void CheckGlWindow()
    {
        const string frame = "FBX_PLATFORM_V1\nsystem Linux\nkernel 5.4\nuid 0\nboard glinet,gl-mt3000\ngl 4.11.4\ntool ubus\nFBX_PLATFORM_END\n";
        var profile = new Profile("router.example", "", 5);
        var calls = 0;
        var current = frame;
        var window = new BasicMonitorWindow(profile, PlatformSample.Parse(frame), _ => Task.FromResult(current),
            () => { }, (_, _) => Task.FromResult(++calls == 1
                ? "FBX_GL_V1\nwireless 0\ncable 3\nmesh false\ndpi true\nFBX_GL_END\n"
                : "FBX_GL_V1\nFBX_GL_END\n"));
        try
        {
            window.RefreshAsync().GetAwaiter().GetResult();
            if (calls != 0 || !window.glRead.IsEnabled || window.glCard.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Manual service check only");
            window.RefreshGlAsync().GetAwaiter().GetResult();
            if (!window.glInfo.Text.Contains("Wi-Fi  ·  0") || !window.glInfo.Text.Contains("не настроена") ||
                !window.glInfo.Text.Contains("включён") || window.glTime.Text.Length == 0)
                throw new InvalidOperationException("Service values");
            window.RefreshGlAsync().GetAwaiter().GetResult();
            if (!window.glInfo.Text.Contains("нет данных") || window.glInfo.Text.Contains("Wi-Fi"))
                throw new InvalidOperationException("Stale service state");
            current = frame.Replace("tool ubus\n", "");
            window.RefreshAsync().GetAwaiter().GetResult();
            window.RefreshGlAsync().GetAwaiter().GetResult();
            if (window.glRead.IsEnabled || window.glInfo.Text.Length != 0 || calls != 2)
                throw new InvalidOperationException("Service capability lost");
            current = frame.Replace("4.11.4", "4.11.5");
            window.RefreshAsync().GetAwaiter().GetResult();
            if (!window.disconnected || window.glTime.Text.Length != 0 || window.glRead.IsEnabled)
                throw new InvalidOperationException("Changed firmware");
        }
        finally { window.Close(); }
    }

    internal static void CheckOffline()
    {
        CheckGlWindow();
        const string first = "FBX_PLATFORM_V1\nsystem Linux\nkernel 6.1\ndistro OpenWrt\nnet eth0 123 234\nFBX_PLATFORM_END\n";
        const string next = "FBX_PLATFORM_V1\nsystem Linux\nkernel 6.1\ndistro OpenWrt\nnet eth0 456 789\nFBX_PLATFORM_END\n";
        var profile = new Profile("router.example", "", 5);
        var requests = 0;
        var releases = 0;
        var window = new BasicMonitorWindow(profile, PlatformSample.Parse(first), token =>
        {
            token.ThrowIfCancellationRequested();
            return ++requests <= 2 ? Task.FromResult(next) : Task.FromException<string>(new System.IO.IOException());
        }, () => releases++);
        try
        {
            if (!window.links.IsReadOnly || window.links.Items.Count != 1 || window.WindowState != WindowState.Maximized)
                throw new InvalidOperationException("Начальное состояние базового монитора.");
            var root = (ScrollViewer)window.Content;
            root.Measure(new Size(900, 650));
            root.Arrange(new Rect(0, 0, 900, 650));
            root.UpdateLayout();
            var row = window.links.Items[0];
            window.links.SelectedItem = row;
            window.TogglePauseAsync().GetAwaiter().GetResult();
            if (requests != 0 || !window.paused || window.timer.IsEnabled)
                throw new InvalidOperationException("Пауза базового монитора.");
            window.RefreshAsync().GetAwaiter().GetResult();
            if (requests != 1 || !window.paused || !ReferenceEquals(row, window.links.SelectedItem) ||
                LiveRows.Selected<PlatformLink>(window.links)?.RxBytes != 456)
                throw new InvalidOperationException("Ручное обновление и стабильность выбранного интерфейса.");
            window.TogglePauseAsync().GetAwaiter().GetResult();
            if (requests != 2 || window.paused)
                throw new InvalidOperationException("Продолжение опроса.");
            window.RefreshAsync().GetAwaiter().GetResult();
            window.RefreshAsync().GetAwaiter().GetResult();
            if (requests != 3 || releases != 1 || window.links.Items.Count != 0 || window.refresh.IsEnabled ||
                window.pause.IsEnabled || window.previous != null || window.lastRead != null || window.timer.IsEnabled)
                throw new InvalidOperationException("Остановка и очистка базового монитора после потери связи.");
        }
        finally { window.Close(); }
        if (releases != 1)
            throw new InvalidOperationException("Повторное освобождение сеанса базового мониторинга.");
    }
}
