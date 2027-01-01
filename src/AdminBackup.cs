// SPDX-License-Identifier: MPL-2.0
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record AdminDevice(string Board, string Firmware, bool Sysupgrade, bool Busy)
{
    internal bool IsFlint2 => Board == GlProfile.Flint.Board;
    internal bool CanRestore => GlProfile.Identify(Board, Firmware) == GlProfile.Flint;
}

internal sealed record AdminBackupEntry(string Name, UnixFileMode Mode, byte[] Contents);

internal sealed record AdminBackupContents(AdminDevice Device, IReadOnlyList<AdminBackupEntry> Files, int Skipped = 0)
    : IDisposable
{
    public void Dispose()
    {
        foreach (var file in Files) CryptographicOperations.ZeroMemory(file.Contents);
    }

    internal static string? Group(string name) => name switch
    {
        "etc/glversion" or "device.board" or "packages.lst" => "Сведения о системе",
        "etc/config/network" or "etc/config/dhcp" or "etc/config/wireless" => "Сеть, DHCP и Wi-Fi",
        "etc/config/firewall" or "etc/firewall.user" or "etc/nftables.conf" => "Firewall, NAT и nftables",
        "etc/dropbear/authorized_keys" => "Ключи доступа SSH",
        "etc/crontabs/root" or "etc/rc.local" or "etc/sysupgrade.conf" => "Сценарии запуска и cron",
        _ when Regex.IsMatch(name, @"\Aetc/config/[A-Za-z0-9_-]+\z") => "Другие настройки UCI",
        _ when Regex.IsMatch(name, @"\A(?:etc/(?:hotplug\.d|nftables\.d)|usr/(?:local/)?bin|root)/[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*\z") => "Пользовательские сценарии",
        _ => null
    };

    internal static bool Selectable(string name) => Group(name) is "Сеть, DHCP и Wi-Fi" or "Firewall, NAT и nftables" or
        "Ключи доступа SSH" or "Сценарии запуска и cron" or "Другие настройки UCI" or "Пользовательские сценарии";
}

internal static class AdminBackup
{
    internal const int Limit = 340 * 1024 * 1024;
    static readonly byte[] Magic = "FBX-ADMIN-1\n"u8.ToArray();
    static byte[] Entropy(Profile profile) => Encoding.UTF8.GetBytes("FlintBox/Administration/v1\n" + Router.DeviceId(profile));

    internal static string SafeDestination(string path)
    {
        path = Path.GetFullPath(path);
        if (!path.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Сохраняйте файлы FlintBox на диске D:.");
        for (string? item = path; item is not null; item = Path.GetDirectoryName(item))
        {
            if (Path.Exists(item) && (File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Выберите обычный каталог на диске D:.");
        }
        return path;
    }

    internal static void Save(Profile profile, string path, byte[] archive)
    {
        using (ReadTar(archive)) { }
        byte[] cipher = PasswordProtection.Transform(archive, Entropy(profile), true);
        try
        {
            path = SafeDestination(path);
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(Magic);
                    file.Write(cipher);
                    file.Flush(true);
                }
                File.Move(staging, path);
            }
            finally
            {
                if (File.Exists(staging)) File.Delete(staging);
            }
        }
        finally { CryptographicOperations.ZeroMemory(cipher); }
    }

    internal static AdminBackupContents Open(Profile profile, string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < Magic.Length + 1 || info.Length > Limit + 1024 * 1024)
            throw new InvalidDataException("Некорректный размер резервной копии.");
        var cipher = File.ReadAllBytes(path);
        byte[]? plain = null;
        try
        {
            if (!cipher.AsSpan().StartsWith(Magic)) throw new InvalidDataException("Неизвестный формат копии FlintBox.");
            plain = PasswordProtection.Transform(cipher[Magic.Length..], Entropy(profile), false);
            return ReadTar(plain, allowLegacy: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cipher);
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static void CheckOffline()
    {
        static byte[] Sample(string extra)
        {
            using var buffer = new MemoryStream();
            using (var stream = new GZipStream(buffer, CompressionMode.Compress, true))
            using (var writer = new TarWriter(stream))
            {
                foreach (string key in new[] { "device.board", "etc/glversion", extra, "etc/config/network", "packages.lst" })
                {
                    using var data = new MemoryStream("test"u8.ToArray());
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, key) { DataStream = data });
                }
            }
            return buffer.ToArray();
        }
        var previous = Sample("etc/flint-sample/data");
        using var safe = ReadTar(previous, allowLegacy: true);
        if (safe.Skipped != 1 || safe.Files.Count != 4 || safe.Files.Any(x => x.Name.Contains("sample")))
            throw new InvalidOperationException("Ошибка разбора копии с дополнительными файлами.");
        foreach (var (archive, legacy) in new[] { (previous, false), (Sample("etc/flint-test/../data"), true),
            (Sample("etc/unexpected"), true), (Sample("packages.lst"), true) })
        {
            try { using var unexpected = ReadTar(archive, legacy); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Принята неподдерживаемая копия.");
        }
    }

    internal static AdminBackupContents ReadTar(byte[] archive, bool allowLegacy = false)
    {
        using var buffer = new MemoryStream(archive, false);
        using var stream = new GZipStream(buffer, CompressionMode.Decompress);
        using var reader = new TarReader(stream);
        var files = new List<AdminBackupEntry>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        int skipped = 0, entries = 0;
        long bytes = 0;
        try
        {
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) is not null)
            {
                string path = entry.Name;
                bool legacy = allowLegacy && path.Length <= 512 &&
                    Regex.IsMatch(path, @"\Aetc/(?:init\.d/)?flint-[a-z0-9-]+(?:/[A-Za-z0-9_.-]+)*/?\z") &&
                    !path.Split('/').Any(s => s is "." or "..");
                if (++entries > 1000) throw new InvalidDataException("Слишком много записей в копии.");
                if (legacy && entry.EntryType == TarEntryType.Directory && entry.Length == 0) continue;
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                    !Regex.IsMatch(path, @"\A[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*\z") ||
                    path.Split('/').Any(s => s is "." or "..") || !names.Add(path) ||
                    (!legacy && AdminBackupContents.Group(path) is null) ||
                    entry.Length is < 0 or > 160 * 1024 * 1024 || (bytes += entry.Length) > Limit ||
                    (entry.Length > 0 && entry.DataStream is null))
                    throw new InvalidDataException("Копия содержит неожиданный или повреждённый элемент.");
                if (legacy) { skipped++; continue; }
                var data = new byte[entry.Length];
                files.Add(new AdminBackupEntry(path, entry.Mode & (UnixFileMode)511, data));
                entry.DataStream?.ReadExactly(data);
            }
            int padding = 0;
            int trailing;
            while ((trailing = stream.ReadByte()) != -1)
            {
                if (trailing != 0 || ++padding > 10240)
                    throw new InvalidDataException("После копии обнаружены лишние данные.");
            }
            string Value(string key)
            {
                var found = files.SingleOrDefault(f => f.Name == key);
                if (found is null || found.Contents.Length > 128) throw new InvalidDataException("Копия не содержит идентификацию устройства.");
                return Encoding.UTF8.GetString(found.Contents).Trim();
            }
            if (!files.Any(file => file.Name == "etc/config/network") ||
                !files.Any(file => file.Name == "packages.lst"))
                throw new InvalidDataException("В копии нет параметров сети или списка пакетов.");
            return new(new AdminDevice(Value("device.board"), Value("etc/glversion"), false, false), files, skipped);
        }
        catch
        {
            foreach (var entry in files) CryptographicOperations.ZeroMemory(entry.Contents);
            throw;
        }
    }
}

public sealed partial class Router
{
    internal const string AdminBusyCheck = """
        test_maintenance_idle() {
            for entry in /etc/init.d/flint-* /etc/flint-* /tmp/sysupgrade*; do
                if [ -e "$entry" ] || [ -L "$entry" ]; then return 1; fi
            done
            return 0
        }
        """;

    const string AdminDeviceStatus = AdminBusyCheck + "\n" + """
        board=$(cat /tmp/sysinfo/board_name)
        firmware=$(cat /etc/glversion)
        printf '%s\n%s\n' "$board" "$firmware"
        if command -v sysupgrade >/dev/null; then echo yes; else echo no; fi
        if test_maintenance_idle; then echo idle; else echo busy; fi
        """;

    internal static Task<AdminDevice> AdminStatus(Profile profile, string? password, CancellationToken token) =>
        AdminRun(profile, password, AdminShell(AdminDeviceStatus), TimeSpan.FromSeconds(15), async (ssh, ct) =>
        {
            ssh.process.StandardInput.Close();
            var raw = await AdminRead(ssh.process.StandardOutput.BaseStream, 4096, ct);
            await ssh.AdminExit(ct);
            string[] lines = Encoding.UTF8.GetString(raw).TrimEnd().Split('\n');
            if (lines.Length != 4 || lines.Any(line => line.Length > 128 || line.Any(char.IsControl)))
                throw new InvalidDataException("Не удалось определить состояние роутера.");
            return new AdminDevice(lines[0], lines[1], lines[2] == "yes", lines[3] != "idle");
        }, token);

    const string AdminCaptureScript = """
        cd /
        board=$(cat /tmp/sysinfo/board_name)
        [ "$board" = glinet,gl-mt6000 ] && [ "$(cat /etc/glversion)" = 4.11.5 ] &&
            [ "$(id -u)" = 0 ] || exit 1
        packages=$(opkg list-installed)
        printf '%s\0%s\0' "$board" "$packages"
        set -- etc/glversion etc/config/network
        test -f etc/glversion -a ! -L etc/glversion -a -f etc/config/network -a ! -L etc/config/network
        for file in etc/config/* etc/firewall.user etc/nftables.conf etc/crontabs/root etc/rc.local \
            etc/dropbear/authorized_keys etc/sysupgrade.conf; do
            case "$file" in etc/config/network) continue ;; esac
            if [ -f "$file" ] && [ ! -L "$file" ]; then set -- "$@" "$file"; fi
        done
        if [ -f etc/sysupgrade.conf ]; then
            while IFS= read -r entry || [ -n "$entry" ]; do
                case "$entry" in
                    /root/*|/usr/bin/*|/usr/local/bin/*|/etc/hotplug.d/*|/etc/nftables.d/*) ;;
                    *) continue ;;
                esac
                case "$entry" in
                    *[!A-Za-z0-9_./-]*|*/../*|*/./*|*//*|*/..|*/.) continue ;;
                esac
                test -f "$entry" -a ! -L "$entry" || continue
                test "$(readlink -f "$entry")" = "$entry" || continue
                file=${entry#/}
                duplicate=false
                for existing do
                    if [ "$existing" = "$file" ]; then duplicate=true; break; fi
                done
                "$duplicate" || set -- "$@" "$file"
            done <etc/sysupgrade.conf
        fi
        nice -n 19 tar -czf - "$@"
        """;

    internal static Task<byte[]> AdminCapture(Profile profile, string? password, CancellationToken token) =>
        AdminRun(profile, password, AdminShell(AdminCaptureScript), TimeSpan.FromMinutes(6), async (ssh, ct) =>
        {
            ssh.process.StandardInput.Close();
            byte[] body = await AdminRead(ssh.process.StandardOutput.BaseStream, AdminBackup.Limit, ct);
            try
            {
                await ssh.AdminExit(ct);
                int board = Array.IndexOf(body, (byte)0, 0, Math.Min(129, body.Length));
                if (board <= 0 || board + 1 == body.Length) throw new InvalidDataException();
                int packages = Array.IndexOf(body, (byte)0, board + 1, Math.Min(1024 * 1024, body.Length - board - 1));
                if (packages <= board + 1 || packages + 1 == body.Length) throw new InvalidDataException();
                using var output = new MemoryStream();
                using (var compression = new GZipStream(output, CompressionLevel.Fastest, true))
                using (var writer = new TarWriter(compression, true))
                {
                    using var original = new MemoryStream(body, packages + 1, body.Length - packages - 1);
                    using var inflated = new GZipStream(original, CompressionMode.Decompress);
                    using var reader = new TarReader(inflated);
                    writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "device.board")
                        { DataStream = new MemoryStream(body, 0, board) });
                    writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "packages.lst")
                        { DataStream = new MemoryStream(body, board + 1, packages - board - 1) });
                    TarEntry? entry;
                    long bytes = 0;
                    int count = 0;
                    while ((entry = reader.GetNextEntry()) is not null)
                    {
                        if (++count > 1000 || (bytes += entry.Length) > AdminBackup.Limit ||
                            entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                            throw new InvalidDataException("Роутер вернул неподдерживаемый резервный архив.");
                        if (entry.Length is < 0 or > 160 * 1024 * 1024 || (entry.Length != 0 && entry.DataStream is null))
                            throw new InvalidDataException("Недопустимый размер файла в копии.");
                        // Both gzip streams are non-seekable. Buffer only the bounded current entry.
                        byte[] payload = new byte[entry.Length];
                        try
                        {
                            entry.DataStream?.ReadExactly(payload);
                            using var data = new MemoryStream(payload, writable: false);
                            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entry.Name)
                                { Mode = entry.Mode, ModificationTime = entry.ModificationTime, DataStream = data });
                        }
                        finally { CryptographicOperations.ZeroMemory(payload); }
                    }
                }
                return output.ToArray();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(body);
            }
        }, token);

    internal static async Task AdminRestoreSelected(Profile profile, string? password, AdminBackupContents backup,
        IReadOnlyList<AdminBackupEntry> selected, bool allowed, CancellationToken token)
    {
        AdminRequireChanging(allowed);
        if (selected.Count == 0 || !backup.Device.CanRestore || selected.Any(file =>
            !AdminBackupContents.Selectable(file.Name) || !backup.Files.Contains(file)))
            throw new InvalidDataException("Выберите поддерживаемые компоненты той же установки.");
        var device = await AdminStatus(profile, password, token);
        if (!device.CanRestore || device.Busy || device.Firmware != backup.Device.Firmware)
            throw new InvalidOperationException("Проверьте модель и версию прошивки. Восстановление блокируется, если обнаружены файлы дополнительных служб Flint или обновления системы.");
        foreach (var file in selected)
        {
            token.ThrowIfCancellationRequested();
            string path = "/" + file.Name;
            string digest = Convert.ToHexStringLower(SHA256.HashData(file.Contents));
            string script = AdminBusyCheck + "\n" + $$"""
                test "$(id -u)" = 0
                test "$(cat /tmp/sysinfo/board_name)" = glinet,gl-mt6000
                test "$(cat /etc/glversion)" = {{AdminQuote(device.Firmware)}}
                test_maintenance_idle
                path={{AdminQuote(path)}}
                parent=${path%/*}
                test "$(readlink -f "$parent")" = "$parent"
                test ! -L "$path"
                test ! -e "$path" || test -f "$path"
                umask 077
                stage=$(mktemp "$parent/.flintbox.XXXXXXXX")
                trap 'rm -f "$stage"' EXIT
                trap 'exit 1' HUP INT TERM
                cat >"$stage"
                test "$(sha256sum <"$stage" | cut -d' ' -f1)" = {{digest}}
                chmod {{Convert.ToString((int)file.Mode, 8)}} "$stage"
                mv -f "$stage" "$path"
                test "$(sha256sum <"$path" | cut -d' ' -f1)" = {{digest}}
                """;
            await AdminRun(profile, password, AdminShell(script), TimeSpan.FromSeconds(35), async (ssh, ct) =>
            {
                await ssh.process.StandardInput.BaseStream.WriteAsync(file.Contents, ct);
                ssh.process.StandardInput.Close();
                await ssh.AdminExit(ct);
                return true;
            }, token);
        }
    }
}
