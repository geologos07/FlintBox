// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace FlintBox;

public partial class MainWindow
{
    void OpenAdmin(object sender, RoutedEventArgs e) => ShowAdministration(false);
    void OpenAdminTemporary(object sender, RoutedEventArgs e) => ShowAdministration(true);

    void ShowAdministration(bool files)
    {
        if (session is null || deviceOperation) return;
        var dialog = new AdminWindow(profile, GetOperationPassword,
            () => !failed && !deviceOperation,
            () => !Observation && !failed && !deviceOperation,
            files) { Owner = this };
        dialog.ShowDialog();
    }
}

internal sealed class AdminWindow : Window
{
    internal delegate bool ReadPassword(out string? password);
    readonly Profile profile;
    readonly DeviceOperations operations;
    readonly ReadPassword password;
    readonly Func<bool> mayChange;
    readonly Func<bool> mayMaintain;
    static readonly Thickness PageMargin = new(14);
    readonly TextBlock status = Label("");
    readonly CheckBox editing = new() { Content = "Разрешить системные изменения", Margin = new Thickness(5) };
    readonly Button cancel = new() { Content = "Отменить операцию", Margin = new Thickness(5), IsEnabled = false };
    readonly TabControl tabs = new() { Margin = new Thickness(0, 7, 0, 7) };
    readonly TextBox currentPath = Input("/tmp");
    readonly TextBox query = Input("");
    readonly ListBox listing = new() { DisplayMemberPath = "Path", MinHeight = 155 };
    readonly ListBox transfers = new() { MinHeight = 62 };
    readonly Image preview = new() { MaxHeight = 160, Stretch = Stretch.Uniform };
    readonly Queue<AdminTransfer> queue = new();
    readonly ListBox backupFiles = new() { SelectionMode = SelectionMode.Extended, MinHeight = 160 };
    readonly TextBlock backupPathLabel = Label("");
    readonly TextBlock versionLabel = Label("");
    readonly ComboBox stage = new() { ItemsSource = new[] { "Stable", "Testing", "Beta", "Snapshot" }, SelectedIndex = 0, MinWidth = 100 };
    readonly ComboBox images = new() { MinWidth = 460, Margin = new Thickness(3) };
    readonly TextBlock firmwareState = Label("");
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? active;
    string? backupPath;
    AdminDevice? device;
    IReadOnlyList<AdminFirmwareImage> catalog = [];
    AdminFirmwareImage? selectedImage;
    string? verifiedImage;
    string? firmwareReport;

    sealed record AdminTransfer(string Remote, string Local, bool Upload);
    sealed record AdminBackupRow(string Name, string Group)
    {
        public override string ToString() => $"{Group}   ·   {Name}";
    }

    internal void SelectBackups() => tabs.SelectedIndex = 2;

    internal AdminWindow(Profile profile, ReadPassword password, Func<bool> mayChange, Func<bool> mayMaintain,
        bool files = false)
    {
        this.profile = profile;
        operations = DeviceOperations.For(profile);
        this.password = password;
        this.mayChange = mayChange;
        this.mayMaintain = mayMaintain;
        Title = "Системное администрирование · " + profile.Name;
        Width = 980;
        Height = 680;
        MinWidth = 720;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        editing.ToolTip = "Операции записи требуют отдельного подтверждения и доступны после завершения работ по обслуживанию.";
        editing.IsEnabled = mayChange();
        cancel.Click += (_, _) => active?.Cancel();

        var shell = new DockPanel();
        var header = new StackPanel { Margin = new Thickness(12, 8, 12, 0) };
        header.Children.Add(Label(profile.Name + "   " + profile.Address));
        var controls = new WrapPanel();
        controls.Children.Add(editing);
        controls.Children.Add(cancel);
        header.Children.Add(controls);
        DockPanel.SetDock(header, Dock.Top);
        shell.Children.Add(header);
        status.Margin = new Thickness(12, 5, 12, 10);
        DockPanel.SetDock(status, Dock.Bottom);
        shell.Children.Add(status);
        shell.Children.Add(tabs);
        Content = shell;

        tabs.Items.Add(Tab("SSH-терминал", ConsolePage()));
        tabs.Items.Add(Tab("Файлы и NAS", FilesPage()));
        tabs.Items.Add(Tab("Резервные копии", BackupPage()));
        tabs.Items.Add(Tab("Прошивка", FirmwarePage()));
        tabs.SelectedIndex = files ? 1 : 0;
        Closed += (_, _) => lifetime.Cancel();
    }

    static TextBlock Label(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, Margin = new Thickness(4)
    };

    static TextBox Input(string text) => new()
    {
        Text = text, Margin = new Thickness(4), Padding = new Thickness(5)
    };

    static TabItem Tab(string heading, UIElement body) => new()
    {
        Header = heading, Content = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        }
    };

    static Button ActionButton(string caption, Action handler)
    {
        var button = new Button { Content = caption, Margin = new Thickness(4), Padding = new Thickness(9, 5, 9, 5) };
        button.Click += (_, _) => handler();
        return button;
    }

    static WrapPanel Buttons(params Button[] buttons)
    {
        var panel = new WrapPanel();
        foreach (var button in buttons) panel.Children.Add(button);
        return panel;
    }

    bool ConfirmChange(string action, bool serviceImpact = true)
    {
        bool available = mayChange();
        editing.IsEnabled = available;
        if (editing.IsChecked != true || !available || (serviceImpact && !mayMaintain()))
        {
            status.Text = "Операция требует разрешения изменений. Проверьте подключение и завершение работ по обслуживанию.";
            return false;
        }
        return MessageBox.Show(this, profile.Name + "   " + profile.Address + "\n\n" + action,
            "Подтвердите изменение", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    async void Run(string waiting, Func<CancellationToken, Task> action)
    {
        if (active is not null || lifetime.IsCancellationRequested) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        active = operation;
        tabs.IsEnabled = false;
        cancel.IsEnabled = true;
        status.Text = waiting;
        try { await action(operation.Token); }
        catch (OperationCanceledException) { status.Text = "Операция прервана. Проверьте состояние перед повтором."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or FormatException or System.Net.Http.HttpRequestException or
            System.Text.Json.JsonException or CryptographicException or System.ComponentModel.Win32Exception)
        {
            status.Text = ex.Message;
        }
        finally
        {
            active = null;
            editing.IsEnabled = mayChange();
            if (!editing.IsEnabled) editing.IsChecked = false;
            cancel.IsEnabled = false;
            tabs.IsEnabled = true;
        }
    }

    StackPanel ConsolePage()
    {
        var panel = new StackPanel { Margin = PageMargin };
        panel.Children.Add(Label("Одна команда или постоянная оболочка SSH. Полноэкранные программы требуют терминал с TTY."));
        var command = Input("");
        command.AcceptsReturn = true;
        command.MinHeight = 70;
        var output = Input("");
        output.IsReadOnly = true;
        output.FontFamily = new FontFamily("Consolas");
        output.AcceptsReturn = true;
        output.TextWrapping = TextWrapping.Wrap;
        output.MinHeight = 240;
        output.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        panel.Children.Add(command);
        panel.Children.Add(Buttons(
            ActionButton("Выполнить", () =>
            {
                if (!ConfirmChange("Запустить введённую SSH-команду с правами выбранного профиля? Команда может изменить настройки или прервать связь.") || !password(out var secret)) return;
                string text = command.Text;
                command.Clear();
                Run("Ожидаем завершения SSH-команды…", async token =>
                {
                    output.Text = await operations.RunAdminCommand(secret, text, mayMaintain() && editing.IsChecked == true, token);
                    status.Text = "Получен результат SSH-команды.";
                });
            }),
            ActionButton("Открыть оболочку SSH", OpenTerminal), ActionButton("Очистить вывод", output.Clear)));
        panel.Children.Add(output);
        return panel;
    }

    void OpenTerminal()
    {
        if (!ConfirmChange("Открыть оболочку SSH с правами выбранного профиля? Команды могут изменить настройки и прервать связь.") ||
            !password(out var secret)) return;
        var terminal = new Window
        {
            Title = "SSH · " + profile.Name, Owner = this, Width = 900, Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var output = Input("");
        output.IsReadOnly = true;
        output.FontFamily = new FontFamily("Consolas");
        output.TextWrapping = TextWrapping.Wrap;
        output.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var input = Input("");
        input.MaxLength = 16384;
        var panel = new DockPanel();
        DockPanel.SetDock(input, Dock.Bottom);
        panel.Children.Add(input);
        panel.Children.Add(output);
        terminal.Content = panel;
        var channel = Channel.CreateBounded<string>(16);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        terminal.Closed += (_, _) => session.Cancel();
        input.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            if (!mayMaintain() || editing.IsChecked != true)
            {
                session.Cancel();
                output.AppendText("\nРазрешение на системные операции больше недоступно.\n");
                return;
            }
            if (channel.Writer.TryWrite(input.Text))
            {
                output.AppendText(input.Text + "\n");
                input.Clear();
            }
        };
        terminal.Loaded += async (_, _) =>
        {
            input.Focus();
            try
            {
                await operations.RunAdminShell(secret, channel.Reader, text =>
                {
                    if (output.Text.Length > 600000) output.Text = output.Text[^400000..];
                    output.AppendText(text);
                    output.ScrollToEnd();
                }, mayMaintain() && editing.IsChecked == true, session.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                output.AppendText("\n" + ex.Message);
            }
            finally
            {
                input.IsEnabled = false;
                channel.Writer.TryComplete();
            }
        };
        terminal.ShowDialog();
    }

    StackPanel FilesPage()
    {
        var panel = new StackPanel { Margin = PageMargin };
        panel.Children.Add(Label("Можно открыть /tmp, /etc, /root и /usr/local или выбрать подключённый диск роутера. Поиск совпадает с частью имени."));
        panel.Children.Add(currentPath);
        panel.Children.Add(query);
        panel.Children.Add(Buttons(ActionButton("Открыть", ShowFiles), ActionButton("Найти", ShowFiles),
            ActionButton("Диски", ShowMounts), ActionButton("На уровень выше", () =>
            {
                int parent = currentPath.Text.LastIndexOf('/');
                if (parent > 0) { currentPath.Text = currentPath.Text[..parent]; ShowFiles(); }
                else ShowMounts();
            }), ActionButton("Открыть /tmp", () => { currentPath.Text = "/tmp"; ShowFiles(); })));
        listing.MouseDoubleClick += (_, _) =>
        {
            if (LiveRows.Selected<AdminFile>(listing) is AdminFile { IsDirectory: true } file)
            {
                currentPath.Text = file.Path;
                query.Clear();
                ShowFiles();
            }
        };
        listing.DisplayMemberPath = "";
        var template = new DataTemplate(typeof(AdminFile));
        var text = new FrameworkElementFactory(typeof(TextBlock));
        var bind = new System.Windows.Data.MultiBinding { StringFormat = "{0}   ·   {1:N0} Б" };
        bind.Bindings.Add(new System.Windows.Data.Binding("Value." + nameof(AdminFile.Path)));
        bind.Bindings.Add(new System.Windows.Data.Binding("Value." + nameof(AdminFile.Bytes)) { TargetNullValue = "—" });
        text.SetBinding(TextBlock.TextProperty, bind);
        template.VisualTree = text;
        listing.ItemTemplate = template;
        panel.Children.Add(listing);
        panel.Children.Add(Buttons(ActionButton("Предпросмотр", Preview), ActionButton("В очередь на скачивание", QueueDownload),
            ActionButton("В очередь на загрузку", QueueUpload)));
        panel.Children.Add(preview);
        panel.Children.Add(Label("Очередь передачи"));
        panel.Children.Add(transfers);
        panel.Children.Add(Buttons(ActionButton("Выполнить очередь", ProcessTransfers), ActionButton("Очистить очередь", () =>
        {
            queue.Clear();
            transfers.Items.Clear();
        })));
        return panel;
    }

    void ShowFiles()
    {
        if (!password(out var secret)) return;
        string path = currentPath.Text.Trim();
        string name = query.Text;
        Run("Читаем список файлов…", async token =>
        {
            var result = await operations.ListFiles(secret, path, name, token);
            LiveRows.Sync(listing, result.Files, file => (file.Path, file.IsDirectory));
            preview.Source = null;
            status.Text = result.Limited
                ? "Показано до 500 файлов. Уточните папку или запрос."
                : $"Найдено записей: {result.Files.Count}.";
        });
    }

    void ShowMounts()
    {
        if (!password(out var secret)) return;
        Run("Определяем доступные диски…", async token =>
        {
            LiveRows.Sync(listing, await operations.ListMounts(secret, token), file => (file.Path, file.IsDirectory));
            status.Text = "Выберите папку двойным нажатием.";
        });
    }

    void Preview()
    {
        if (LiveRows.Selected<AdminFile>(listing) is not AdminFile { IsDirectory: false } file ||
            Path.GetExtension(file.Path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp") ||
            !password(out var secret)) return;
        Run("Загружаем изображение для просмотра…", async token =>
        {
            using var content = new MemoryStream();
            await operations.DownloadFile(secret, file.Path, content, 4 * 1024 * 1024, token);
            content.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 360;
            image.StreamSource = content;
            image.EndInit();
            image.Freeze();
            preview.Source = image;
            status.Text = "Изображение загружено.";
        });
    }

    static string? SaveDialog(string filter, string name, string location, Window owner)
    {
        Directory.CreateDirectory(AdminBackup.SafeDestination(location));
        var dialog = new SaveFileDialog { Filter = filter, FileName = name, InitialDirectory = location };
        return dialog.ShowDialog(owner) == true ? AdminBackup.SafeDestination(dialog.FileName) : null;
    }

    void QueueDownload()
    {
        if (LiveRows.Selected<AdminFile>(listing) is not AdminFile { IsDirectory: false } item) return;
        try
        {
            string? path = SaveDialog("Все файлы|*.*", Path.GetFileName(item.Path), @"D:\FlintBox\Public\Transfers", this);
            if (path is not null) AddTransfer(new(item.Path, path, false));
        }
        catch (IOException ex) { status.Text = ex.Message; }
        catch (UnauthorizedAccessException ex) { status.Text = ex.Message; }
    }

    void QueueUpload()
    {
        try
        {
            string directory = Router.AdminPath(currentPath.Text.Trim());
            if (!(directory.StartsWith("/mnt/") || directory.StartsWith("/media/")))
                throw new IOException("Для загрузки выберите папку на подключённом диске роутера.");
            var dialog = new OpenFileDialog { Filter = "Все файлы|*.*", Multiselect = true };
            if (dialog.ShowDialog(this) != true) return;
            foreach (var path in dialog.FileNames)
                AddTransfer(new(Router.AdminPath(directory + "/" + Path.GetFileName(path)), path, true));
        }
        catch (IOException ex) { status.Text = ex.Message; }
    }

    void AddTransfer(AdminTransfer transfer)
    {
        queue.Enqueue(transfer);
        transfers.Items.Add((transfer.Upload ? "На роутер   " : "На ПК   ") + transfer.Remote);
    }

    void ProcessTransfers()
    {
        if (queue.Count == 0) return;
        bool upload = queue.Any(item => item.Upload);
        if ((upload && !ConfirmChange("Выполнить очередь с записью новых файлов на сетевой диск? Существующие файлы сохраняются.", false)) ||
            !password(out var secret)) return;
        Run("Выполняем очередь передачи…", async token =>
        {
            while (queue.TryPeek(out var item))
            {
                if (item.Upload)
                {
                    await using var file = new FileStream(item.Local, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                    await operations.UploadFile(secret, file, item.Remote, mayChange() && editing.IsChecked == true, token);
                }
                else
                {
                    string destination = AdminBackup.SafeDestination(item.Local);
                    string stage = destination + "." + Guid.NewGuid().ToString("N") + ".part";
                    try
                    {
                        await using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                            await operations.DownloadFile(secret, item.Remote, file, long.MaxValue, token);
                        File.Move(stage, destination);
                    }
                    finally
                    {
                        if (File.Exists(stage)) File.Delete(stage);
                    }
                }
                queue.Dequeue();
                transfers.Items.RemoveAt(0);
            }
            status.Text = "Очередь передачи выполнена.";
        });
    }

    StackPanel BackupPage()
    {
        var panel = new StackPanel { Margin = PageMargin };
        panel.Children.Add(Label("Копия шифруется для текущего пользователя Windows и привязывается к профилю роутера. Выберите несколько компонентов через Ctrl."));
        panel.Children.Add(Buttons(ActionButton("Создать копию", CreateBackup), ActionButton("Проверить копию", OpenBackup),
            ActionButton("Восстановить выбранное", RestoreBackup)));
        panel.Children.Add(backupPathLabel);
        panel.Children.Add(backupFiles);
        panel.Children.Add(Label("Выборочное восстановление не перезапускает службы. Проверьте конфигурацию перед применением."));
        return panel;
    }

    void CreateBackup()
    {
        if (!password(out var secret)) return;
        Run("Читаем настройки, пакеты и сценарии…", async token =>
        {
            string? path = SaveDialog("Защищённая копия FlintBox|*.fbxa",
                $"FlintBox-{DateTime.Now:yyyyMMdd-HHmmss}.fbxa", @"D:\FlintBox\Public\Backups\Router", this);
            if (path is null) { status.Text = "Сохранение отменено."; return; }
            byte[] raw = await operations.CaptureSystemBackup(secret, token);
            try { await Task.Run(() => AdminBackup.Save(profile, path, raw), token); }
            finally { CryptographicOperations.ZeroMemory(raw); }
            await InspectBackup(path, token);
            status.Text = "Защищённая копия сохранена и повторно прочитана.";
        });
    }

    void OpenBackup()
    {
        var dialog = new OpenFileDialog { Filter = "Защищённая копия FlintBox|*.fbxa" };
        if (dialog.ShowDialog(this) == true)
            Run("Проверяем защищённую копию…", async token =>
            {
                await InspectBackup(dialog.FileName, token);
                status.Text = "Копия прошла проверку.";
            });
    }

    async Task InspectBackup(string path, CancellationToken token)
    {
        using var backup = await Task.Run(() => AdminBackup.Open(profile, path), token);
        backupFiles.ItemsSource = backup.Files.Select(file => new AdminBackupRow(file.Name,
            AdminBackupContents.Group(file.Name) ?? "Прочее")).OrderBy(row => row.Group).ThenBy(row => row.Name).ToArray();
        backupPath = path;
        backupPathLabel.Text = $"{path}\n{backup.Device.Board} · GL {backup.Device.Firmware}" +
            (backup.Skipped > 0 ? $"\nДополнительные файлы прежней редакции пропущены при чтении и восстановлении · {backup.Skipped}" : "");
    }

    void RestoreBackup()
    {
        string? path = backupPath;
        if (path is null) return;
        string[] selected = backupFiles.SelectedItems.Cast<AdminBackupRow>().Select(file => file.Name).ToArray();
        if (selected.Length == 0 || !selected.All(AdminBackupContents.Selectable))
        {
            status.Text = "Выберите поддерживаемые файлы настроек или сценариев.";
            return;
        }
        if (!ConfirmChange("Перезаписать выбранные файлы настроек? Некоторые изменения вступят в силу при следующем запуске службы или роутера.\n\n" +
            string.Join("\n", selected)) || !password(out var secret)) return;
        Run("Восстанавливаем выбранные файлы…", async token =>
        {
            using var backup = await Task.Run(() => AdminBackup.Open(profile, path), token);
            var items = backup.Files.Where(file => selected.Contains(file.Name, StringComparer.Ordinal)).ToArray();
            if (items.Length != selected.Length) throw new InvalidDataException("Состав копии изменился после проверки.");
            await operations.RestoreSystemBackup(secret, backup, items, mayMaintain() && editing.IsChecked == true, token);
            status.Text = "Выбранные файлы записаны. Контрольные суммы совпадают.";
        });
    }

    StackPanel FirmwarePage()
    {
        var panel = new StackPanel { Margin = PageMargin };
        panel.Children.Add(versionLabel);
        panel.Children.Add(Buttons(ActionButton("Проверить модель и версию", CheckDevice), ActionButton("Получить каталог GL.iNet", GetFirmware)));
        panel.Children.Add(stage);
        panel.Children.Add(images);
        stage.SelectionChanged += (_, _) => SelectChannel();
        images.SelectionChanged += (_, _) =>
        {
            selectedImage = images.SelectedItem as AdminFirmwareImage;
            verifiedImage = null;
            RefreshFirmwareState();
        };
        panel.Children.Add(Buttons(ActionButton("Скачать и сверить образ", DownloadFirmware),
            ActionButton("Проверить локальный образ", VerifyFirmware),
            ActionButton("Проверить состояние после обновления", FirmwareReport), ActionButton("Сохранить отчёт", SaveFirmwareReport)));
        panel.Children.Add(firmwareState);
        panel.Children.Add(Label("Доступны загрузка и проверка образа прошивки. Для установки используйте штатную панель устройства."));
        RefreshFirmwareState();
        return panel;
    }

    void CheckDevice()
    {
        if (!password(out var secret)) return;
        Run("Проверяем модель и условия обновления…", async token =>
        {
            device = await operations.ReadAdminStatus(secret, token);
            versionLabel.Text = $"Модель {device.Board}   ·   Установлено GL {device.Firmware}";
            RefreshFirmwareState();
            status.Text = "Сведения о прошивке получены.";
        });
    }

    void GetFirmware() => Run("Читаем каталог GL.iNet…", async token =>
    {
        catalog = await AdminFirmware.Catalog(token);
        SelectChannel();
        status.Text = catalog.Count == 0 ? "Каталог не содержит проверяемых образов Flint 2." : "Каталог GL.iNet получен.";
    });

    void SelectChannel()
    {
        string channel = stage.SelectedItem?.ToString() switch
        {
            "Testing" => "TESTING", "Beta" => "BETA", "Snapshot" => "SNAPSHOT", _ => "RELEASE"
        };
        images.ItemsSource = catalog.Where(image => image.Stage == channel).ToArray();
        images.SelectedIndex = 0;
        RefreshFirmwareState();
    }

    void RefreshFirmwareState()
    {
        firmwareState.Text = AdminFirmware.InstallState(device, selectedImage) +
            (verifiedImage is null ? "" : "\nSHA-256 совпадает с каталогом GL.iNet.\n" + verifiedImage);
    }

    void FirmwareReport()
    {
        if (!password(out var secret)) return;
        Run("Читаем состояние служб и настройки Flint…", async token =>
        {
            var (_, checks) = await operations.ReadFirmwareReport(secret, token);
            await ShowFirmwareChecks(secret, checks, backupPath, token);
        });
    }

    async Task ShowFirmwareChecks(string? secret, IReadOnlyList<AdminFirmwareCheck> checks, string? baseline, CancellationToken token)
    {
        device = await operations.ReadAdminStatus(secret, token);
        versionLabel.Text = $"Модель {device.Board}   ·   Установлено GL {device.Firmware}";
        RefreshFirmwareState();
        var known = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["route"] = "Маршрут IPv4 по умолчанию",
            ["wan"] = "Состояние WAN в ubus",
            ["dns"] = "Процесс dnsmasq",
            ["dhcp"] = "Конфигурация DHCP",
            ["wifi_2"] = "Конфигурация 2,4 ГГц и наличие Wi-Fi-интерфейса",
            ["wifi_5"] = "Конфигурация 5 ГГц и наличие Wi-Fi-интерфейса",
            ["firewall"] = "Чтение правил nftables",
        };
        var lines = checks.Select(check => (known.GetValueOrDefault(check.Name) ?? check.Name) + "   " +
            (check.Confirmed ? "подтверждено" : "требует проверки")).ToList();
        lines.Insert(0, $"Flint {device.Board} · GL {device.Firmware} · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        if (baseline is not null)
        {
            using var previous = await Task.Run(() => AdminBackup.Open(profile, baseline), token);
            byte[] raw = await operations.CaptureSystemBackup(secret, token);
            try
            {
                using var current = await Task.Run(() => AdminBackup.ReadTar(raw), token);
                var differences = AdminFirmware.Compare(previous, current);
                lines.Add("Сравнение с копией " + baseline);
                lines.AddRange(differences.Count > 0 ? differences.Take(100) : ["Изменений в сохранённых файлах и пакетах нет."]);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        else lines.Add("Для сравнения откройте исходную копию на вкладке резервирования.");
        lines.Add("Проверьте доступ в интернет и получение адреса клиентом.");
        firmwareReport = string.Join("\n", lines);
        firmwareState.Text += "\n\n" + firmwareReport;
        status.Text = "Пассивная диагностика завершена. Проверьте неполные строки отчёта.";
    }

    void SaveFirmwareReport()
    {
        if (firmwareReport is not { } report)
        {
            status.Text = "Сначала выполните диагностику прошивки.";
            return;
        }
        Run("Сохраняем отчёт…", async token =>
        {
            string? path = SaveDialog("Отчёт FlintBox|*.txt", $"FlintBox-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                @"D:\FlintBox\Public\Acceptance", this);
            if (path is null) { status.Text = "Сохранение отменено."; return; }
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(file);
            await writer.WriteAsync(report.AsMemory(), token);
            status.Text = "Отчёт сохранён.";
        });
    }

    void DownloadFirmware()
    {
        if (selectedImage is not { } image) return;
        Run("Скачиваем образ с GL.iNet и сверяем SHA-256…", async token =>
        {
            string? path = SaveDialog("Образ прошивки|*.bin;*.tar", Path.GetFileName(image.Url.AbsolutePath),
                @"D:\FlintBox\Public\Firmware", this);
            if (path is null) { status.Text = "Загрузка отменена."; return; }
            await AdminFirmware.Download(image, path, token);
            verifiedImage = path;
            RefreshFirmwareState();
            status.Text = "Образ сохранён и проверен.";
        });
    }

    void VerifyFirmware()
    {
        if (selectedImage is not { } image) return;
        var dialog = new OpenFileDialog { Filter = "Образ прошивки|*.bin;*.tar" };
        if (dialog.ShowDialog(this) != true) return;
        Run("Сверяем образ с каталогом GL.iNet…", async token =>
        {
            await using var stream = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            await AdminFirmware.Verify(image, stream, token);
            verifiedImage = dialog.FileName;
            RefreshFirmwareState();
            status.Text = "Локальный образ прошёл проверку.";
        });
    }
}
