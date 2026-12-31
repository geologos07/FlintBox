// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FlintBox;

public sealed partial class Router
{
    internal static async Task<StorageSnapshot> ReadStorageCenter(Profile profile, string? password, CancellationToken token) =>
        StorageSnapshot.Parse(await RunNetworkScript(profile, password, "set --\n" + MaintenanceScript("storage-center.sh"), token));

    internal static Task<string> ReadStorageSmart(Profile profile, string? password, StorageVolume volume, CancellationToken token)
    {
        string args = string.Join(" ", new[] { "smart", volume.Disk, volume.Name, volume.Number }.Select(MaintenanceArg));
        return RunNetworkScript(profile, password, "set -- " + args + "\n" + MaintenanceScript("storage-center.sh"), token);
    }
}

public partial class MainWindow
{
    readonly StorageAlerts storageAlerts = new();
    readonly HashSet<string> storageBackupWarnings = new(StringComparer.Ordinal);
    bool storageBackupBaseline, storageReading, storageAction;
    StorageSnapshot? storage;
    bool storageAvailable;
    StorageCenterWindow? storageWindow;

    int storageEpoch;
    void InitStorage()
    {
        StorageCard.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        StorageCard.ToolTip = "Открыть накопители и резервные копии";
        StorageCard.Click += (_, _) => OpenStorage();
        RenderStorageCard();
        if (session is null) return;
        var periodic = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        periodic.Tick += (_, _) => PollStorage(false);
        Loaded += (_, _) => { periodic.Start(); PollStorage(false); };
        Closed += (_, _) => periodic.Stop();
    }

    void RenderStorageCard()
    {
        string title = "USB · ожидание";
        string info = "Накопители и резервирование";
        string color = "Muted";
        int? percent = null;
        if (!storageAvailable)
        {
            if (storage != null) title = "USB · данные устарели";
            else if (profile.PasswordMode && profile.Secret == null) info = "Откройте и нажмите «Обновить» для входа по SSH";
        }
        else if (storage!.Volumes.Count == 0) title = "USB · накопители не обнаружены";
        else
        {
            var volume = storage.Volumes.FirstOrDefault(v => v.Mounts.Count > 0) ?? storage.Volumes[0];
            var mount = volume.Mounts.FirstOrDefault();
            percent = mount?.PercentUsed;
            title = $"USB · {volume.Title}";
            string extra = storage.Volumes.Count > 1 ? $" · томов {storage.Volumes.Count}" : "";
            info = mount is null ? "Не смонтирован" + extra :
                $"{StorageMount.Capacity(mount.UsedKiB)} / {StorageMount.Capacity(mount.TotalKiB)}" +
                (mount.PercentUsed is int usage ? $" · {usage} %" : "") +
                (volume.Mounts.Count > 1 ? " · несколько точек монтирования" :
                    mount.Mode == "ro" ? " · только чтение" : mount.Mode == "rw" ? " · чтение и запись" : " · режим неизвестен") + extra;
            color = mount == null || volume.Mounts.Count > 1 || mount.Mode != "rw" || mount.PercentUsed >= 90 ||
                storageBackupWarnings.Count > 0 ? "Warning" : "Accent";
        }
        var line = new DockPanel();
        var status = storageBackupWarnings.Count > 0
            ? $"Копии · предупреждений {storageBackupWarnings.Count}" : "Подробнее  →";
        var summary = new TextBlock { Text = status, ToolTip = "Открыть накопители и резервирование",
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12,0,0,0) };
        DockPanel.SetDock(summary, Dock.Right);
        line.Children.Add(summary);
        if (percent is int used)
        {
            var bar = new ProgressBar { Width = 90, Height = 6, Minimum = 0, Maximum = 100, Value = used,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10,0,2,0), ToolTip = $"Заполнено {used} %" };
            bar.SetResourceReference(ProgressBar.ForegroundProperty, "Flint." + color);
            bar.SetResourceReference(ProgressBar.BackgroundProperty, "Flint.Border");
            DockPanel.SetDock(bar,Dock.Right);
            line.Children.Add(bar);
        }
        var details = new StackPanel();
        var label = new TextBlock { Text = title, ToolTip = title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        if (TryFindResource("Flint." + color) is System.Windows.Media.Brush brush) label.Foreground = brush;
        details.Children.Add(label);
        details.Children.Add(new TextBlock { Text = info, ToolTip = info, Foreground = Muted, TextTrimming = TextTrimming.CharacterEllipsis });
        line.Children.Add(details);
        StorageCard.Content = line;
    }

    bool StorageReadAllowed => session != null && !failed && !paused && !reconnect && !deviceOperation && !lifetime.IsCancellationRequested;

    void InvalidateStorage(string reason)
    {
        storageEpoch++;
        storageAvailable = false;
        RenderStorageCard();
        if (storageWindow is { } window) RefreshStorageView(window, reason);
    }
    bool StorageCredential(bool interactive, out string? credential)
    {
        credential = null;
        if (!StorageReadAllowed) return false;
        if (interactive) return GetOperationPassword(out credential);
        if (!profile.PasswordMode) return true;
        if (profile.Secret is null) return false;
        credential = profile.ReadPassword();
        return true;
    }

    async void PollStorage(bool interactive)
    {
        if (storageReading || storageAction) return;
        if (!StorageReadAllowed)
        {
            if (paused) InvalidateStorage("Опрос приостановлен.");
            else if (failed || reconnect || session == null) InvalidateStorage("Связь с Flint не подтверждена.");
            return;
        }
        try
        {
            if (!StorageCredential(interactive, out var credential))
            {
                if (storageWindow is { } noPassword) noPassword.Status = "Нажмите «Обновить», чтобы прочитать USB по SSH.";
                return;
            }
            storageReading = true;
            storageWindow?.SetBusy(true);
            var owner = session;
            int epoch = storageEpoch;
            var next = await Router.ReadStorageCenter(profile, credential, lifetime.Token);
            if (!StorageReadAllowed || epoch != storageEpoch || owner != session) return;
            foreach (var notice in storageAlerts.Update(next)) NotifyLocal(notice);
            storage = next;
            storageAvailable = true;
            var notes = BuildStorageBackups();
            var warnings = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in notes)
            {
                if (row.IsStale(DateTimeOffset.Now))
                    warnings.Add($"Резервная копия старше 8 суток · {row.Object} · {row.Source}");
            }
            if (storageBackupBaseline)
                foreach (var warning in warnings.Except(storageBackupWarnings)) NotifyLocal(warning);
            storageBackupBaseline = true;
            storageBackupWarnings.Clear();
            storageBackupWarnings.UnionWith(warnings);
            RenderStorageCard();
            if (storageWindow is { } window) RefreshStorageView(window, $"Снимок Flint · {DateTime.Now:HH:mm:ss}", notes);
        }
        catch (Exception ex) when (StorageReadError(ex))
        {
            InvalidateStorage("Не удалось обновить USB. Видимые сведения относятся к предыдущему снимку.");
        }
        finally { storageReading = false; storageWindow?.SetBusy(false); }
    }

    static bool StorageReadError(Exception error) => error is IOException or InvalidDataException or
        FormatException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException or CryptographicException;

    void OpenStorage()
    {
        if (storageWindow is not null) { storageWindow.Activate(); return; }
        var window = new StorageCenterWindow(PollStorage, () => ShowAdministration(true), OpenStorageBackups, InspectStorageSmart) { Owner = this };
        storageWindow = window;
        RefreshStorageView(window, storageAvailable ? "Последний подтверждённый снимок" : "Ожидание снимка Flint");
        window.Loaded += (_, _) => PollStorage(false);
        window.Closed += (_, _) => storageWindow = null;
        window.Show();
    }

    void RefreshStorageView(StorageCenterWindow window, string state, IReadOnlyList<StorageBackup>? rows = null)
    {
        window.Present(storage, rows ?? BuildStorageBackups(), storageAvailable && StorageReadAllowed);
        window.Status = state;
    }

    void OpenStorageBackups()
    {
        if (!StorageReadAllowed || storageWindow is not { } window) return;
        var dialog = new AdminWindow(profile, GetOperationPassword, () => !failed && !deviceOperation,
            () => !Observation && !failed && !deviceOperation) { Owner = window };
        dialog.SelectBackups();
        dialog.ShowDialog();
        RefreshStorageView(window, "Обновлены сведения о локальных резервных копиях.");
    }

    async void InspectStorageSmart()
    {
        if (storageWindow?.Selected is not StorageVolume selected) return;
        await RunStorageAction("Читаем SMART выбранного накопителя…", async (secret, window) =>
        {
            string result = await Router.ReadStorageSmart(profile, secret, selected, lifetime.Token);
            window.Status = result switch
            {
                "FBX_SMART_OK" => "SMART · накопитель сообщил, что проверка состояния пройдена.",
                "FBX_SMART_WARN" => "SMART · накопитель сообщил о проблеме.",
                _ => "SMART не подтверждён. Возможны отсутствие smartctl, режим ожидания или ограничения USB-контроллера."
            };
        });
    }

    async Task RunStorageAction(string running, Func<string?,StorageCenterWindow,Task> action)
    {
        if (storageReading || storageAction || storageWindow is not { IsBusy: false } window) return;
        storageAction = true;
        try
        {
            if (!StorageCredential(true, out var secret)) return;
            if (!StorageReadAllowed || window.IsBusy) return;
            window.SetBusy(true);
            window.Status = running;
            await action(secret, window);
        }
        catch (Exception ex) when (StorageReadError(ex))
        {
            InvalidateStorage("Операция не подтверждена. Проверьте права, состояние Flint и повторно прочитайте снимок.");
        }
        finally { storageAction = false; window.SetBusy(false); }
    }

    static IReadOnlyList<StorageBackup> BuildStorageBackups()
    {
        const string root = @"D:\FlintBox\Public\Backups";
        const string missing = "Нет подтверждённых сведений";
        var rows = new List<StorageBackup>();
        foreach (var (category, folder) in new[] { ("Flint", "Flint"), ("MikroTik", "MikroTik") })
        {
            var set = LatestLocalFile(Path.Combine(root, "RouterBackups", folder), "verified.ok", true);
            rows.Add(new(category, "ПК · недельное", set?.Directory?.Name, Time(set), null,
                set == null ? missing : "Найдена отметка внешней проверки"));
        }
        var flint = LatestLocalFile(Path.Combine(root, "Router"), "*.fbxa");
        rows.Add(new("Конфигурация Flint", "ПК · FlintBox", flint?.Name, Time(flint), flint?.Length,
            flint == null ? missing : "Архив найден · профиль проверяет окно копий"));
        return rows.Select(row => row.IsStale(DateTimeOffset.Now) ? row with { Evidence = row.Evidence + " · старше 8 суток" } : row).ToArray();
    }

    static DateTimeOffset? Time(FileInfo? file) => file is null ? null : new DateTimeOffset(file.LastWriteTimeUtc);

    static FileInfo? LocalFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length <= 0 || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static FileInfo? LatestLocalFile(string path, string pattern, bool datedDirectories = false)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            IEnumerable<string> names = datedDirectories
                ? Directory.EnumerateDirectories(path, "*", options).Take(2048)
                    .Where(dir => Regex.IsMatch(Path.GetFileName(dir), @"\A\d{8}-\d{6}\z")).Select(dir => Path.Combine(dir, pattern))
                : Directory.EnumerateFiles(path, pattern, options).Take(2048);
            return names.Select(LocalFile).OfType<FileInfo>().MaxBy(file => file.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    void CheckStorageOffline()
    {
        const string header = "FBX_STORAGE\t1\t17c3f6b2-4c45-4f90-b2d0-899aa15ace00\t";
        const string volume = "D\tsda1\tsda\t8:1\tVendor\tUSB\tAB1\t9876-1234\tEXAMPLE-USB\tvfat\t2048\t45000\n";
        const string mount = "M\t8:1\t15\t/tmp/mountd/sda1\tvfat\trw\t1000 500 500\n";
        const string alias = "M\t8:1\t16\t/mnt/drive\tvfat\tro\t1000 500 500\n";
        const string warn = "J\t[ 101.100] sda I/O error\n";
        const string end = "FBX_STORAGE_END";
        var first = StorageSnapshot.Parse(header + "100.00\n" + volume + mount + end);
        var second = StorageSnapshot.Parse(header + "102.00\n" + volume + mount + alias + warn + end);
        storage = first;
        storageAvailable = true;
        RenderStorageCard();
        var view = (FrameworkElement)Content;
        view.Measure(new Size(1000,690));
        view.Arrange(new Rect(0,0,1000,690));
        view.UpdateLayout();
        if (StorageCard.ActualWidth <= 0 || Summary.ActualHeight <= 0 || Chart.ActualHeight <= 0 ||
            ((DockPanel)StorageCard.Content).Children.OfType<ProgressBar>().Single().Value != 50)
            throw new InvalidDataException("Проверка обзора USB.");
        storage = null;
        storageAvailable = false;
        RenderStorageCard();
        var alerts = new StorageAlerts();
        if (first.Volumes.Single().Mounts.Single().PercentUsed != 50 || first.Volumes[0].Temperature != 45 ||
            second.Volumes[0].Mounts.Count != 2 ||
            alerts.Update(first).Count != 0 || alerts.Update(second).Count != 3 || alerts.Update(second).Count != 0)
            throw new InvalidDataException("Проверка USB и предупреждений не пройдена.");
        StorageCenterWindow.CheckOffline(first, second);
        var missing = StorageSnapshot.Parse(header + "105.00\nJ\t-\n" + end);
        if (alerts.Update(missing).Count != 1 || missing.KernelAvailable ||
            alerts.Update(missing).Count != 0)
            throw new InvalidDataException("Проверка извлечения USB не пройдена.");
        try { StorageSnapshot.Parse(header + "103.00\n" + volume); throw new InvalidOperationException("Принят неполный снимок USB."); }
        catch (InvalidDataException) { }
        var window = new StorageCenterWindow(_ => { }, () => { }, () => { }, () => { });
        window.Present(second, [], true);
        if (window.Selected?.Name != "sda1" || !StorageCenterWindow.Describe(second.Volumes[0]).Contains("45", StringComparison.Ordinal))
            throw new InvalidDataException("Проверка окна USB не пройдена.");
        window.Close();
    }
}
