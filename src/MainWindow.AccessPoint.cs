// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace FlintBox;

public partial class MainWindow
{
    readonly DispatcherTimer apTimer = new();
    AccessPointProfile? point;
    CancellationTokenSource? apRequest;
    IReadOnlyList<Client>? stations;
    IReadOnlyList<Client> merged = [];
    string? sessionPassword;
    bool apBlocked;
    bool apChecking;
    bool apApplying;
    internal Profile? PersistedProfile { get; set; }

    void InitPoint()
    {
        point = profile.AccessPoint;
        OptionalPoint.IsExpanded = point != null;
        if (point is { } saved)
        {
            var p = saved.Connection;
            ApIp.Text = p.Address;
            ApPort.Text = p.Port.ToString();
            ApLogin.Text = p.Login;
            ApKey.Text = p.Key;
            ApAlias.Text = saved.HostKeyAlias;
            if (p.PasswordMode) ApByPassword.IsChecked = true;
            else ApByKey.IsChecked = true;
            ApRemember.IsChecked = p.Secret != null;
            if (p.PasswordMode)
                ApFeedback.Text = p.Secret == null ? "Введите пароль точки для этого сеанса." : "Пароль сохранён. Оставьте поле пустым для повторного входа.";
        }
        if (point == null) PointState.Visibility = Visibility.Collapsed;
        apTimer.Interval = TimeSpan.FromSeconds(profile.Seconds);
        apTimer.Tick += async (_, _) => await PollPoint();
        Loaded += async (_, _) => await PollPoint();
        Closed += (_, _) => { apTimer.Stop(); apRequest?.Cancel(); sessionPassword = null; ApPassword.Clear(); };
    }

    void ApMode(object sender, RoutedEventArgs e)
    {
        if (ApKeyPanel == null || ApPasswordPanel == null) return;
        ApKeyPanel.Visibility = ShowIf(ApByKey.IsChecked == true);
        ApPasswordPanel.Visibility = ShowIf(ApByPassword.IsChecked == true);
        ApPassword?.Clear();
    }

    void ApEndpointChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ApPassword?.Clear();
        if (ApRemember != null) ApRemember.IsChecked = false;
        if (ApFingerprint != null) ApFingerprint.Text = "";
    }

    void BrowseAp(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Закрытый ключ MikroTik" };
        if (dialog.ShowDialog(this) == true) ApKey.Text = dialog.FileName;
    }

    (Profile Target, string Alias) ApInspectionTarget()
    {
        if (!int.TryParse(ApPort.Text, out int port) || port is < 1 or > 65535)
            throw new IOException("Введите порт SSH от 1 до 65535.");
        var address = ApIp.Text.Trim();
        if (!Profile.Valid(address)) throw new IOException("Введите корректный IPv4-адрес MikroTik.");
        if (address == profile.Address && port == profile.Port)
            throw new IOException("Укажите отдельный адрес точки MikroTik.");
        var alias = ApAlias.Text.Trim();
        if (alias.Length != 0 && !SshTrust.ValidAlias(alias))
            throw new IOException("Проверьте псевдоним HostKeyAlias.");
        var target = new Profile(address, "", profile.Seconds, ApLogin.Text.Trim(), port, true, "MikroTik AP");
        if (point is { Connection: var old } && old.Address == address && old.Port == port && point.HostKeyAlias == alias)
            target = target with { PinnedHostKey = old.PinnedHostKey, SessionHostKey = old.SessionHostKey, VerifiedHostKey = old.VerifiedHostKey };
        return (target, alias);
    }

    async void CheckApSsh(object sender, RoutedEventArgs e)
    {
        if (apChecking || apApplying || lifetime.IsCancellationRequested) return;
        apChecking = true;
        ApForm.IsEnabled = false;
        ApFingerprint.Text = "Проверяем ключ SSH без входа…";
        try
        {
            var (target, alias) = ApInspectionTarget();
            var inspection = await SshTrust.InspectAsync(target, alias, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            ApFingerprint.Text = HostTrustDialog.Describe(inspection);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ApFingerprint.Text = ex is IOException ? ex.Message : "Не удалось проверить ключ SSH точки."; }
        finally { apChecking = false; ApForm.IsEnabled = true; }
    }

    async void ApplyAp(object sender, RoutedEventArgs e)
    {
        if (apChecking || apApplying || lifetime.IsCancellationRequested) return;
        apApplying = true;
        ApForm.IsEnabled = false;
        apTimer.Stop();
        apRequest?.Cancel();
        apRequest = null;
        ApFingerprint.Text = "";
        ApFeedback.Text = "Проверяем ключ SSH точки…";
        try
        {
            var (target, alias) = ApInspectionTarget();
            var p = target with { Key = ApKey.Text.Trim(), PasswordMode = ApByPassword.IsChecked == true };
            p.ValidateAccessPoint();
            var inspection = await SshTrust.InspectAsync(p, alias, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            ApFingerprint.Text = HostTrustDialog.Describe(inspection);
            if (!HostTrustDialog.Authorize(this, inspection, p, out p))
            {
                ApFeedback.Text = "Подключение точки отменено.";
                return;
            }
            lifetime.Token.ThrowIfCancellationRequested();

            bool persist = p.SessionHostKey == null && CanStorePoint;
            string? password = null;
            if (p.PasswordMode)
            {
                password = ApPassword.Password;
                if (password.Length == 0 && point is { Connection: var old } && old.PasswordMode &&
                    old.Address == p.Address && old.Port == p.Port && old.Login == p.Login && point.HostKeyAlias == alias)
                    password = sessionPassword ?? (old.Secret == null ? null : old.ReadPassword());
                if (string.IsNullOrEmpty(password)) throw new IOException("Введите пароль MikroTik.");
                if (persist && ApRemember.IsChecked == true) p = p.WithPassword(password);
            }
            else if (!File.Exists(p.Key)) throw new IOException("Ключ MikroTik не найден.");
            var next = new AccessPointProfile(p, alias);
            ApFeedback.Text = "Входим по SSH и читаем таблицу регистраций…";
            var rows = await DeviceOperations.ReadAccessPoint(next, password, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            if (persist) next = next with { Connection = p.AfterSuccessfulLogin() };
            SavePoint(next, p.Secret == null ? password : null, rows, persist);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ApFeedback.Text = ex is IOException or FormatException ? ex.Message : "Не удалось подключить точку MikroTik.";
        }
        finally
        {
            apApplying = false;
            ApForm.IsEnabled = true;
            if (point != null && !paused && !lifetime.IsCancellationRequested && apRequest == null) apTimer.Start();
        }
    }

    void RemoveAp(object sender, RoutedEventArgs e)
    {
        if (apChecking || apApplying) return;
        try
        {
            SavePoint(null, null, null, persist: CanStorePoint);
            ApFingerprint.Text = "";
        }
        catch { ApFeedback.Text = "Не удалось удалить профиль точки."; }
    }

    bool CanStorePoint => profile.SessionHostKey == null || PersistedProfile != null;

    void SavePoint(AccessPointProfile? next, string? password, IReadOnlyList<Client>? rows, bool persist)
    {
        var stored = PersistedProfile ?? profile.ForStorage();
        if (persist)
        {
            var store = Profiles.Load();
            int i = store.Items.FindIndex(p => p.ForStorage() == stored);
            if (i < 0) throw new IOException("Профиль Flint изменился или не сохранён. Откройте сохранённый профиль.");
            stored = (stored with { AccessPoint = next }).ForStorage();
            store.Items[i] = stored;
            store.Save();
        }
        if (persist) PersistedProfile = stored;
        apBlocked = false;
        profile = profile with { AccessPoint = next };
        if (session != null) DeviceOperations.Remember(profile, data?.Capabilities ?? DeviceCapabilities.Unknown);
        apTimer.Stop();
        apRequest?.Cancel();
        apRequest = null;
        point = next;
        sessionPassword = password;
        ApPassword.Clear();
        stations = rows;
        PointState.Visibility = ShowIf(next != null);
        if (rows != null) ReportApRows(rows.Count);
        else PointState.Text = "";
        ApPollFeedback.Text = "";
        ApFeedback.Text = next == null ? "Профиль точки удалён."
            : persist ? "Точка подключена, профиль сохранён."
            : !CanStorePoint ? "Точка подключена только на этот сеанс. Для сохранения нужен профиль Flint."
            : "Точка подключена. Доверие действует до закрытия сеанса.";
        RenderClients();
    }

    void ReportApRows(int count)
    {
        PointState.Text = $"MikroTik AP · {count} клиент(ов) · {DateTime.Now:HH:mm:ss}";
        PointState.Foreground = Aqua;
    }

    async Task PollPoint()
    {
        if (apBlocked || point is not { } current || apRequest != null || apApplying || lifetime.IsCancellationRequested) return;
        apTimer.Stop();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        apRequest = request;
        var p = current.Connection;
        try
        {
            if (stations == null) PointState.Text = "MikroTik AP · запрос…";
            if (p.PasswordMode && sessionPassword == null && p.Secret == null)
            {
                PointState.Text = "MikroTik AP · введите пароль в «Подключении»";
                PointState.Foreground = Gold;
                ApPollFeedback.Text = "Введите пароль точки и нажмите «Сохранить и подключить».";
                return;
            }
            current = await SshTrust.PreparePointAsync(current, request.Token);
            request.Token.ThrowIfCancellationRequested();
            p = current.Connection;
            point = current;
            var password = p.PasswordMode ? sessionPassword ?? p.ReadPassword() : null;
            var rows = await DeviceOperations.ReadAccessPoint(current, password, request.Token);
            if (request.IsCancellationRequested) return;
            stations = rows;
            ReportApRows(rows.Count);
            ApPollFeedback.Text = "";
        }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            apBlocked = ex is SshLoginRejected;
            stations = null;
            PointState.Text = "MikroTik AP · нет данных · см. «Подключение»";
            PointState.Foreground = Gold;
            ApPollFeedback.Text = ex is IOException or FormatException ? ex.Message : "Не удалось получить таблицу регистраций.";
        }
        finally
        {
            if (apRequest == request)
            {
                apRequest = null;
                if (!apBlocked && !paused && !lifetime.IsCancellationRequested) apTimer.Start();
            }
        }
        RenderClients();
    }

    static bool Registered(Client c) => c.AccessPoint is "Flint 2" or "MikroTik AP";

    void RenderClients()
    {
        merged = Telemetry.Merge(failed ? null : data, stations, point != null)
            .OrderByDescending(Registered).ToArray();
        ObserveTopology();
        ObserveClients(); RefreshSummary();
        Empty.Text = failed ? "Нет актуальных данных" : "Устройств пока нет";
        Empty.Visibility = ShowIf(merged.Count == 0);
        WifiCount.Text = $"{merged.Count(Registered)} подтверждено";
        FillRows();
    }

    readonly System.Windows.Controls.TextBlock WifiCount = new() { FontWeight = FontWeights.SemiBold };
}

