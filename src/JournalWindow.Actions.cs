// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FlintBox;

internal sealed partial class JournalWindow
{
    private void Start()
    {
        if (timer.IsEnabled || closed) return;
        timer.Start();
        if (offline)
        {
            var sanitizer = new JournalSanitizer(null);
            systemRows = new[]
            {
                "Fri Dec 18 08:15:19 2026 daemon.notice netifd: Interface 'wan' is now up",
                "Fri Dec 18 08:15:20 2026 daemon.info dnsmasq-dhcp[4123]: DHCPACK(br-lan) 192.0.2.7",
                "Fri Dec 18 08:15:25 2026 daemon.warn netifd: Проверка канала заняла больше времени",
                "Fri Dec 18 08:15:30 2026 daemon.err dnsmasq: Диагностическая запись"
            }.Select(line => JournalParser.Parse(line, sanitizer, kernel: false)).ToArray();
            systemStatus = "Автономный просмотр · демонстрационные записи.";
        }
        else
        {
            StartStream();
        }
        Update();
    }

    private async void StartStream()
    {
        if (collecting || closed) return;
        if (!GetCredential())
        {
            systemStatus = "Вход отменён.";
            return;
        }
        collecting = true;
        systemStatus = null;
        var token = lifetime.Token;
        string? secret = credential;
        var operations = DeviceOperations.For(profile);
        try { await Task.Run(() => feed.Follow(operations, secret, token), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!closed)
            {
                Update();
                hasCredential = false;
                credential = null;
            }
            collecting = false;
        }
    }

    private bool GetCredential()
    {
        if (hasCredential) return true;
        credential = profile.PasswordMode ? password() : null;
        hasCredential = !profile.PasswordMode || credential is not null;
        return hasCredential;
    }

    private async void LoadKernel()
    {
        if (loadingKernel || closed) return;
        if (!offline && !GetCredential())
        {
            kernelStatus = "Вход отменён.";
            Update();
            return;
        }
        if (!offline && !collecting) StartStream();
        var token = lifetime.Token;
        string? secret = credential;
        actionStatus = null;
        try
        {
            loadingKernel = true;
            kernelStatus = "Читаем dmesg…";
            Update();
            var operations = DeviceOperations.For(profile);
            kernelRows = await Task.Run(async () =>
            {
                IReadOnlyList<string> raw = offline
                    ? ["<6>[    1.480000] usb 1-1: new high-speed USB device", "<4>[   42.025000] kernel: диагностическая запись"]
                    : await operations.ReadKernelJournal(secret, token);
                var sanitizer = new JournalSanitizer(secret);
                return raw.Select(line => JournalParser.Parse(line, sanitizer, kernel: true)).ToArray();
            }, token);
            kernelStatus = offline ? "Автономный просмотр · демонстрационный снимок ядра."
                : kernelRows.Length == 0 ? "dmesg вернул пустой журнал."
                : $"Снимок ядра получен в {DateTime.Now:HH:mm:ss}. Время записей указано от загрузки.";
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            if (token.IsCancellationRequested) return;
            string message = ex is IOException
                ? new JournalSanitizer(secret).Clean(ex.Message) : "Источник не ответил.";
            kernelStatus = "Журнал ядра недоступен. " + message;
            kernelRows = [JournalEntry.Note("dmesg", kernelStatus)];
        }
        finally
        {
            loadingKernel = false;
            dirty = true;
            if (!closed) Update();
        }
    }

    private void FilterChanged() => dirty = true;

    private void Update(bool resuming = false)
    {
        if (closed) return;
        if (!offline)
        {
            var snapshot = feed.Read(version);
            if (snapshot.Rows is not null)
            {
                version = snapshot.Version;
                evicted = snapshot.Evicted;
                systemRows = snapshot.Rows;
                if (!KernelMode && pausedSystem is null) dirty = true;
            }
            if (collecting) systemStatus = snapshot.Status;
        }
        string sourceStatus = KernelMode ? kernelStatus : systemStatus ?? "Подключаемся к журналу…";
        string suffix = pause.IsChecked == true ? " · просмотр приостановлен" : "";
        status.Text = sourceStatus + suffix + (actionStatus is null ? "" : " " + actionStatus);
        refresh.Content = KernelMode ? "Обновить снимок" : "Подключить";
        refresh.Visibility = KernelMode || (!offline && !collecting) ? Visibility.Visible : Visibility.Collapsed;
        refresh.IsEnabled = !loadingKernel;
        if (!dirty) return;
        dirty = false;
        var rows = KernelMode ? pausedKernel ?? kernelRows : pausedSystem ?? systemRows;
        string filterService = service.Text.Trim();
        var filterLevel = (level.SelectedItem as ComboBoxItem)?.Tag as JournalLevel?;
        string filterQuery = query.Text.Trim();
        var next = rows.Where(row => row.Matches(filterQuery, filterLevel, filterService)).ToArray();

        bool following = follow.IsChecked == true && pause.IsChecked != true;
        var scroll = following ? null : Descendant<ScrollViewer>(grid);
        int? topIndex = scroll is null
            ? null
            : Math.Clamp((int)scroll.VerticalOffset, 0, Math.Max(0, visible.Items.Count - 1));
        var update = visible.Apply(next, topIndex);
        if (following && (update.Changed || resuming)) ScrollToEnd();
        if (update.ScrollIndex is int index) scroll?.ScrollToVerticalOffset(index);
        detail.Text = grid.SelectedItem is JournalEntry item ? item.Message : "Выберите запись, чтобы прочитать сообщение целиком.";
        copy.IsEnabled = grid.SelectedItems.Count > 0;
        export.IsEnabled = visible.Items.Count > 0 && !exporting;
        long displayedEvicted = pausedSystem is null ? evicted : pausedEvicted;
        count.Text = $"{visible.Items.Count:N0} из {rows.Length:N0}" +
            (!KernelMode && displayedEvicted > 0 ? $" · вытеснено {displayedEvicted:N0}" : "");
    }

    private void ScrollToEnd(bool whilePaused = false)
    {
        if (visible.Items.Count == 0) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!closed && visible.Items.Count > 0 && follow.IsChecked == true &&
                (whilePaused || pause.IsChecked != true))
                grid.ScrollIntoView(visible.Items[^1]);
        }, DispatcherPriority.Loaded);
    }

    private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T result) return result;
            if (Descendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void Copy()
    {
        var selection = new HashSet<JournalEntry>(grid.SelectedItems.Cast<JournalEntry>(), ReferenceEqualityComparer.Instance);
        if (selection.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, visible.Items.Where(selection.Contains).Select(row => row.AsText())));
            actionStatus = $"Скопировано записей: {selection.Count:N0}.";
        }
        catch (ExternalException)
        {
            actionStatus = "Буфер обмена занят. Повторите копирование.";
        }
        Update();
    }

    private async void Export()
    {
        if (visible.Items.Count == 0 || exporting) return;
        var snapshot = visible.Items.ToArray();
        var token = lifetime.Token;
        exporting = true;
        export.IsEnabled = false;
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "Экспорт видимых записей журнала",
                FileName = "FlintBox-journal-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
                InitialDirectory = LocalData.Root, Filter = "Текстовый журнал (*.txt)|*.txt",
                DefaultExt = ".txt", AddExtension = true
            };
            if (dialog.ShowDialog(this) != true) return;
            string path = dialog.FileName;
            await Task.Run(() => ExportRows(path, snapshot, token), token);
            actionStatus = $"Экспортировано записей: {snapshot.Length:N0}.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            actionStatus = "Не удалось экспортировать журнал. " + ex.Message;
        }
        finally
        {
            exporting = false;
            if (!closed)
            {
                export.IsEnabled = visible.Items.Count > 0;
                Update();
            }
        }
    }

    private static void ExportRows(string path, IReadOnlyList<JournalEntry> rows, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 4 || path[3..].Contains(':'))
            throw new IOException("Выберите обычный файл на локальном диске.");
        path = AdminBackup.SafeDestination(path);
        if (new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Для экспорта требуется локальный диск.");

        string staging = Path.Combine(Path.GetDirectoryName(path)!, $".FlintBox-journal-{Guid.NewGuid():N}.part");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file, new UTF8Encoding(true)))
            {
                writer.WriteLine("Время\tУровень\tИсточник\tСлужба\tСообщение");
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    writer.WriteLine(row.AsText());
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(staging, AdminBackup.SafeDestination(path), overwrite: true);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }
}
