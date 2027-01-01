// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace FlintBox;

internal sealed partial class UpdateCenter : Window
{
    private const int ManifestLimit = 1024 * 1024;
    private const int FileLimit = 128 * 1024 * 1024;
    private const long PackageLimit = 768L * 1024 * 1024;
    private const string Receipt = "flintbox-rollback.bin";
    private const string PublicSource = "/geologos07/FlintBox/";
    private static readonly string[] Required =
        ["FlintBox.exe", "FlintBox.dll", "FlintBox.runtimeconfig.json", "FlintBox.deps.json", "zxing.dll"];
    private static readonly string[] Legal =
        ["LICENSE", "NOTICE.md", "THIRD-PARTY-NOTICES.md", "TRADEMARKS.md", "ThirdParty/NOTICE.txt", "ThirdParty/Apache-2.0.txt"];
    private static readonly string[] OfflineRequired =
        ["coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "System.Private.CoreLib.dll", "PresentationFramework.dll", "WindowsBase.dll"];
    private static readonly string[] RuntimeLocales =
        ["cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant"];
    private static readonly string[] RuntimeNames =
        ["Accessibility.dll", "clretwrc.dll", "clrgc.dll", "clrgcexp.dll", "clrjit.dll", "coreclr.dll",
         "createdump.exe", "D3DCompiler_47_cor3.dll", "DirectWriteForwarder.dll", "hostfxr.dll", "hostpolicy.dll",
         "mscordaccore.dll", "mscordbi.dll", "mscorlib.dll", "mscorrc.dll", "netstandard.dll", "PenImc_cor3.dll",
         "ReachFramework.dll", "vcruntime140_cor3.dll", "WindowsBase.dll", "wpfgfx_cor3.dll", "WindowsFormsIntegration.dll"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    private readonly string edition;
    private readonly Version installed = typeof(UpdateCenter).Assembly.GetName().Version ?? new(0, 0, 0);
    private readonly CancellationTokenSource lifetime = new();
    private readonly TextBox bundle = Input(true);
    private readonly TextBox publicKey = Input(true);
    private readonly TextBox fingerprint = Input(false);
    private readonly TextBox result = new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Margin = new(0, 10, 0, 0)
    };
    private readonly StackPanel form = new();
    private readonly ComboBox language = new() { ItemsSource = new[] { "Русский", "English" }, SelectedIndex = 0 };
    private bool english;
    private bool closed;

    internal UpdateCenter(string edition)
    {
        this.edition = ValidEdition(edition) ? edition : throw new ArgumentOutOfRangeException(nameof(edition));
        Width = 965;
        Height = 670;
        MinWidth = 680;
        MinHeight = 490;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        english = UiLanguage.IsEnglish;
        language.SelectedIndex = english ? 1 : 0;
        language.SelectionChanged += (_, _) =>
        {
            english = language.SelectedIndex == 1;
            Render();
        };
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
        };
        Render();
    }

    private string L(string ru, string en) => english ? en : ru;

    private void Render()
    {
        Title = L("Обновления и переносимость", "Updates and portability");
        foreach (var control in new FrameworkElement[] { language, bundle, publicKey, fingerprint, feed })
            if (control.Parent is Panel parent) parent.Children.Remove(control);
        if (Content is DockPanel previous) {
            foreach(var viewer in previous.Children.OfType<ScrollViewer>()) viewer.Content=null;
            previous.Children.Clear();
        }
        form.Children.Clear();
        var root = new DockPanel { Margin = new(12) };
        var scroll=new ScrollViewer { Content=form, VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        DockPanel.SetDock(result,Dock.Bottom);
        result.Height=115;
        result.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
        var header = new DockPanel { Margin = new(0, 0, 0, 9) };
        DockPanel.SetDock(language, Dock.Right);
        header.Children.Add(language);
        header.Children.Add(new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Text = L($"Канал {edition} · установленная версия {installed.ToString(3)}",
                $"Channel {edition} · installed version {installed.ToString(3)}")
        });
        form.Children.Add(header);
        RenderAutomatic();
        var advanced=new StackPanel();
        form.Children.Add(new Expander{ Header=L("Локальная проверка и ручной импорт","Local verification and manual import"), Content=advanced, Margin=new(0,12,0,8) });
        advanced.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8),
            Text = L("Выберите комплект на ПК с файлами manifest.json, manifest.sig и package.zip. " +
                "Укажите открытый PEM-ключ издателя и полученный из доверенного источника SHA-256 отпечаток SPKI. " +
                "Подготовленные ZIP-файлы сохраняются отдельно. Профили остаются в текущей установке.",
                "Select a bundle on a local drive with manifest.json, manifest.sig, and package.zip. " +
                "Supply the publisher's PEM public key and its SHA-256 SPKI fingerprint from a trusted source. " +
                "Prepared ZIP files are saved separately. Profiles stay in the current installation.")
        });
        advanced.Children.Add(Row(L("Комплект выпуска", "Release bundle"), bundle, () => ChooseFolder(bundle)));
        advanced.Children.Add(Row(L("Открытый ключ", "Public key"), publicKey, () => ChooseKey(publicKey)));
        advanced.Children.Add(Row(L("Отпечаток ключа", "Key fingerprint"), fingerprint));
        advanced.Children.Add(Row(L("Каталог HTTPS","HTTPS directory"),feed));
        var actions = new WrapPanel { Margin = new(0, 6, 0, 0) };
        advanced.Children.Add(actions);
        AddAction(actions, L("Проверить выпуск", "Verify release"), () => ReleaseAsync(false));
        AddAction(actions, L("Подготовить ZIP", "Prepare ZIP"), () => ReleaseAsync(true));
        AddAction(actions, L("Проверить компоненты", "Check components"), ComponentsAsync);
        AddAction(actions, L("Создать копию приложения", "Back up application"), BackupAsync);
        AddAction(actions, L("Подготовить возврат", "Prepare rollback"), RollbackAsync);
        AddAction(actions,L("Проверить онлайн","Check online"),()=>OnlineAsync(false));
        AddAction(actions,L("Скачать и проверить","Download and verify"),()=>OnlineAsync(true));
        AddAction(actions,L("Развернуть в новую папку","Install side by side"),InstallCopyAsync);
        root.Children.Add(result);
        root.Children.Add(scroll);
        Content = root;
    }

    private static TextBox Input(bool readOnly) => new()
    {
        IsReadOnly = readOnly, Margin = new(0, 0, 6, 3), MaxLength = readOnly ? 0 : 64
    };

    private FrameworkElement Row(string label, TextBox input, Action? open = null)
    {
        var row = new DockPanel();
        var caption = new Label { Content = label, Target = input, Width = 158 };
        DockPanel.SetDock(caption, Dock.Left);
        row.Children.Add(caption);
        if (open is not null)
        {
            var button = new Button { Content = L("Выбрать", "Browse"), MinWidth = 85, Margin = new(0, 0, 0, 3) };
            button.Click += (_, _) => open();
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
        }
        row.Children.Add(input);
        return row;
    }

    private static void AddAction(Panel actions, string caption, Func<Task> run)
    {
        var button = new Button { Content = caption, Padding = new(7, 4, 7, 4), Margin = new(0, 0, 6, 4) };
        button.Click += async (_, _) => await run();
        actions.Children.Add(button);
    }

    private void ChooseFolder(TextBox target)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = LocalData.Root };
        if (dialog.ShowDialog(this) == true) target.Text = dialog.FolderName;
    }

    private void ChooseKey(TextBox target)
    {
        var dialog = new OpenFileDialog { Filter = "PEM (*.pem)|*.pem", InitialDirectory = LocalData.Root };
        if (dialog.ShowDialog(this) == true) target.Text = dialog.FileName;
    }

    private string? ZipDestination(string suggested)
    {
        var dialog = new SaveFileDialog { FileName = suggested, DefaultExt = ".zip", Filter = "ZIP (*.zip)|*.zip",
            InitialDirectory = LocalData.Root };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private async Task ReleaseAsync(bool prepare)
    {
        string folder = bundle.Text;
        string key = publicKey.Text;
        string pin = fingerprint.Text.Trim();
        if (folder.Length == 0 || key.Length == 0 || !IsHash(pin))
        {
            result.Text = L("Выберите комплект, PEM-ключ и введите 64 знака отпечатка SHA-256.",
                "Select a bundle and PEM key and enter the 64-character SHA-256 fingerprint.");
            return;
        }
        string? destination = prepare ? ZipDestination($"FlintBox-{edition}-update.zip") : null;
        if (prepare && destination is null) return;
        await RunAsync(token =>
        {
            var verified = VerifyRelease(folder, key, pin, edition, installed, destination, token);
            int relation = ParseVersion(verified.Version).CompareTo(new Version(installed.Major, installed.Minor, installed.Build));
            string comparison = relation > 0 ? L("Выпуск новее установленного.", "The release is newer than the installed version.") :
                relation == 0 ? L("Версии совпадают.", "The versions match.") :
                L("Выпуск старее установленного.", "The release predates the installed version.");
            return L($"Проверен выпуск {verified.Version} · {verified.Mode} · {verified.Files.Length} файлов.",
                $"Verified release {verified.Version} · {verified.Mode} · {verified.Files.Length} files.") +
                Environment.NewLine + comparison + Environment.NewLine + L("Источник в подписанном манифесте", "Source in signed manifest") +
                $" · {verified.Source}{Environment.NewLine}{verified.Notes}" +
                (destination is null ? "" : Environment.NewLine + L("Подготовленная копия", "Prepared copy") + $" · {destination}");
        });
    }

    private async Task ComponentsAsync()
    {
        await RunAsync(token =>
        {
            string root = SafePath(AppContext.BaseDirectory);
            string[] names = File.Exists(SafePath(Path.Combine(root, "coreclr.dll"))) ? [.. Required, .. OfflineRequired] : Required;
            if(Directory.Exists(SafePath(Path.Combine(root,"runtime"))))
            {
                var paths=Directory.EnumerateFiles(Path.Combine(root,"runtime"),"*",new EnumerationOptions
                    { RecurseSubdirectories=true,MaxRecursionDepth=5,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint })
                    .Select(path=>Path.GetRelativePath(root,path).Replace('\\','/')).Where(BundledComponent).ToHashSet(StringComparer.Ordinal);
                CheckFrameworks(paths,name=>SmallFile(Path.Combine(root,name),ManifestLimit));
                if(!BundledComplete(paths))throw new InvalidDataException("Incomplete runtime.");
                names=[..names,"runtime/LICENSE.txt","runtime/ThirdPartyNotices.txt"];
            }
            var lines = names.Select(name => $"{name} · " +
                (File.Exists(SafePath(Path.Combine(root, name))) ? L("найден", "present") : L("отсутствует", "missing")));
            var report = string.Join(Environment.NewLine, lines) + Environment.NewLine +
                $"{RuntimeInformation.ProcessArchitecture} · {RuntimeInformation.FrameworkDescription}";
            token.ThrowIfCancellationRequested();
            if (File.Exists(SafePath(Path.Combine(root, "FlintBox.dll"))))
            {
                using var assembly = OpenLocal(Path.Combine(root, "FlintBox.dll"));
                VerifyIdentity(assembly, assembly.Length, installed.ToString(3), edition);
                report += Environment.NewLine + L("Версия и канал сборки совпадают.", "Assembly version and channel match.");
            }
            return report;
        });
    }

    private async Task BackupAsync()
    {
        string? destination = ZipDestination($"FlintBox-{edition}-backup.zip");
        if (destination is null) return;
        await RunAsync(token =>
        {
            SaveBackup(edition, installed, destination, token);
            return L("Защищённая копия файлов приложения сохранена", "Protected application backup saved") + $" · {destination}";
        });
    }

    private string DataReminder() => Environment.NewLine +
        L("До запуска новой копии закройте текущую. Чтобы сохранить профили, задайте FLINTBOX_PUBLIC_DATA равной пути ниже. При переносном режиме скопируйте папку FlintBox.data рядом с новым EXE. Не удаляйте старую папку до проверки.",
          "Close this copy before launching another. To keep profiles, set FLINTBOX_PUBLIC_DATA to the path below. For portable use, copy FlintBox.data next to the new EXE. Keep your old folder until verified.") +
        Environment.NewLine + LocalData.Root;

    private async Task RollbackAsync()
    {
        var dialog = new OpenFileDialog { Filter = "ZIP (*.zip)|*.zip", InitialDirectory = LocalData.Root };
        if (dialog.ShowDialog(this) != true) return;
        string? destination = ZipDestination($"FlintBox-{edition}-rollback.zip");
        if (destination is null) return;
        await RunAsync(token =>
        {
            PrepareRollback(edition, dialog.FileName, destination, token);
            return L("Копия для ручного возврата проверена и подготовлена", "Verified copy prepared for manual rollback") +
                $" · {destination}" + DataReminder();
        });
    }

    private async Task RunAsync(Func<CancellationToken, string> action)
    {
        if (closed || !form.IsEnabled) return;
        form.IsEnabled = false;
        result.Text = L("Локальная проверка…", "Checking local files…");
        try
        {
            var token = lifetime.Token;
            string message = await Task.Run(() => action(token), token);
            if (!closed) result.Text = message;
        }
        catch (OperationCanceledException) when (closed) { }
        catch (CheckException ex)
        {
            if (!closed) result.Text = L(ex.Message, ex.English);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or CryptographicException or ArgumentException or BadImageFormatException or
            System.ComponentModel.Win32Exception or System.Net.Http.HttpRequestException or OperationCanceledException or InvalidOperationException or NotSupportedException)
        {
            if (!closed) result.Text = L("Локальные файлы недоступны, повреждены или не прошли проверку. Проверьте права и место на ПК.",
                "Local files are inaccessible, damaged, or did not pass verification. Check permissions and free space on a local drive.");
        }
        finally { if (!closed) form.IsEnabled = true; }
    }

    private sealed class CheckException(string message, string english) : Exception(message)
    {
        internal string English { get; } = english;
    }

    private sealed record Component(string Name, long Bytes, string Sha256);
    private sealed record Release(int Schema, string Edition, string Version, string Mode,
        string Source, string Notes, long PackageBytes, string PackageSha256, Component[] Files);
    private sealed record Backup(int Schema, string Edition, string Version, string Mode, Component[] Files);

    private static bool ValidEdition(string edition) => edition is "public" or "working";
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string SafePath(string path) => AdminBackup.SafeDestination(path);

    private static FileStream OpenLocal(string path) =>
        new(SafePath(path), FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);

    private static byte[] SmallFile(string path, int max)
    {
        using var input = OpenLocal(path);
        return SmallStream(input, input.Length, max);
    }

    private static byte[] SmallStream(Stream input, long size, int max)
    {
        if (size is <= 0 || size > max) throw new InvalidDataException("Invalid length.");
        byte[] buffer = new byte[(int)size];
        input.ReadExactly(buffer);
        if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing content.");
        return buffer;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool Matches(string? expected, string actual) =>
        IsHash(expected) && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    private static bool VerifySignature(byte[] manifest, byte[] signature, string pem, string trustedFingerprint)
    {
        if (!pem.TrimStart().StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal) || !IsHash(trustedFingerprint))
            return false;
        using var signer = ECDsa.Create();
        signer.ImportFromPem(pem);
        return signer.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7" &&
            Matches(trustedFingerprint, Digest(signer.ExportSubjectPublicKeyInfo())) &&
            signer.VerifyData(manifest, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static Release VerifyRelease(string folder, string pemFile, string pin, string edition, Version current,
        string? destination, CancellationToken token)
    {
        folder = SafePath(folder);
        byte[] manifest = SmallFile(Path.Combine(folder, "manifest.json"), ManifestLimit);
        byte[] signature = SmallFile(Path.Combine(folder, "manifest.sig"), 128);
        string pem = Encoding.UTF8.GetString(SmallFile(pemFile, 8192));
        if (!VerifySignature(manifest, signature, pem, pin))
            throw new CheckException("Подпись или отпечаток ключа не совпали с доверенным источником.",
                "The signature or key fingerprint does not match the trusted source.");
        var release = ReadRelease(manifest, edition);
        string path = SafePath(Path.Combine(folder, "package.zip"));
        using var input = OpenLocal(path);
        if (input.Length != release.PackageBytes ||
            !Matches(release.PackageSha256, HashStream(input, release.PackageBytes, token)))
            throw new CheckException("Размер или SHA-256 пакета отличается от подписанного манифеста.",
                "The package length or SHA-256 differs from the signed manifest.");
        input.Position = 0;
        using (var zip = new ZipArchive(input, ZipArchiveMode.Read, true))
        {
            VerifyEntries(zip, release.Files, token);
            VerifyIdentity(zip.GetEntry("FlintBox.dll")!, release.Version, edition);
        }
        Version published = ParseVersion(release.Version);
        var local = new Version(current.Major, current.Minor, Math.Max(0, current.Build));
        if (destination is not null)
        {
            if (published < local)
                throw new CheckException("Этот выпуск старее установленного. Для возврата используйте локальную копию.",
                    "This release predates the installed version. Use a local backup for rollback.");
            input.Position = 0;
            WritePrepared(destination, input.Length, output => CopyHash(input, output, input.Length, token), token);
        }
        return release;
    }

    private static Release ReadRelease(byte[] manifest, string edition)
    {
        var release = JsonSerializer.Deserialize<Release>(manifest, Json);
        if (release is not { Schema: 1, Notes.Length: <= 12000 } ||
            release.PackageBytes is <= 0 or > PackageLimit || !IsHash(release.PackageSha256))
            throw new InvalidDataException("Invalid release manifest.");
        if (release.Edition != edition)
            throw new CheckException("Выпуск относится к другому каналу.", "The release belongs to another channel.");
        _ = ParseVersion(release.Version);
        if (!ValidSource(release.Source, edition, release.Version))
            throw new CheckException("Ссылка на исходники выпуска имеет неверный формат.",
                "The release source URL has an invalid format.");
        VerifyInventory(release.Files, release.Mode);
        return release;
    }

    private static bool ValidSource(string? source, string edition, string version)
    {
        if (source is not { Length: > 0 and <= 1000 } || !Uri.TryCreate(source, UriKind.Absolute, out var url) ||
            url.Scheme != "https" || url.UserInfo.Length != 0 || !url.IsDefaultPort || url.Fragment.Length != 0 ||
            url.Query.Length != 0) return false;
        if (edition != "public") return true;
        if (!url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !url.AbsolutePath.StartsWith(PublicSource, StringComparison.OrdinalIgnoreCase)) return false;
        string suffix = url.AbsolutePath[PublicSource.Length..];
        return suffix == $"tree/v{version}" || suffix == $"archive/refs/tags/v{version}.zip";
    }

    private static Version ParseVersion(string? value)
    {
        if (!Version.TryParse(value, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != value)
            throw new InvalidDataException("Expected version MAJOR.MINOR.PATCH.");
        return version;
    }

    private static bool BundledComponent(string name)
    {
        if(name is "runtime/LICENSE.txt" or "runtime/ThirdPartyNotices.txt")return true;
        var path=name.Split('/');
        if(path.Length is <5 or >6 || path[0]!="runtime" ||
            !Version.TryParse(path[3],out var runtime) || runtime.Major!=10 ||
            runtime.Build<0 || runtime.Revision>=0 || runtime.ToString(3)!=path[3])return false;
        if(path[1]=="host")return path.Length==5 && path[2]=="fxr" && path[4]=="hostfxr.dll";
        if(path[1]!="shared" || path[2] is not ("Microsoft.NETCore.App" or "Microsoft.WindowsDesktop.App"))return false;
        if(path.Length==6)return RuntimeLocales.Contains(path[4]) && path[5].EndsWith(".resources.dll",StringComparison.Ordinal);
        return path[4]==path[2]+".deps.json" || path[4]==path[2]+".runtimeconfig.json" ||
            path[4] is ".version" or "createdump.exe" || path[4].EndsWith(".dll",StringComparison.Ordinal);
    }

    private static void CheckFrameworks(IEnumerable<string> names, Func<string,byte[]> read)
    {
        var set=names.ToHashSet(StringComparer.Ordinal);
        if(!set.Any(n=>n.StartsWith("runtime/",StringComparison.Ordinal)))return;
        if(!BundledComplete(set))throw new InvalidDataException("Runtime layout incomplete.");
        var version=set.Single(n=>n.StartsWith("runtime/host/",StringComparison.Ordinal)).Split('/')[3];
        foreach(var framework in new[]{"Microsoft.NETCore.App","Microsoft.WindowsDesktop.App"})
        {
            string prefix=$"runtime/shared/{framework}/{version}/";
            using var json=JsonDocument.Parse(read(prefix+framework+".deps.json"));
            var root=json.RootElement;
            if(!root.TryGetProperty("runtimeTarget",out var runtime) ||
               !runtime.TryGetProperty("name",out var name) ||
               name.GetString() is not string key || !key.EndsWith("/win-x64",StringComparison.Ordinal) ||
               !root.TryGetProperty("targets",out var targets) || !targets.TryGetProperty(key,out var target))
                throw new InvalidDataException("Missing runtime target.");
            int managed=0;
            foreach(var library in target.EnumerateObject())
            foreach(string kind in new[]{"runtime","native","resources"})
            {
                if(!library.Value.TryGetProperty(kind,out var files))continue;
                foreach(var asset in files.EnumerateObject())
                {
                    if(!set.Contains(prefix+asset.Name))throw new InvalidDataException("Runtime dependency missing.");
                    if(kind=="runtime")managed++;
                }
            }
            if(managed==0)throw new InvalidDataException("Empty runtime inventory.");
        }
    }

    private static bool BundledComplete(HashSet<string> files)
    {
        var hosts=files.Where(x=>x.StartsWith("runtime/host/",StringComparison.Ordinal)).ToArray();
        if(hosts.Length!=1)return false;
        string v=hosts[0].Split('/')[3];
        return files.Contains("runtime/LICENSE.txt") && files.Contains("runtime/ThirdPartyNotices.txt")
            && new[]{"coreclr.dll","hostpolicy.dll","System.Private.CoreLib.dll","Microsoft.NETCore.App.deps.json"}
                .All(file=>files.Contains($"runtime/shared/Microsoft.NETCore.App/{v}/{file}"))
            && new[]{"PresentationCore.dll","PresentationFramework.dll","WindowsBase.dll","Microsoft.WindowsDesktop.App.deps.json"}
                .All(file=>files.Contains($"runtime/shared/Microsoft.WindowsDesktop.App/{v}/{file}"));
    }

    private static bool OfflineComponent(string name)
    {
        if(name.StartsWith("runtime/",StringComparison.Ordinal))return BundledComponent(name);
        if (RuntimeNames.Contains(name, StringComparer.Ordinal) || OfflineRequired.Contains(name, StringComparer.Ordinal))
            return true;
        if (!name.EndsWith(".dll", StringComparison.Ordinal)) return false;
        string[] parts = name.Split('/');
        if (parts.Length > 2 || parts.Length == 2 &&
            (!parts[1].EndsWith(".resources.dll", StringComparison.Ordinal) ||
                !RuntimeLocales.Contains(parts[0], StringComparer.Ordinal))) return false;
        string file = parts[^1];
        return file.StartsWith("System.", StringComparison.Ordinal) ||
            file.StartsWith("Microsoft.", StringComparison.Ordinal) ||
            file.StartsWith("Presentation", StringComparison.Ordinal) ||
            (parts.Length == 2 && file is "WindowsBase.resources.dll" or "ReachFramework.resources.dll" or
                "WindowsFormsIntegration.resources.dll" or "UIAutomationClient.resources.dll") ||
            file is "UIAutomationClient.dll" or "UIAutomationClientSideProviders.dll" or
                "UIAutomationProvider.dll" or "UIAutomationTypes.dll";
    }

    internal static bool IsProgramFile(string name, string mode) => AllowedName(name,mode);
    private static bool ReleaseDocument(string name) =>
        name is "README.md" or "SECURITY.md" or "USER-GUIDE.ru.md" ||
        System.Text.RegularExpressions.Regex.IsMatch(name,@"\A(?:docs/[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\.md|FlintBox-[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}-Guide\.ru\.pdf)\z");

    private static bool AllowedName(string? name, string mode) =>
        name is { Length: > 0 and <= 132 } && !name.Contains("..", StringComparison.Ordinal) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_') &&
        (ReleaseDocument(name) || Required.Contains(name, StringComparer.Ordinal) || Legal.Contains(name, StringComparer.Ordinal) ||
            (mode == "offline" && OfflineComponent(name)));

    private static void VerifyInventory(Component[]? files, string mode)
    {
        if (mode is not ("portable" or "offline") || files is not { Length: > 0 and <= 2500 })
            throw new InvalidDataException("Invalid inventory.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in files)
        {
            if (file is null || !AllowedName(file.Name, mode) || !names.Add(file.Name) ||
                file.Bytes is < 0 or > FileLimit || !IsHash(file.Sha256))
                throw new InvalidDataException("Unexpected component.");
            total += file.Bytes;
        }
        if (total > PackageLimit || Required.Any(name => !names.Contains(name)) ||
            (mode == "offline" && !BundledComplete(names) && OfflineRequired.Any(name => !names.Contains(name))))
            throw new InvalidDataException("Incomplete inventory.");
    }

    private static void VerifyEntries(ZipArchive zip, Component[] files, CancellationToken token, bool backup = false)
    {
        var entries = zip.Entries.Where(entry => !backup || entry.FullName != Receipt).ToArray();
        if (entries.Length != files.Length) throw new InvalidDataException("Unexpected ZIP contents.");
        CheckFrameworks(entries.Select(e=>e.FullName),name=>{
            var entry=zip.GetEntry(name) ?? throw new InvalidDataException();
            using var input=entry.Open();
            return SmallStream(input,entry.Length,ManifestLimit);
        });
        var expected = files.ToDictionary(file => file.Name, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (!expected.Remove(entry.FullName, out var file) || entry.Length != file.Bytes ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 || (entry.ExternalAttributes & 0x400) != 0)
                throw new InvalidDataException("Unexpected ZIP entry.");
            using var stream = entry.Open();
            if (!Matches(file.Sha256, HashStream(stream, file.Bytes, token)))
                throw new InvalidDataException("Component checksum mismatch.");
        }
    }

    private static void VerifyIdentity(ZipArchiveEntry entry, string version, string edition)
    {
        using var input = entry.Open();
        VerifyIdentity(input, entry.Length, version, edition);
    }

    private static void VerifyIdentity(Stream input, long size, string version, string edition)
    {
        using var contents = new MemoryStream(SmallStream(input, size, 48 * 1024 * 1024), false);
        using var pe = new PEReader(contents);
        if (!pe.HasMetadata) throw new InvalidDataException("Managed assembly required.");
        var metadata = pe.GetMetadataReader();
        if (!metadata.IsAssembly) throw new InvalidDataException("Assembly manifest required.");
        var assembly = metadata.GetAssemblyDefinition();
        if (metadata.GetString(assembly.Name) != "FlintBox" || assembly.Version.ToString(3) != version)
            throw new InvalidDataException("Assembly version mismatch.");
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var member = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (metadata.GetString(type.Namespace) != "System.Reflection" ||
                metadata.GetString(type.Name) != nameof(AssemblyInformationalVersionAttribute)) continue;
            var value = metadata.GetBlobReader(attribute.Value);
            string? information = value.ReadUInt16() == 1 ? value.ReadSerializedString() : null;
            var expected = edition == "public" ? version + "-public" : version;
            if (ValidEdition(edition) && (information == expected || information == expected + "-dev")) return;
            break;
        }
        throw new InvalidDataException("Assembly channel mismatch.");
    }

    private static string HashStream(Stream source, long length, CancellationToken token) =>
        CopyHash(source, null, length, token);

    private static string CopyHash(Stream source, Stream? target, long length, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (count == 0) throw new EndOfStreamException();
            hash.AppendData(buffer, 0, count);
            target?.Write(buffer, 0, count);
            remaining -= count;
        }
        if (source.ReadByte() != -1) throw new InvalidDataException("Unexpected extra bytes.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static byte[] BackupEntropy(string edition) => Encoding.UTF8.GetBytes($"FlintBox/LocalBackup/1/{edition}");

    private static Component[] SaveInventory(ZipArchive zip, IEnumerable<string> names, string root, CancellationToken token)
    {
        var files = new List<Component>();
        foreach (string name in names)
        {
            using var input = OpenLocal(Path.Combine(root, name));
            using var output = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            string digest = CopyHash(input, output, input.Length, token);
            files.Add(new(name, input.Length, digest));
        }
        return files.ToArray();
    }

    private static void SaveBackup(string edition, Version installed, string destination, CancellationToken token)
    {
        string root = SafePath(AppContext.BaseDirectory);
        var bundled=SafePath(Path.Combine(root,"runtime"));
        string mode = Directory.Exists(bundled) || File.Exists(SafePath(Path.Combine(root, "coreclr.dll"))) ? "offline" : "portable";
        var files = Required.Concat(Legal.Where(name => File.Exists(SafePath(Path.Combine(root, name))))).ToList();
        if (mode == "offline")
        {
            if(Directory.Exists(bundled))
            {
                var layout=new EnumerationOptions { RecurseSubdirectories=true, MaxRecursionDepth=5, IgnoreInaccessible=false,
                    AttributesToSkip=FileAttributes.ReparsePoint };
                files.AddRange(Directory.EnumerateFiles(bundled,"*",layout)
                    .Select(path=>Path.GetRelativePath(root,path).Replace('\\','/')).Where(BundledComponent));
            }
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
            files.AddRange(Directory.EnumerateFiles(root, "*.dll", options).Select(path => Path.GetFileName(path)!)
                .Concat(RuntimeNames.Where(name => File.Exists(SafePath(Path.Combine(root, name)))))
                .Where(OfflineComponent).Distinct(StringComparer.Ordinal));
            foreach (string folder in Directory.EnumerateDirectories(root, "*", options))
                files.AddRange(Directory.EnumerateFiles(folder, "*.resources.dll", options)
                    .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Where(OfflineComponent));
        }
        var sizes = files.Select(name => new FileInfo(SafePath(Path.Combine(root, name))).Length).ToArray();
        if (sizes.Any(size => size > FileLimit) || sizes.Sum() > PackageLimit)
            throw new InvalidDataException("Backup size limit.");
        CheckFrameworks(files,name=>SmallFile(Path.Combine(root,name),ManifestLimit));
        WritePrepared(destination, sizes.Sum() + ManifestLimit, output =>
        {
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, true);
            var inventory = SaveInventory(zip, files, root, token);
            VerifyInventory(inventory, mode);
            var metadata = new Backup(1, edition, installed.ToString(3), mode, inventory);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(metadata, Json);
            try
            {
                byte[] cipher = PasswordProtection.Transform(plain, BackupEntropy(edition), true);
                using var record = zip.CreateEntry(Receipt, CompressionLevel.NoCompression).Open();
                record.Write(cipher);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }, token);
    }

    private static void PrepareRollback(string edition, string source, string destination, CancellationToken token)
    {
        using var input = OpenLocal(source);
        if (input.Length is <= 0 or > PackageLimit + ManifestLimit) throw new InvalidDataException("Invalid backup length.");
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
        var receipts = zip.Entries.Where(entry => entry.FullName == Receipt).ToArray();
        if (receipts.Length != 1) throw new InvalidDataException("Missing local backup receipt.");
        using var record = receipts[0].Open();
        byte[] cipher = SmallStream(record, receipts[0].Length, ManifestLimit);
        byte[] plain = PasswordProtection.Transform(cipher, BackupEntropy(edition), false);
        try
        {
            var backup = JsonSerializer.Deserialize<Backup>(plain, Json);
            if (backup is not { Schema: 1 } || backup.Edition != edition)
                throw new InvalidDataException("Backup channel mismatch.");
            VerifyInventory(backup.Files, backup.Mode);
            VerifyEntries(zip, backup.Files, token, true);
            VerifyIdentity(zip.GetEntry("FlintBox.dll")!, backup.Version, edition);
            WritePrepared(destination, backup.Files.Sum(file => file.Bytes) + ManifestLimit, output =>
            {
                using var prepared = new ZipArchive(output, ZipArchiveMode.Create, true);
                foreach (var file in backup.Files)
                {
                    using var original = zip.GetEntry(file.Name)!.Open();
                    using var copy = prepared.CreateEntry(file.Name, CompressionLevel.Fastest).Open();
                    CopyHash(original, copy, file.Bytes, token);
                }
            }, token);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static void WritePrepared(string destination, long estimate, Action<FileStream> write, CancellationToken token)
    {
        string final = SafePath(destination);
        string installedFolder = Path.GetFullPath(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        if (!Path.GetExtension(final).Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
            final.StartsWith(installedFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new CheckException("Выберите ZIP в отдельном каталоге на ПК.", "Choose a ZIP in a separate folder on a local drive.");
        if (File.Exists(final))
            throw new CheckException("Выберите имя нового файла.", "Choose a new file name.");
        if (new DriveInfo(Path.GetPathRoot(final)!).AvailableFreeSpace < estimate)
            throw new CheckException("Недостаточно места для подготовленной копии.", "Insufficient space for the prepared copy.");
        string staging = final + "." + Guid.NewGuid().ToString("N") + ".part";
        bool created = false;
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                created = true;
                write(output);
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staging, SafePath(final));
        }
        finally { if (created && File.Exists(staging)) File.Delete(staging); }
    }

    internal static void CheckOffline()
    {
        CheckOnlineOffline();
        if(!BundledComponent("runtime/host/fxr/10.0.1/hostfxr.dll") ||
            BundledComponent("runtime/shared/other/10.0.1/app.dll") || BundledComplete([]))
            throw new InvalidDataException("Runtime layout mismatch.");
        static void Require(bool good, string description)
        {
            if (!good) throw new InvalidOperationException($"NW09: {description}");
        }

        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is InvalidDataException or CheckException) { return; }
            throw new InvalidOperationException("NW09: expected rejection.");
        }

        using (var appHost = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "FlintBox.exe")))
            Reject(() => VerifyIdentity(appHost, appHost.Length, "2.0.0", "public"));

        byte[] payload = "component"u8.ToArray();
        var files = Required.Select(name => new Component(name, payload.Length, Digest(payload))).ToArray();
        var release = new Release(1, "public", "1.19.0", "portable",
            "https://github.com/geologos07/FlintBox/tree/v1.19.0", "fixture", payload.Length, Digest(payload), files);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(release, Json);
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string pem = publisher.ExportSubjectPublicKeyInfoPem();
        string trusted = Digest(publisher.ExportSubjectPublicKeyInfo());
        byte[] signature = publisher.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        Require(VerifySignature(manifest, signature, pem, trusted) &&
            !VerifySignature(manifest, signature, other.ExportSubjectPublicKeyInfoPem(), trusted), "publisher and trust pin");
        var altered = (byte[])manifest.Clone();
        altered[^2] ^= 1;
        Require(!VerifySignature(altered, signature, pem, trusted), "tampered manifest");
        Require(ReadRelease(manifest, "public").Version == "1.19.0", "matching edition and version");
        Reject(() => ReadRelease(manifest, "working"));
        Require(!ValidSource("https://example.net/tree/v1.19.0", "public", "1.19.0") &&
            !ValidSource(release.Source, "public", "2.0.0"), "release source and tag");
        Reject(() => VerifyInventory([.. files, new("profiles.json", 10, Digest(payload))], "offline"));
        Reject(() => VerifyInventory([.. files, new("../FlintBox.dll", 10, Digest(payload))], "portable"));
        Reject(() => VerifyInventory([.. files, new("FLINTBOX.DLL", 10, Digest(payload))], "portable"));
        Reject(() => VerifyInventory(files, "offline"));
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, true))
        {
            foreach (var file in files)
            {
                using var stream = zip.CreateEntry(file.Name).Open();
                stream.Write(payload);
            }
        }
        archive.Position = 0;
        using var opened = new ZipArchive(archive, ZipArchiveMode.Read);
        VerifyEntries(opened, files, CancellationToken.None);
        CheckRoundTrip();
        CheckFeedOffline();
        CheckAutomaticOffline();
        CheckSwitchOffline();
        Reject(() => VerifyEntries(opened, [files[0] with { Sha256 = new string('0', 64) }, .. files.Skip(1)],
            CancellationToken.None));
    }
}
