// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace FlintBox;

public partial class MainWindow
{
    private void OpenFamily(Window owner, string? selectedMac, bool openAdGuard = false)
    {
        var active = session;
        var currentProfile = profile;
        bool SessionCurrent() => active is not null && ReferenceEquals(active, session) &&
            ReferenceEquals(currentProfile, profile) && !failed && !paused && !lifetime.IsCancellationRequested;
        bool CanRead() => SessionCurrent() && !deviceOperation;
        DeviceOperations Obtain(out string? password)
        {
            if (!CanRead() || !GetOperationPassword(out password) || !CanRead())
                throw new OperationCanceledException();
            return Operations;
        }

        Task<FamilyProfilesView> Profiles(CancellationToken token) =>
            Obtain(out var password).ReadFamilyProfiles(password, token);
        Task<FamilyAghView> Agh(Window owner, bool details, CancellationToken token)
        {
            var operations = Obtain(out var password);
            if (!ReadAdGuardCredentials(owner, out int port, out string? auth) || !CanRead())
                throw new OperationCanceledException();
            return operations.ReadFamilyAgh(password, port, auth, new(null, true, details), token);
        }

        Task<FamilyAghView> Panel(Window dialogOwner, bool details, CancellationToken token)
        {
            var operations = Obtain(out var password);
            var secret = FamilyWindow.PanelPassword(dialogOwner, currentProfile.Address, details);
            if (secret is null || !CanRead() || token.IsCancellationRequested)
                throw new OperationCanceledException();
            return operations.ReadPanelAgh(password, secret, details, token);
        }

        IReadOnlyList<Client> ObservedClients() => SessionCurrent() ? merged : [];
        bool CacheAvailable() => CanRead() && !Observation;
        bool CanWrite() => CacheAvailable() && !busy &&
            Operations.Features.Route(DeviceOperation.ConfigChange) == DeviceAccess.Uci;

        async Task<string> RunAdapter(string kind, string target, string revision, FamilyWriteValue? value,
            CancellationToken token)
        {
            if (value is not null && !CanWrite()) return "FBX_FAMILY forbidden";
            var operations = Obtain(out var password);
            if (value is null) return await operations.RunFamilyWriteAdapter(password, kind, target, revision, null, token);
            if (!CanWrite()) return "FBX_FAMILY forbidden";
            deviceOperation = true;
            timer.Stop();
            try
            {
                return await operations.RunFamilyWriteAdapter(password, kind, target, revision, value, token);
            }
            finally
            {
                deviceOperation = false;
                if (!paused && !lifetime.IsCancellationRequested) timer.Start();
            }
        }

        var window = new FamilyWindow($"{currentProfile.Name} · {currentProfile.Address}",
            SessionCurrent, ObservedClients, Profiles, Agh, CacheAvailable,
            () => OpenMemory(this, new RoutedEventArgs()), CanWrite, RunAdapter, selectedMac,
            openAdGuard: openAdGuard, health: token => Obtain(out var password).ReadAghHealth(password, token),
            panel: Panel) { Owner = owner };
        window.ShowDialog();
    }
}

internal partial class FamilyWindow : Window
{
    private sealed record Choice<T>(T Value, string Label);
    private sealed record ClientChoice(string? Mac, string Label);
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(2);
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Func<bool> sessionCurrent;
    private readonly Func<IReadOnlyList<Client>> observedClients;
    private readonly Func<CancellationToken, Task<FamilyProfilesView>> readProfiles;
    private readonly Func<Window, bool, CancellationToken, Task<FamilyAghView>> readAgh;
    private readonly Func<bool> cacheAvailable;
    private readonly Action openCache;
    private readonly List<Choice<FamilyDowntime>> intervals = [];
    private FamilyProfilesView? profiles;
    private FamilyAghView? agh;
    private DateTimeOffset profilesAt, aghAt;
    private bool closed;

    internal FamilyWindow(string device, Func<bool> sessionCurrent, Func<IReadOnlyList<Client>> observedClients,
        Func<CancellationToken, Task<FamilyProfilesView>> readProfiles,
        Func<Window, bool, CancellationToken, Task<FamilyAghView>> readAgh,
        Func<bool> cacheAvailable, Action openCache, Func<bool>? writeAllowed = null,
        Func<string, string, string, FamilyWriteValue?, CancellationToken, Task<string>>? runAdapter = null,
        string? selectedMac = null, Func<string, bool>? confirmWrite = null,
        bool openAdGuard = false, Func<CancellationToken, Task<FamilyAghHealth>>? health = null,
        Func<Window, bool, CancellationToken, Task<FamilyAghView>>? panel = null)
    {
        this.sessionCurrent = sessionCurrent;
        this.observedClients = observedClients;
        this.readProfiles = readProfiles;
        this.readAgh = readAgh;
        this.cacheAvailable = cacheAvailable;
        this.openCache = openCache;
        this.writeAllowed = writeAllowed ?? (() => false);
        this.runAdapter = runAdapter;
        this.confirmWrite = confirmWrite ?? (question => MessageBox.Show(this, question, "Изменение семейного сервиса",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        InitializeComponent();
        Sections.SelectedItem = openAdGuard ? AghTab : Sections.Items[0];
        readHealth = health;
        readPanel = panel;
        Sections.SelectionChanged += (_, e) =>
        {
            if (e.Source == Sections && AghTab.IsSelected && IsLoaded) FirstHealth();
        };
        Device.Text = device;
        DraftName.Text = "Семейный профиль";
        DayChoice.ItemsSource = Enum.GetValues<DayOfWeek>().Select(day =>
            new Choice<DayOfWeek>(day, Russian.DateTimeFormat.GetDayName(day)));
        DayChoice.SelectedIndex = 0;
        AclChoice.ItemsSource = new[]
        {
            "ACL неизвестен", "ACL разрешает поток", "ACL запрещает поток"
        };
        AclChoice.SelectedIndex = 0;
        AghRankingChoice.ItemsSource = new[]
        {
            new Choice<FamilyRanking>(FamilyRanking.Domains, "Запрашиваемые домены"),
            new Choice<FamilyRanking>(FamilyRanking.Clients, "Клиенты"),
            new Choice<FamilyRanking>(FamilyRanking.BlockedDomains, "Заблокированные домены")
        };
        AghRankingChoice.SelectedIndex = 0;
        RefreshClients(selectedMac: FamilyProfilesView.CanonicalMac(selectedMac ?? ""));
        InvalidateProfiles("Запросите текущие профили. Изменения можно проверить в локальном предпросмотре.");
        InvalidateAgh("Для статистики всей сети войдите с паролем панели GL.iNet. Сводка SSH не требует входа в панель.");
        timer.Tick += (_, _) => Expire();
        Loaded += (_, _) => { timer.Start(); if (AghTab.IsSelected) FirstHealth(); };
        Closing += (_, args) => args.Cancel = writeRunning;
        Closed += (_, _) =>
        {
            closed = true;
            timer.Stop();
            lifetime.Cancel();
            InvalidateAgh("");
            InvalidateProfiles("");
            lifetime.Dispose();
        };
    }

    private async Task Refresh<T>(Action<string> invalidate, Func<CancellationToken, Task<T>> fetch, Action<T> show)
    {
        invalidate("Чтение через SSH…");
        Sections.IsEnabled = false;
        try
        {
            if (!sessionCurrent())
            {
                invalidate("Сеанс SSH недоступен. Переподключитесь для чтения.");
                return;
            }
            var value = await fetch(lifetime.Token);
            if (closed) return;
            if (sessionCurrent()) show(value);
            else invalidate("Сеанс SSH изменился. Обновите снимок.");
        }
        catch (OperationCanceledException)
        {
            if (!closed) invalidate("Запрос отменён или истекло время ожидания.");
        }
        catch (AdGuardAccessException)
        {
            if (!closed) invalidate("Сервис отклонил доступ к отчёту. Для встроенного AdGuard Home выберите вход через панель GL.iNet. Сводка SSH доступна отдельно.");
        }
        catch (Exception)
        {
            if (!closed)
                invalidate("Данные недоступны. Проверьте права сеанса, службу и поддерживаемую версию.");
        }
        finally
        {
            if (!closed) Sections.IsEnabled = true;
        }
    }

    private void RefreshClients()
        => RefreshClients(null);

    private void RefreshClients(string? selectedMac)
    {
        string? selected = selectedMac ?? (Clients.SelectedItem as ClientChoice)?.Mac;
        var choices = observedClients().Select(client => (Client: client, Mac: FamilyProfilesView.CanonicalMac(client.Mac)))
            .Where(item => item.Mac is not null).GroupBy(item => item.Mac, StringComparer.Ordinal).Select(group =>
            {
                var client = group.First().Client;
                bool observed = group.Count() == 1 && ConfirmedClient(client);
                return new ClientChoice(observed ? group.Key : null,
                    $"{client.Name} · {group.Key} · {(observed ? client.Status : "идентичность не подтверждена")}");
            }).ToArray();
        Clients.ItemsSource = choices;
        Clients.SelectedItem = choices.FirstOrDefault(client => selected is not null && client.Mac == selected);
    }

    private async void ReadProfiles(object sender, RoutedEventArgs e) =>
        await Refresh(InvalidateProfiles, readProfiles, view =>
        {
            profiles = view;
            profilesAt = DateTimeOffset.Now;
            ProfilesState.Text = $"Снимок {profilesAt:T} · в настройках {(view.Enabled ? "включено" : "выключено")} · профилей: {view.Groups.Length}";
            Groups.ItemsSource = view.Groups;
            string category = Categories.Text;
            Categories.ItemsSource = view.Categories;
            Categories.Text = category;
            RefreshClients();
        });

    private void InvalidateProfiles(string message)
    {
        profiles = null;
        Groups.ItemsSource = null;
        string category = Categories.Text;
        Categories.ItemsSource = null;
        Categories.Text = category;
        GroupDescription.Text = "";
        ProfilesState.Text = message;
        ProfilePreview.Text = "";
    }

    private void GroupChanged(object sender, RoutedEventArgs e)
    {
        if (GroupDescription is null) return;
        GroupDescription.Text = Groups.SelectedItem is FamilyGroupView group
            ? (group.GroupTarget ? "Цель · группа устройств, состав не подтверждён" : $"Устройства · {string.Join(", ", group.Macs)}") +
              $"\nКатегории · {string.Join(", ", group.Categories)}\n" +
              (group.ScheduleEnabled ? string.Join("\n", group.Schedule.Select(IntervalLabel)) : "Расписание выключено.")
            : "";
    }

    private void AddInterval(object sender, RoutedEventArgs e)
    {
        if (DayChoice.SelectedItem is not Choice<DayOfWeek> day ||
            !TimeOnly.TryParseExact(StartTime.Text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(EndTime.Text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            start == end)
        {
            ProfilePreview.Text = "Укажите день и разные моменты начала и конца в формате ЧЧ:ММ.";
            return;
        }
        if (intervals.Count >= 7 || intervals.Any(entry => entry.Value.Day == day.Value))
        {
            ProfilePreview.Text = "Для каждого дня черновика можно задать один интервал.";
            return;
        }
        var interval = new FamilyDowntime(day.Value, start, end);
        intervals.Add(new(interval, IntervalLabel(interval)));
        Intervals.ItemsSource = intervals.ToArray();
        ProfilePreview.Text = "";
        UpdateWriteActions();
    }

    private static string IntervalLabel(FamilyDowntime interval) =>
        $"{Russian.DateTimeFormat.GetDayName(interval.Day)} · {interval.Start:HH\\:mm}–{interval.End:HH\\:mm}" +
        (interval.End < interval.Start ? " следующего дня" : "");

    private void RemoveInterval(object sender, RoutedEventArgs e)
    {
        if (Intervals.SelectedItem is not Choice<FamilyDowntime> choice) return;
        intervals.Remove(choice);
        Intervals.ItemsSource = intervals.ToArray();
        ProfilePreview.Text = "";
        UpdateWriteActions();
    }

    private void PreviewInputChanged(object sender, RoutedEventArgs e)
    {
        if (ProfilePreview is not null) ProfilePreview.Text = "";
        UpdateWriteActions();
    }

    private void PreviewProfile(object sender, RoutedEventArgs e)
    {
        Expire();
        RefreshClients();
        if (Clients.SelectedItem is not ClientChoice { Mac: string mac })
        {
            ProfilePreview.Text = "Выберите устройство со свежим подтверждением в мониторе.";
            return;
        }
        if (profiles?.Groups.Count(g => g.Macs.Contains(mac, StringComparer.Ordinal)) > 1)
        {
            ProfilePreview.Text = "Один MAC входит в несколько профилей роутера. Уточните привязку.";
            return;
        }
        string name = DraftName.Text.Trim();
        string category = Categories.Text.Trim();
        if (name.Length == 0 || name.Any(char.IsControl) || category.Length > 64 || category.Any(char.IsControl))
        {
            ProfilePreview.Text = "Укажите имя и проверьте название категории.";
            return;
        }
        var plan = new FamilyProfile(category.Length == 0 ? [] : [category], intervals.Select(entry => entry.Value));
        var (restrictions, _) = new FamilyRestrictions().Assign([mac], plan);
        var acl = AclChoice.SelectedIndex switch
        {
            1 => FamilyAclDecision.Allowed,
            2 => FamilyAclDecision.Denied,
            _ => FamilyAclDecision.Unknown
        };
        var result = new List<string> { $"{name} · {mac}",
            "Расчёт по выбранному сценарию ACL и условным местным часам роутера. Изменения остаются в черновике." };
        if (category.Length > 0)
        {
            string source = profiles?.Categories.Contains(category, StringComparer.Ordinal) == true
                ? "" : " · категория отсутствует в подтверждённом каталоге";
            result.Add($"{category} · {Explain(restrictions.Evaluate(mac, acl, category, null))}{source}");
        }
        foreach (var interval in plan.Downtime)
        {
            var sunday = new DateTimeOffset(2026, 1, 4, 0, 0, 0, TimeSpan.Zero);
            var start = sunday.AddDays((int)interval.Day).Add(interval.Start.ToTimeSpan());
            var end = start.Date.Add(interval.End.ToTimeSpan()).AddDays(interval.End < interval.Start ? 1 : 0);
            FamilyAccessDecision At(DateTimeOffset clock) => restrictions.Evaluate(mac, acl, "", clock);
            result.Add($"{IntervalLabel(interval)} · до начала — {Explain(At(start.AddMinutes(-1)))}," +
                $" в начале — {Explain(At(start))}, в конце — {Explain(At(new(end, TimeSpan.Zero)))}");
        }
        if (plan.Downtime.Length > 0)
            result.Add($"Без сверенных часов · {Explain(restrictions.Evaluate(mac, acl, "", null))}.");
        ProfilePreview.Text = string.Join("\n", result);
    }

    private static string Explain(FamilyAccessDecision decision) => decision switch
    {
        FamilyAccessDecision.Allowed => "доступ разрешён в модели",
        FamilyAccessDecision.AclDenied => "запрет ACL",
        FamilyAccessDecision.ContentDenied => "фильтр категории",
        FamilyAccessDecision.ScheduleDenied => "ограничение расписания",
        FamilyAccessDecision.UnknownClock => "часы не подтверждены",
        _ => "результат не определён"
    };

    private async void ReadAgh(object sender, RoutedEventArgs e)
    {
        bool details = AllowRankings.IsChecked == true;
        var fetch = sender == PanelStatistics ? readPanel : readAgh;
        if (fetch is null) { InvalidateAgh("Вход в панель недоступен."); return; }
        await Refresh(InvalidateAgh, token => fetch(this, details, token), view =>
        {
            agh = view;
            aghAt = DateTimeOffset.Now;
            AghState.Text = $"Снимок {aghAt:T} · глобальный отчёт · период хранения {view.RetentionLabel}";
            var periods = new List<Choice<int>> { new(0, "Весь период хранения") };
            string unit = view.Unit == "hours" ? "ч" : "сут.";
            foreach (int count in new[] { 1, 6, 24 }.Where(count => count <= view.Buckets.Length))
                periods.Add(new(count, $"Последние {count} {unit} по интервалам"));
            AghPeriodChoice.ItemsSource = periods;
            AghPeriodChoice.SelectedIndex = 0;
            UpdateAghView();
        });
    }

    private void RankingPermissionChanged(object sender, RoutedEventArgs e)
    {
        if (AghState is not null) InvalidateAgh("Разрешение изменилось. Загрузите новый снимок.");
    }

    private void AghViewChanged(object sender, RoutedEventArgs e)
    {
        if (AghSummary is not null) UpdateAghView();
    }

    private void ClearRankings() =>
        LiveRows.Sync(Rankings, Array.Empty<AghRankingRow>(), row => row.Label);

    private void UpdateAghView()
    {
        if (agh is null || AghPeriodChoice.SelectedItem is not Choice<int> period)
        {
            ClearRankings();
            return;
        }
        string unit = agh.Unit == "hours" ? "час" : "сутки";
        if (period.Value > 0)
        {
            ClearRankings();
            AghSummary.Text = $"Запросы по интервалам · {agh.RecentQueries(period.Value):N0}. Единица интервала — {unit}. " +
                "Рейтинги API относятся ко всему периоду хранения.";
            return;
        }
        AghSummary.Text = $"Запросы · {agh.Total:N0}. Блокировки фильтрацией · {agh.Blocked:N0}. Единица интервала — {unit}.";
        if (AllowRankings.IsChecked != true || AghRankingChoice.SelectedItem is not Choice<FamilyRanking> kind)
        {
            ClearRankings();
            AghSummary.Text += " Детализация выключена.";
            return;
        }
        if (agh.Rankings.TryGetValue(kind.Value, out var rows))
        {
            LiveRows.Sync(Rankings, rows, row => row.Label);
            if (rows.IsEmpty) AghSummary.Text += " В рейтинге нет записей.";
        }
        else ClearRankings();
    }

    private void InvalidateAgh(string message)
    {
        agh = null;
        ClearRankings();
        AghPeriodChoice.ItemsSource = null;
        AghSummary.Text = "";
        AghState.Text = message;
    }

    private void OpenDnsCache(object sender, RoutedEventArgs e)
    {
        if (!cacheAvailable())
        {
            AghState.Text = "Управление кэшем требует действующего сеанса и подтверждения отсутствия активных экспериментов.";
            return;
        }
        Close();
        openCache();
    }

    private void Expire()
    {
        bool disconnected = !sessionCurrent();
        var now = DateTimeOffset.Now;
        if (profiles is not null && (disconnected || now - profilesAt >= SnapshotLifetime))
            InvalidateProfiles("Снимок устарел. Обновите профили.");
        if (healthAt is { } time && (disconnected || now - time >= SnapshotLifetime))
            ClearHealth("Сводка устарела. Обновите состояние по SSH.");
        if (agh is not null && (disconnected || now - aghAt >= SnapshotLifetime))
            InvalidateAgh("Снимок устарел. Загрузите статистику заново.");
        ExpireWriteSnapshots(disconnected);
    }

    internal static void CheckOffline()
    {
        var window = new FamilyWindow("Синтетическое устройство", () => true,
            () => [new("Клиент", "192.0.2.2", "02:00:00:00:00:02", "В сети", "", "", "", null, null, null, null, null, false)],
            _ => Task.FromResult(new FamilyProfilesView(false, [], ["game", "shopping"])),
            (_, _, _) => Task.FromException<FamilyAghView>(new AdGuardAccessException()),
            () => false, () => throw new InvalidOperationException());
        try
        {
            if (window.Sections.Items.Count != 2 || !window.Sections.Items.Contains(window.AghTab))
                throw new InvalidOperationException("Семья WPF: должны быть доступны профили и AdGuard Home.");
            window.Clients.SelectedIndex = 0;
            window.AclChoice.SelectedIndex = 2;
            window.AddInterval(window, new());
            window.PreviewProfile(window, new());
            if (window.Intervals.Items.Count != 1 || !window.ProfilePreview.Text.Contains("запрет ACL", StringComparison.Ordinal))
                throw new InvalidOperationException("Семья: предпросмотр расписания WPF.");
            window.ReadProfiles(window, new());
            if (window.Categories.Items.Count != 2 || window.Groups.Items.Count != 0 ||
                !window.ProfilesState.Text.Contains("профилей: 0", StringComparison.Ordinal))
                throw new InvalidOperationException("Семья: разделение пустого списка профилей и категорий.");
            window.ReadAgh(window, new());
            if (!window.AghState.Text.Contains("отклонил доступ", StringComparison.Ordinal) ||
                window.AghSummary.Text.Length != 0 || window.Rankings.Items.Count != 0)
                throw new InvalidOperationException("Семья: очистка статистики при отказе во входе.");
        }
        finally { window.Close(); }
        CheckPanelOffline();
        CheckWriteOffline();
    }
}
