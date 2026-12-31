// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;

namespace FlintBox;

internal sealed record AdminFirmwareImage(Version Version, string Stage, Uri Url, string Hash, long Bytes,
    long Build)
{
    public override string ToString() => $"GL {Version} · {Stage} · {Path.GetFileName(Url.AbsolutePath)}";
}

internal sealed record AdminFirmwareCheck(string Name, bool Confirmed);

internal static class AdminFirmware
{
    internal const long MaxImageBytes = 256L * 1024 * 1024;
    internal static readonly Uri Index = new("https://firmware-api.gl-inet.com/cloud-api/model/info?model=mt6000");
    static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    }) { Timeout = TimeSpan.FromSeconds(35) };
    internal static IReadOnlyList<AdminFirmwareImage> Parse(JsonElement document)
    {
        if (!document.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Каталог GL.iNet вернул неподдерживаемый ответ.");
        var result = new List<AdminFirmwareImage>();
        foreach (var item in info.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string stage = Text(item, "stage");
            string versionText = Text(item, "version");
            string hash = Text(item, "sha256");
            if (stage is not ("RELEASE" or "TESTING" or "BETA" or "SNAPSHOT") ||
                !Regex.IsMatch(versionText, @"\A[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\z") ||
                !Version.TryParse(versionText, out var version) ||
                !Regex.IsMatch(hash, @"\A[0-9a-fA-F]{64}\z") ||
                !Uri.TryCreate(Text(item, "link"), UriKind.Absolute, out var uri) || !Allowed(uri, stage))
                continue;
            long size = Number(item, "size");
            if (size < 0 || size > MaxImageBytes) continue;
            result.Add(new AdminFirmwareImage(version, stage, uri, hash.ToLowerInvariant(), size, Number(item, "compile_time")));
        }
        return result.Distinct().OrderByDescending(image => image.Version).ThenByDescending(image => image.Build).ToArray();
    }

    static string Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    static long Number(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n)
            ? n : long.TryParse(Text(item, key), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out n) ? n : 0;

    static bool Allowed(Uri uri, string stage)
    {
        string channel = stage.ToLowerInvariant();
        return uri.Scheme == "https" && uri.IdnHost == "fw.gl-inet.com" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            Regex.IsMatch(uri.AbsolutePath,
                @"\A/firmware/mt6000/" + channel + @"/(?:openwrt-)?mt6000[-_][a-zA-Z0-9._-]+\.(?:bin|tar)\z");
    }

    internal static async Task<IReadOnlyList<AdminFirmwareImage>> Catalog(CancellationToken token)
    {
        using var response = await Http.GetAsync(Index, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var time = CancellationTokenSource.CreateLinkedTokenSource(token);
        time.CancelAfter(TimeSpan.FromSeconds(25));
        using var input = await response.Content.ReadAsStreamAsync(time.Token);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        while ((count = await input.ReadAsync(buffer, time.Token)) != 0)
        {
            if (output.Length + count > 1024 * 1024) throw new InvalidDataException("Каталог GL.iNet слишком большой.");
            await output.WriteAsync(buffer.AsMemory(0, count), time.Token);
        }
        output.Position = 0;
        using var json = await JsonDocument.ParseAsync(output, cancellationToken: time.Token);
        return Parse(json.RootElement);
    }

    internal static async Task Verify(AdminFirmwareImage image, Stream file, CancellationToken token)
    {
        if (file.Length <= 0 || file.Length > MaxImageBytes || (image.Bytes > 0 && file.Length != image.Bytes))
            throw new InvalidDataException("Размер образа отличается от каталога GL.iNet.");
        file.Position = 0;
        string real = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
        if (!string.Equals(real, image.Hash, StringComparison.Ordinal))
            throw new InvalidDataException("SHA-256 образа отличается от каталога GL.iNet.");
        file.Position = 0;
    }

    internal static async Task Download(AdminFirmwareImage image, string destination, CancellationToken token)
    {
        if (!Allowed(image.Url, image.Stage)) throw new InvalidDataException("Источник образа не соответствует каталогу GL.iNet.");
        destination = AdminBackup.SafeDestination(destination);
        string staging = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var response = await Http.GetAsync(image.Url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            using var time = CancellationTokenSource.CreateLinkedTokenSource(token);
            time.CancelAfter(TimeSpan.FromMinutes(8));
            await using var input = await response.Content.ReadAsStreamAsync(time.Token);
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await input.ReadAsync(buffer, time.Token)) != 0)
                {
                    if (file.Length + count > MaxImageBytes || (image.Bytes > 0 && file.Length + count > image.Bytes))
                        throw new InvalidDataException("Загрузка превысила ожидаемый размер образа.");
                    await file.WriteAsync(buffer.AsMemory(0, count), time.Token);
                }
                await Verify(image, file, time.Token);
            }
            File.Move(staging, destination);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    internal static string InstallState(AdminDevice? device, AdminFirmwareImage? image)
    {
        if (device is null || image is null) return "Получите сведения о Flint и выберите образ.";
        if (!device.IsFlint2) return "Не удалось подтвердить модель Flint 2.";
        if (!Version.TryParse(device.Firmware, out var installed)) return "Текущая версия прошивки неизвестна.";
        return image.Version <= installed ? "Установлена та же или более новая версия прошивки." :
            $"Установлена {installed}. Доступна {image.Version}. Перед обновлением сохраните настройки.";
    }

    internal static IReadOnlyList<string> Compare(AdminBackupContents previous, AdminBackupContents current)
    {
        var after = current.Files.ToDictionary(file => file.Name, StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var old in previous.Files.Where(file => file.Name is not ("etc/glversion" or "device.board" or "packages.lst")))
        {
            if (!after.TryGetValue(old.Name, out var newer)) result.Add("Отсутствует " + old.Name);
            else if (!old.Contents.AsSpan().SequenceEqual(newer.Contents)) result.Add("Изменён " + old.Name);
        }
        static Dictionary<string, string> Packages(AdminBackupContents backup)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in Encoding.UTF8.GetString(backup.Files.Single(file => file.Name == "packages.lst").Contents).Split('\n'))
            {
                var match = Regex.Match(line, @"\A([a-zA-Z0-9_.+-]+) - ([a-zA-Z0-9_.+~:-]+)\z");
                if (match.Success) result[match.Groups[1].Value] = match.Groups[2].Value;
            }
            return result;
        }
        var packages = Packages(current);
        foreach (var old in Packages(previous))
        {
            if (!packages.TryGetValue(old.Key, out string? version)) result.Add("Отсутствует пакет " + old.Key);
            else if (old.Value != version) result.Add("Версия пакета изменилась " + old.Key);
        }
        return result;
    }
}

public sealed partial class Router
{
    const string AdminFirmwareDiagnostics = """
        printf 'boot %s\n' "$(cat /proc/sys/kernel/random/boot_id)"
        report() { label=$1; shift; if "$@" >/dev/null 2>&1; then echo "$label yes"; else echo "$label no"; fi; }
        report route ip -4 route get 192.0.2.1
        if [ "$(ubus call network.interface.wan status | jsonfilter -e '@.up')" = true ]; then echo 'wan yes'; else echo 'wan no'; fi
        report dns pidof dnsmasq
        report dhcp test -s /etc/config/dhcp
        report wifi_2 ssid_radio 2g
        report wifi_5 ssid_radio 5g
        report firewall nft list ruleset
        """;

    internal static Task<(string Boot, IReadOnlyList<AdminFirmwareCheck> Checks)> AdminReadFirmwareReport(
        Profile profile, string? password, CancellationToken token)
    {
        const string helper = """
            ssid_radio() {
                band=$1
                ubus call network.wireless status | jsonfilter -e '@.*.interfaces[*].ifname' | grep -q .
                uci show wireless | grep -Eq "\.band='$band'$"
            }
            """;
        return AdminRun<(string, IReadOnlyList<AdminFirmwareCheck>)>(profile, password,
            AdminShell(helper + "\n" + AdminFirmwareDiagnostics), TimeSpan.FromSeconds(15), async (ssh, ct) =>
            {
                ssh.process.StandardInput.Close();
                var raw = await AdminRead(ssh.process.StandardOutput.BaseStream, 4096, ct);
                await ssh.AdminExit(ct);
                var lines = Encoding.UTF8.GetString(raw).TrimEnd().Split('\n');
                if (lines.Length != 13 || !lines[0].StartsWith("boot ", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(lines[0][5..], "D", out _)) throw new InvalidDataException("Диагностика прошивки неполна.");
                var result = new List<AdminFirmwareCheck>();
                foreach (var line in lines.Skip(1))
                {
                    var fields = line.Split(' ');
                    if (fields.Length != 2 || fields[1] is not ("yes" or "no"))
                        throw new InvalidDataException("Не удалось прочитать результат проверки.");
                    result.Add(new(fields[0], fields[1] == "yes"));
                }
                return (lines[0][5..], result);
            }, token);
    }
}
