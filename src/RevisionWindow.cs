// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;

namespace FlintBox;

internal sealed class RevisionWindow : Window
{
    private const int FileLimit = 1024 * 1024;
    private const int FieldLimit = 4096;
    private const int RecentLimit = 96;
    private const int LabelLimit = 60;
    private const int CommentLimit = 320;
    private static readonly string[] Packages = ["network", "dhcp", "wireless", "firewall"];
    private static readonly string[] Types =
    [
        "interface", "device", "route", "route6", "rule", "rule6", "switch", "switch_vlan",
        "globals", "dhcp", "dnsmasq", "odhcpd", "host", "wifi-device", "wifi-iface",
        "zone", "forwarding", "redirect", "defaults", "include", "ipset", "nat"
    ];
    private readonly Profile profile;
    private readonly Func<string, CancellationToken, Task<NetworkConfig>> read;
    private readonly Func<string?> identity;
    private readonly Func<Window, NetworkPlan, CancellationToken, Task<string>>? apply;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ComboBox package = new() { MinWidth = 120, ItemsSource = Packages, SelectedIndex = 0 };
    private readonly ComboBox from = VersionPicker();
    private readonly ComboBox to = VersionPicker();
    private readonly TextBox label = new() { MaxLength = LabelLimit, MinWidth = 110 };
    private readonly TextBox comment = new() { MaxLength = CommentLimit, MinWidth = 200 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 8) };
    private readonly TextBlock metadata = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    private readonly StackPanel controls = new();
    private readonly DataGrid differences = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, EnableRowVirtualization = true
    };
    private readonly Button export = ActionButton("Обезличенный экспорт");
    private readonly Button restore = ActionButton("Вернуть выбранное поле…");
    private Delta[]? observed;
    private string? observedPackage;
    private RestoreCandidate[] candidates = [];
    private bool closed;

    internal RevisionWindow(Profile profile, Func<string, CancellationToken, Task<NetworkConfig>> read,
        Func<string?>? identity = null, Func<Window, NetworkPlan, CancellationToken, Task<string>>? apply = null,
        string? onlyPackage = null)
    {
        this.profile = profile;
        this.read = read;
        this.identity = identity ?? (() => (Owner as MainWindow)?.RevisionPlatform(profile));
        this.apply = apply;
        if (onlyPackage != null) { package.ItemsSource = new[] { onlyPackage }; package.SelectedIndex=0; }
        Title = "Версии конфигурации";
        Width = 1030;
        Height = 670;
        MinWidth = 725;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Build();
        Loaded += async (_, _) => await RunAsync(ReloadAsync);
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
        };
    }

    internal static bool SupportsPackage(string package) => Packages.Contains(package, StringComparer.Ordinal);

    internal static Task CaptureBeforeChangeAsync(Profile profile, NetworkConfig config, CancellationToken token,
        string? platform = null) => Task.Run(() => Capture(profile, config, "Перед изменением", "", token, platform), token);

    private FrameworkElement Build()
    {
        var root = new DockPanel { Margin = new(12) };
        DockPanel.SetDock(controls, Dock.Top);
        root.Children.Add(controls);
        controls.Children.Add(new TextBlock
        {
            Text = "Локальная история поддерживаемых полей UCI. Метки и комментарии хранятся на ПК, " +
                "сравнение с текущей конфигурацией читает выбранный пакет на роутере.",
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8)
        });
        var capture = new WrapPanel();
        controls.Children.Add(capture);
        Attach(capture, "_Пакет", package);
        Attach(capture, "_Метка", label);
        Attach(capture, "_Комментарий", comment);
        var save = ActionButton("Снять версию");
        save.Click += async (_, _) => await RunAsync(SaveAsync);
        capture.Children.Add(save);

        var compare = new WrapPanel { Margin = new(0, 5, 0, 0) };
        controls.Children.Add(compare);
        Attach(compare, "_Исходная", from);
        Attach(compare, "_Вторая", to);
        var compareCurrent = ActionButton("Сравнить с роутером");
        compareCurrent.Click += async (_, _) => await RunAsync(CompareCurrentAsync);
        compare.Children.Add(compareCurrent);
        var reload = ActionButton("Обновить список");
        reload.Click += async (_, _) => await RunAsync(ReloadAsync);
        compare.Children.Add(reload);
        export.Click += (_, _) => Export();
        compare.Children.Add(export);
        restore.IsEnabled = false;
        restore.Click += async (_, _) => await RunAsync(RestoreAsync);
        compare.Children.Add(restore);
        controls.Children.Add(metadata);
        controls.Children.Add(status);

        AddColumn("Секция", nameof(Delta.Section));
        AddColumn("Параметр", nameof(Delta.Field));
        AddColumn("Изменение", nameof(Delta.Change));
        AddColumn("Было", nameof(Delta.Before));
        AddColumn("Стало", nameof(Delta.After));
        root.Children.Add(differences);
        from.SelectionChanged += (_, _) => CompareSelected();
        to.SelectionChanged += (_, _) => CompareSelected();
        differences.SelectionChanged += (_, _) => restore.IsEnabled =
            differences.SelectedItem is Delta row && candidates.Any(candidate => candidate.Row == row);
        package.SelectionChanged += async (_, _) => await RunAsync(ReloadAsync);
        export.IsEnabled = false;
        return root;
    }

    private string SelectedPackage => (string)package.SelectedItem;

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (closed || !controls.IsEnabled) return;
        controls.IsEnabled = false;
        try { await action(lifetime.Token); }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or
            OperationCanceledException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            if (!closed) status.Text = "Операция недоступна. Проверьте права, подключение и доступ к локальному хранилищу.";
        }
        finally
        {
            if (!closed) controls.IsEnabled = true;
        }
    }

    private async Task SaveAsync(CancellationToken token)
    {
        string selected = SelectedPackage;
        string tag = CleanText(label.Text, LabelLimit, "Ручной снимок");
        string note = CleanText(comment.Text, CommentLimit, "");
        var config = await ReadPackageAsync(selected, token);
        var platform = identity();
        var entry = await Task.Run(() => Capture(profile, config, tag, note, token, platform), token);
        if (closed) return;
        label.Clear();
        comment.Clear();
        await ReloadAsync(token);
        if (closed) return;
        status.Text = $"Версия сохранена · {entry.Date.ToLocalTime():g}.";
    }

    private async Task ReloadAsync(CancellationToken token)
    {
        string selected = SelectedPackage;
        from.ItemsSource = to.ItemsSource = null;
        Publish(null, "", "");
        status.Text = "Чтение локальной истории…";
        var history = await Task.Run(() => Load(profile, selected, token), token);
        if (closed) return;
        from.ItemsSource = to.ItemsSource = history.Entries;
        from.SelectedIndex = history.Entries.Length > 1 ? 1 : history.Entries.Length - 1;
        to.SelectedIndex = history.Entries.Length > 1 ? 0 : -1;
        string notice = history.Entries.Length == 0 ? "Для пакета пока нет версий. " : "";
        notice += history.Unreadable == 0 ? "" : $"Непроверенные версии пропущены: {history.Unreadable}. ";
        notice += history.Truncated ? $"Показаны до {RecentLimit} последних версий. " : "";
        status.Text = notice + status.Text;
    }

    private async Task<NetworkConfig> ReadPackageAsync(string selected, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var config = await read(selected, limit.Token).WaitAsync(limit.Token);
        if (config.Package != selected) throw new InvalidDataException("Пакет в ответе отличается от запроса.");
        return config;
    }

    private async Task CompareCurrentAsync(CancellationToken token)
    {
        if (from.SelectedItem is not Entry baseline)
        {
            status.Text = "Выберите исходную версию.";
            return;
        }
        Publish(null, "", "");
        status.Text = "Чтение пакета с роутера…";
        var config = await ReadPackageAsync(SelectedPackage, token);
        token.ThrowIfCancellationRequested();
        var platform = identity();
        var current = Project(config, "", "", DateTimeOffset.UtcNow, platform);
        var delta = Compare(baseline, current);
        Publish(delta, baseline.Package, Note("Исходная", baseline));
        if (apply is not null || Owner is MainWindow)
            candidates = RestoreCandidates(baseline, config, platform, delta);
        status.Text += " Текущие данные прочитаны с роутера.";
        status.Text += candidates.Length == 0
            ? " Возврат требует совпадающей платы и прошивки, подтверждённого профиля и допустимого текущего поля DNS."
            : " Выберите изменённое поле DNS для возврата.";
    }

    private async Task RestoreAsync(CancellationToken token)
    {
        if (differences.SelectedItem is not Delta row || from.SelectedItem is not Entry baseline ||
            candidates.SingleOrDefault(candidate => candidate.Row == row) is not { } target) return;
        var stored = await Task.Run(() => Load(profile, baseline.Package, token), token);
        var checkedEntry = stored.Entries.SingleOrDefault(entry => entry.Id == baseline.Id);
        if (checkedEntry is null || checkedEntry.Platform != baseline.Platform || !checkedEntry.Fields.SequenceEqual(baseline.Fields))
        {
            Publish(null, "", "");
            status.Text = "Исходную версию больше нельзя проверить. Возврат заблокирован.";
            return;
        }
        var current = await ReadPackageAsync(baseline.Package, token);
        var platform = identity();
        if (current.Digest != target.Digest || baseline.Platform is null || platform != baseline.Platform ||
            !OpenWrtSettings.Fields(current).Contains(target.Field))
        {
            Publish(null, "", "");
            status.Text = "Текущие настройки, плата или сеанс изменились. Сравните с роутером заново.";
            return;
        }
        var plan = OpenWrtSettings.Plan(current, target.Field, target.Value);
        Publish(null, "", "");
        status.Text = apply is not null ? await apply(this, plan, token) :
            await ((MainWindow)Owner).ApplyRevisionChange(this, profile, platform, plan, token);
    }

    private static RestoreCandidate[] RestoreCandidates(Entry baseline, NetworkConfig current, string? platform, Delta[] delta)
    {
        if (platform is null || baseline.Platform != platform || current.Package != "dhcp") return [];
        var fields = OpenWrtSettings.Fields(current).Where(field => field.Writable && field.Group == "DNS" &&
            field.Current.Length > 0 && field.Option is "domainneeded" or "local_ttl" or "cachesize");
        var result = new List<RestoreCandidate>();
        foreach (var field in fields)
        {
            var row = delta.SingleOrDefault(item => item.Group == Hash(field.Section) &&
                item.Field == field.Option && item.Change == "Изменено");
            if (row?.Before is not { } value) continue;
            try { OpenWrtSettings.Plan(current, field, value); }
            catch (InvalidDataException) { continue; }
            result.Add(new(row, field, value, current.Digest));
        }
        return result.ToArray();
    }

    private void CompareSelected()
    {
        var baseline = from.SelectedItem as Entry;
        var next = to.SelectedItem as Entry;
        string note = string.Join(Environment.NewLine, new[] { Note("Исходная", baseline), Note("Вторая", next) }
            .Where(item => item.Length > 0));
        if (baseline is null || next is null || baseline.Id == next.Id || baseline.Package != next.Package)
            Publish(null, "", note);
        else
            Publish(Compare(baseline, next), baseline.Package, note);
    }

    private void Publish(Delta[]? delta, string source, string note)
    {
        metadata.Text = note;
        differences.ItemsSource = observed = delta;
        candidates = [];
        restore.IsEnabled = false;
        observedPackage = source;
        export.IsEnabled = delta is not null;
        status.Text = delta switch
        {
            null => "Выберите две версии или сравните исходную версию с роутером.",
            { Length: 0 } => "Поддерживаемые поля совпадают.",
            _ => $"Изменения поддерживаемых полей: {delta.Length}."
        };
    }

    private void Export()
    {
        if (observed is not { } delta || observedPackage is not { } selected) return;
        var dialog = new SaveFileDialog { Filter = "JSON (*.json)|*.json", DefaultExt = ".json",
            FileName = "comparison.json", InitialDirectory = LocalData.Root };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            WriteAtomic(dialog.FileName, ExportBytes(selected, delta), true, CancellationToken.None);
            status.Text = "Обезличенное сравнение сохранено.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            status.Text = "Не удалось сохранить сравнение в выбранный файл на локальном диске.";
        }
    }

    private static Button ActionButton(string caption) =>
        new() { Content = caption, Padding = new(7, 4, 7, 4), Margin = new(0, 0, 6, 3) };

    private static ComboBox VersionPicker() => new()
    {
        Width = 228, DisplayMemberPath = nameof(Entry.Caption)
    };

    private static void Attach(Panel row, string caption, Control control)
    {
        row.Children.Add(new Label { Content = caption, Target = control });
        control.Margin = new(0, 0, 6, 3);
        row.Children.Add(control);
    }

    private void AddColumn(string caption, string property) => differences.Columns.Add(new DataGridTextColumn
    {
        Header = caption, Binding = new Binding(property), Width = new(1, DataGridLengthUnitType.Star)
    });

    private static string Note(string heading, Entry? entry) =>
        entry is { Comment.Length: > 0 } ? $"{heading} · {entry.Comment}" : "";

    private sealed record Field(string Group, string Type, string Name, string Value);

    private sealed record Entry(int Version, Guid Id, string Package, DateTimeOffset Date, string Label,
        string Comment, Field[] Fields)
    {
        public string? Platform { get; init; }
        public string Caption => $"{Date.ToLocalTime():g} · {Label}";
    }

    private sealed record History(Entry[] Entries, int Unreadable, bool Truncated);

    private sealed record Delta(string Section, string Field, string Change, string? Before, string? After)
    {
        internal string Group { get; init; } = "";
    }
    private sealed record RestoreCandidate(Delta Row, OpenWrtField Field, string Value, string Digest);

    private static string CleanText(string value, int limit, string fallback)
    {
        var clean = new string(value.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) !=
            UnicodeCategory.Format).Take(limit).ToArray()).Trim();
        return clean.Length == 0 ? fallback : clean;
    }

    private static Entry Project(NetworkConfig config, string label, string comment, DateTimeOffset date, string? platform = null)
    {
        if (!SupportsPackage(config.Package) || config.Values.Count > FieldLimit)
            throw new InvalidDataException("История этого пакета или объёма данных недоступна.");

        var sections = new Dictionary<string, (string Group, string Type)>(StringComparer.Ordinal);
        var fields = new List<Field>();
        foreach (var (key, value) in config.Values)
        {
            if (key.Contains('.') || !Types.Contains(value, StringComparer.Ordinal)) continue;
            var group = Hash(key);
            sections.Add(key, (group, value));
            fields.Add(new(group, value, "", ""));
        }
        foreach (var (key, value) in config.Values)
        {
            int dot = key.IndexOf('.');
            if (dot < 0 || !sections.TryGetValue(key[..dot], out var section)) continue;
            string name = key[(dot + 1)..];
            if (DisplayValue(name, value) is { } display)
                fields.Add(new(section.Group, section.Type, name, display));
        }
        return new(1, Guid.NewGuid(), config.Package, date, label, comment, fields.ToArray()) { Platform = platform };
    }

    private static string? DisplayValue(string name, string value) => name switch
    {
        "proto" when value is "static" or "dhcp" or "dhcpv6" or "pppoe" or "none" or "tcp" or "udp" or "icmp" or
            "icmpv6" or "all" or "tcp udp" => value,
        "mode" when value is "ap" or "sta" or "mesh" or "monitor" or "adhoc" => value,
        "band" when value is "2g" or "5g" or "6g" => value,
        "type" when value is "bridge" or "8021q" or "8021ad" or "macvlan" or "drop" or "unreachable" => value,
        "dhcpv6" or "ra" or "ndp" when value is "disabled" or "server" or "relay" or "hybrid" => value,
        "target" or "input" or "output" or "forward" when value is "ACCEPT" or "REJECT" or "DROP" or "DNAT" or
            "SNAT" or "MASQUERADE" => value,
        "encryption" when value is "none" or "psk" or "psk2" or "psk-mixed" or "sae" or "sae-mixed" or "owe" => value,
        "disabled" or "enabled" or "ignore" or "masq" or "isolate" or "hidden" or "ipv6" or "auto" or
            "dynamicdhcp" or "peerdns" or "defaultroute" or "flow_offloading" or "flow_offloading_hw" or "domainneeded"
            when value is "0" or "1" => value,
        "local_ttl" when value.Length is > 0 and <= 5 && int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out int ttl) && ttl is >= 0 and <= 86400
            => ttl.ToString(CultureInfo.InvariantCulture),
        "mtu" or "metric" or "limit" or "start" or "channel" or "src_port" or "dest_port" or "vid" or "cachesize"
            when value is { Length: > 0 and <= 5 } &&
            ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort number)
            => number.ToString(CultureInfo.InvariantCulture),
        "channel" when value == "auto" => value,
        "ipaddr" or "netmask" or "gateway" or "ip6addr" or "ip6gw" => Address(value),
        _ => null
    };

    private static string? Address(string value)
    {
        if (value is not { Length: > 0 and <= 64 }) return null;
        int slash = value.IndexOf('/');
        string candidate = slash < 0 ? value : value[..slash];
        if (candidate.Contains('%') || !IPAddress.TryParse(candidate, out var address)) return null;
        if (slash < 0) return address.ToString();
        ushort maxPrefix = address.GetAddressBytes().Length == 4 ? (ushort)32 : (ushort)128;
        return ushort.TryParse(value.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ushort prefix)
            && prefix <= maxPrefix ? $"{address}/{prefix.ToString(CultureInfo.InvariantCulture)}" : null;
    }

    private static Delta[] Compare(Entry before, Entry after)
    {
        if (before.Package != after.Package) throw new InvalidDataException("Выберите версии одного пакета.");
        var left = before.Fields.ToDictionary(Key);
        var right = after.Fields.ToDictionary(Key);
        var ids = left.Keys.Select(key => key.Group).Union(right.Keys.Select(key => key.Group))
            .Order(StringComparer.Ordinal).Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index + 1);
        var result = new List<Delta>();
        foreach (var key in left.Keys.Union(right.Keys).OrderBy(key => ids[key.Group]).ThenBy(key => key.Name))
        {
            left.TryGetValue(key, out var previous);
            right.TryGetValue(key, out var current);
            if (previous?.Value == current?.Value && previous?.Type == current?.Type) continue;
            string type = current?.Type ?? previous!.Type;
            result.Add(new Delta($"{type} {ids[key.Group]}", key.Name.Length == 0 ? "Секция" : key.Name,
                previous is null ? "Добавлено" : current is null ? "Удалено" : "Изменено",
                key.Name.Length == 0 ? previous?.Type : previous?.Value,
                key.Name.Length == 0 ? current?.Type : current?.Value) { Group = key.Group });
        }
        return result.ToArray();
    }

    private static (string Group, string Name) Key(Field field) => (field.Group, field.Name);

    private static byte[] ExportBytes(string selected, IReadOnlyList<Delta> delta) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, package = selected,
            added = delta.Count(x => x.Change == "Добавлено"),
            removed = delta.Count(x => x.Change == "Удалено"),
            changed = delta.Count(x => x.Change == "Изменено")
        });

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string? PlatformIdentity(string family, string board, string firmware) =>
        board.Length is > 0 and <= 128 && firmware.Length is > 0 and <= 128 &&
        !board.Any(char.IsControl) && !firmware.Any(char.IsControl) ? Hash($"{family}\0{board}\0{firmware}") : null;

    private static string Scope(Profile profile, string edition) =>
        WorkspaceScope.For(profile,edition);

    private static string Edition() =>
        typeof(RevisionWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Contains("-public", StringComparison.OrdinalIgnoreCase) == true ? "public" : "working";

    private static string DirectoryFor(string scope, string edition, string selected)
    {
        using var user = WindowsIdentity.GetCurrent();
        string sid = user.User?.Value ?? throw new IOException("Недоступен идентификатор пользователя Windows.");
        return AdminBackup.SafeDestination(LocalData.Child("Revisions",edition,Hash(sid),scope,selected));
    }

    private static byte[] Entropy(string scope, string selected) =>
        Encoding.UTF8.GetBytes($"FlintBox/Revisions/v1/{scope}/{selected}");

    private static string FileName(Entry entry) => $"{entry.Date.UtcTicks:D19}-{entry.Id:N}.revision";

    private static byte[] Protect(Entry entry, string scope)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(entry);
        try
        {
            if (plain.Length > FileLimit) throw new InvalidDataException("Версия превышает допустимый размер.");
            return PasswordProtection.Transform(plain, Entropy(scope, entry.Package), true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static Entry Open(byte[] cipher, string scope, string selected, string file)
    {
        if (cipher.Length is 0 or > FileLimit + 4096)
            throw new InvalidDataException("Некорректный размер версии.");
        var plain = PasswordProtection.Transform(cipher, Entropy(scope, selected), false);
        try
        {
            var entry = JsonSerializer.Deserialize<Entry>(plain);
            if (entry is not { Version: 1, Fields.Length: <= FieldLimit } || entry.Package != selected ||
                entry.Id == Guid.Empty || FileName(entry) != file ||
                entry.Label is not { Length: > 0 and <= LabelLimit } || entry.Comment is not { Length: <= CommentLimit } ||
                entry.Platform is not null && !System.Text.RegularExpressions.Regex.IsMatch(entry.Platform, @"\A[A-F0-9]{64}\z") ||
                entry.Fields.Any(field => field is null || field.Group is not { Length: 64 } ||
                    !Types.Contains(field.Type) || field.Name is null || field.Value is null ||
                    (field.Name.Length == 0 ? field.Value.Length != 0 : DisplayValue(field.Name, field.Value) != field.Value)) ||
                entry.Fields.DistinctBy(Key).Count() != entry.Fields.Length)
                throw new InvalidDataException("Неизвестный формат или источник версии.");
            return entry;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static Entry Capture(
        Profile profile, NetworkConfig config, string label, string comment, CancellationToken token, string? platform)
    {
        token.ThrowIfCancellationRequested();
        var entry = Project(config, label, comment, DateTimeOffset.UtcNow, platform);
        string edition = Edition();
        string scope = Scope(profile, edition);
        string directory = DirectoryFor(scope, edition, entry.Package);
        var cipher = Protect(entry, scope);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        WriteAtomic(Path.Combine(directory, FileName(entry)), cipher, false, token);
        return entry;
    }

    private static History Load(Profile profile, string selected, CancellationToken token)
    {
        if (!SupportsPackage(selected)) throw new InvalidDataException("Пакет не поддерживается.");
        string edition = Edition();
        string scope = Scope(profile, edition);
        string directory = DirectoryFor(scope, edition, selected);
        if (!Directory.Exists(directory)) return new([], 0, false);

        var files = new SortedSet<string>(StringComparer.Ordinal);
        int count = 0;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(directory, "*.revision", options))
        {
            token.ThrowIfCancellationRequested();
            files.Add(file);
            count++;
            if (files.Count > RecentLimit) files.Remove(files.Min!);
        }
        int bad = 0;
        var entries = new List<Entry>();
        foreach (string file in files.Reverse())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var input = new FileStream(AdminBackup.SafeDestination(file), FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
                if (input.Length is <= 0 or > FileLimit + 4096) { bad++; continue; }
                var cipher = new byte[(int)input.Length];
                input.ReadExactly(cipher);
                entries.Add(Open(cipher, scope, selected, Path.GetFileName(file)));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                bad++;
            }
        }
        return new(entries.ToArray(), bad, count > RecentLimit);
    }

    private static void WriteAtomic(string path, byte[] payload, bool overwrite, CancellationToken token)
    {
        path = AdminBackup.SafeDestination(path);
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".part";
        bool created = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(payload);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staging, AdminBackup.SafeDestination(path), overwrite);
        }
        finally { if (created && File.Exists(staging)) File.Delete(staging); }
    }

    internal static void CheckOffline()
    {
        static void Require(bool good, string description)
        {
            if (!good) throw new InvalidOperationException($"NW07: {description}");
        }

        Require(DisplayValue("local_ttl","86400")=="86400" && DisplayValue("local_ttl","86401")==null,"TTL boundary");
        const string obscured = "ExcludedTextFixture";
        var source = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [obscured] = "interface", [$"{obscured}.proto"] = "static",
            [$"{obscured}.disabled"] = "0", [$"{obscured}.password"] = obscured,
            [$"{obscured}.private_key"] = obscured, [$"{obscured}.username"] = obscured,
            [$"{obscured}.comment"] = obscured, [$"{obscured}.encryption"] = obscured
        };
        var config = new NetworkConfig("network", obscured, source);
        var stamp = new DateTimeOffset(2027, 1, 1, 15, 0, 0, TimeSpan.Zero);
        var before = Project(config, obscured, obscured, stamp);
        Require(before.Fields.Length == 3 && !JsonSerializer.Serialize(before.Fields).Contains(obscured),
            "Секреты и свободные имена исключены");
        source[$"{obscured}.disabled"] = "1";
        source.Remove($"{obscured}.proto");
        source[$"{obscured}.metric"] = "20";
        var after = Project(config, "Метка", "Локальный комментарий", stamp);
        var delta = Compare(before, after);
        Require(delta is [{ Change: "Изменено" }, { Change: "Добавлено" }, { Change: "Удалено" }],
            "Добавление, удаление и правка");
        Require(Compare(before, before).Length == 0, "Одинаковые версии");
        var export = Encoding.UTF8.GetString(ExportBytes("network", delta));
        Require(!export.Contains(obscured) && !export.Contains("disabled") && !export.Contains("metric") &&
            !export.Contains("20") && export.Contains("\"changed\":1"), "Обезличенный экспорт");
        Require(SupportsPackage("wireless") && !SupportsPackage("other"), "Допуск пакетов");
        Require(Address("2001:db8::1/128") is not null && Address("2001:db8::1/129") is null, "Границы CIDR");
        var profile = new Profile("node.example", "", 5, Login: "user", Name: "Первый");
        string scope = Scope(profile, "working");
        Require(scope != Scope(profile with { Name = "Второй" }, "working") &&
            scope != Scope(profile, "public") &&
            scope != Scope(profile with { PinnedHostKey = "fixture" }, "working"), "Профиль, узел и редакция");
        var cipher = Protect(before, scope);
        Require(Open(cipher, scope, before.Package, FileName(before)).Fields.SequenceEqual(before.Fields),
            "Чтение защищённой версии");
        Reject(() => Open(cipher, Scope(profile, "public"), before.Package, FileName(before)));
        Reject(() => Open(cipher, scope, "wireless", FileName(before)));
        Reject(() => Open(cipher, scope, before.Package, FileName(after)));
        cipher[^1] ^= 0x80;
        Reject(() => Open(cipher, scope, before.Package, FileName(before)));

        var board = PlatformIdentity("OpenWrt", "sample,board", "24.10.0")!;
        var dns = new NetworkConfig("dhcp", new string('a', 64), new Dictionary<string, string>
            { ["@dnsmasq[0]"] = "dnsmasq", ["@dnsmasq[0].local_ttl"] = "60" });
        var saved = Project(dns, "Исходная", "", stamp, board);
        var current = dns with { Digest = new string('b', 64), Values = new Dictionary<string, string>
            { ["@dnsmasq[0]"] = "dnsmasq", ["@dnsmasq[0].local_ttl"] = "30", ["@dnsmasq[0].domainneeded"] = "1" } };
        var diff = Compare(saved, Project(current, "", "", stamp, board));
        var recovery = RestoreCandidates(saved, current, board, diff).Single();
        Require(recovery.Value == "60" && recovery.Field.Option == "local_ttl" && recovery.Digest == current.Digest &&
            OpenWrtSettings.Plan(current, recovery.Field, recovery.Value).Batch == "set dhcp.@dnsmasq[0].local_ttl='60'\n",
            "Возвращается одно существующее поле через защитный план");
        Require(RestoreCandidates(saved, current, PlatformIdentity("OpenWrt", "different,board", "24.10.0"), diff).Length == 0 &&
            RestoreCandidates(saved, current, PlatformIdentity("OpenWrt", "sample,board", "24.10.1"), diff).Length == 0 &&
            RestoreCandidates(saved with { Platform = null }, current, board, diff).Length == 0 &&
            RestoreCandidates(saved, current, null, diff).Length == 0, "Плата, прошивка и старый формат блокируют возврат");

        static void Reject(Action open)
        {
            try { open(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { return; }
            throw new InvalidOperationException("NW07: повреждённая или чужая версия допущена.");
        }
    }
}
