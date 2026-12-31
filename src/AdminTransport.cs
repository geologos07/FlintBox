// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace FlintBox;

internal sealed record AdminFile(string Path, bool IsDirectory, long? Bytes);
internal sealed record AdminListing(IReadOnlyList<AdminFile> Files, bool Limited);

public sealed partial class Router
{
    const string AdminFileScope = """
        scope() {
            case "$1" in
                /tmp|/tmp/*|/etc|/etc/*|/root|/root/*|/usr/local|/usr/local/*) test "$2" = read ;;
                /mnt/*|/media/*)
                    awk -v p="$1" '$1 ~ /^\/dev\// && $2 ~ /^\/(mnt|media)\// &&
                        (p==$2 || index(p,$2 "/")==1) {ok=1} END{exit !ok}' /proc/mounts ;;
                *) return 1 ;;
            esac
        }
        resolve() {
            resolved=$(readlink -f "$1") && scope "$resolved" "$2"
        }
        """;

    internal static string AdminQuote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    internal static string AdminPath(string path)
    {
        if (path.Length is < 2 or > 1024 || path[0] != '/' || path.Any(c => char.IsControl(c) || c == '\\') ||
            path[1..].Split('/').Any(s => s is "." or ".." or ""))
            throw new InvalidDataException("Укажите полный путь на роутере без управляющих символов.");
        return path;
    }

    internal static void AdminRequireChanging(bool allowed)
    {
        if (!allowed) throw new InvalidOperationException("Для изменения требуется отдельное разрешение.");
    }

    static async Task<T> AdminRun<T>(Profile profile, string? password, string command, TimeSpan limit,
        Func<Router, CancellationToken, Task<T>> read, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(limit);
        var (session, result) = await Connect(profile, password, cts.Token, null, null, read, command);
        using (session) return result;
    }

    private async Task AdminExit(CancellationToken token)
    {
        await process.WaitForExitAsync(token);
        if (process.ExitCode == 255) throw await ReadSshError(token);
        if (process.ExitCode != 0)
            throw new IOException("Роутер отклонил команду. Проверьте права, доступность пути и свободное место.");
    }

    static string AdminShell(string script) => "sh -c " + AdminQuote("set -eu\nexport LC_ALL=C\n" + script);

    static async Task<byte[]> AdminRead(Stream input, int maxBytes, CancellationToken token)
    {
        using var output = new MemoryStream();
        await AdminCopy(input, output, maxBytes, token);
        return output.ToArray();
    }

    static async Task AdminCopy(Stream input, Stream output, long maxBytes, CancellationToken token)
    {
        var buffer = new byte[65536];
        long length = 0;
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer, token)) != 0)
            {
                length += count;
                if (length > maxBytes) throw new IOException("Данные превысили допустимый объём.");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    internal static Task<string> AdminConsole(Profile profile, string? password, string command, bool allowed,
        CancellationToken token)
    {
        AdminRequireChanging(allowed);
        if (string.IsNullOrWhiteSpace(command) || command.Length > 16384 || command.Contains('\0'))
            throw new ArgumentException("Введите команду до 16 384 символов.");
        return AdminRun(profile, password, "sh -s 2>&1", TimeSpan.FromMinutes(2), async (ssh, ct) =>
        {
            await ssh.process.StandardInput.WriteLineAsync(command.AsMemory(), ct);
            ssh.process.StandardInput.Close();
            byte[] output = await AdminRead(ssh.process.StandardOutput.BaseStream, 512 * 1024, ct);
            await ssh.process.WaitForExitAsync(ct);
            if (ssh.process.ExitCode == 255) throw await ssh.ReadSshError(ct);
            return Encoding.UTF8.GetString(output) + $"\nКод завершения команды {ssh.process.ExitCode}.";
        }, token);
    }

    internal static async Task AdminInteractive(Profile profile, string? password, ChannelReader<string> input,
        Action<string> display, bool allowed, CancellationToken token)
    {
        AdminRequireChanging(allowed);
        await AdminRun(profile, password, "ENV= sh -i 2>&1", TimeSpan.FromHours(2), async (ssh, ct) =>
        {
            using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
            async Task SendCommands()
            {
                await foreach (string command in input.ReadAllAsync(running.Token))
                {
                    if (command.Length > 16384 || command.Contains('\0')) continue;
                    await ssh.process.StandardInput.WriteLineAsync(command.AsMemory(), running.Token);
                    await ssh.process.StandardInput.FlushAsync(running.Token);
                }
                ssh.process.StandardInput.Close();
            }
            var sending = SendCommands();
            try
            {
                var buffer = new char[2048];
                int count;
                while ((count = await ssh.process.StandardOutput.ReadAsync(buffer, ct)) > 0)
                    display(new string(buffer, 0, count));
                await ssh.process.WaitForExitAsync(ct);
                if (ssh.process.ExitCode == 255) throw await ssh.ReadSshError(ct);
                display($"\nКод завершения SSH-сеанса {ssh.process.ExitCode}.\n");
            }
            finally
            {
                running.Cancel();
                try { await sending; }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            }
            return true;
        }, token);
    }

    internal static Task<AdminListing> AdminFiles(Profile profile, string? password, string path, string? query,
        CancellationToken token)
    {
        var directory = AdminQuote(AdminPath(path));
        if (query is { Length: > 128 } || query?.Any(char.IsControl) == true)
            throw new ArgumentException("Строка поиска слишком длинная.");
        string list = string.IsNullOrEmpty(query)
            ? """find "$resolved" -maxdepth 1 -mindepth 1 -xdev -print0"""
            : """find "$resolved" -maxdepth 10 -mindepth 1 -xdev -print0""";
        string search = query is { Length: > 0 } ? AdminQuote(query) : "''";
        string script = AdminFileScope + "\n" + $$"""
            resolve {{directory}} read
            test -d "$resolved" -a -r "$resolved"
            if cd "$resolved"; then
                {{list}} | (
                    count=0
                    while IFS= read -r -d '' item; do
                        test -L "$item" && continue
                        case "${item##*/}" in *{{search}}*) ;; *) continue ;; esac
                        if [ -d "$item" ]; then
                            printf 'D\0%s\0\0' "$item"
                        elif [ -f "$item" ]; then
                            size=$(ls -ldn "$item" | awk 'NR==1 && $5 ~ /^[0-9]+$/ {print $5}')
                            printf 'F\0%s\0%s\0' "$item" "$size"
                        else continue
                        fi
                        count=$((count+1))
                        if [ "$count" = 500 ]; then printf '!\0'; exit; fi
                    done
                )
            fi
            """;
        return AdminRun(profile, password, AdminShell(script), TimeSpan.FromSeconds(20), async (ssh, ct) =>
        {
            ssh.process.StandardInput.Close();
            byte[] output = await AdminRead(ssh.process.StandardOutput.BaseStream, 800 * 1024, ct);
            await ssh.AdminExit(ct);
            return AdminParseFiles(Encoding.UTF8.GetString(output));
        }, token);
    }

    internal static AdminListing AdminParseFiles(string output)
    {
        var fields = output.Split('\0');
        var items = new List<AdminFile>();
        bool limited = false;
        int i = 0;
        while (i < fields.Length - 1)
        {
            if (fields[i] == "!" && i == fields.Length - 2)
            {
                limited = true;
                break;
            }
            if (items.Count >= 500 || i + 2 >= fields.Length - 1 || fields[i] is not ("D" or "F"))
                throw new InvalidDataException("Роутер вернул неполный список файлов.");
            string path = fields[i + 1];
            if (!path.Any(char.IsControl) && !path.Contains('\\') && !path.Contains('\uFFFD'))
            {
                items.Add(new AdminFile(AdminPath(path), fields[i] == "D",
                    long.TryParse(fields[i + 2], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null));
            }
            i += 3;
        }
        return new AdminListing(items, limited);
    }

    internal static Task<IReadOnlyList<AdminFile>> AdminMounts(Profile profile, string? password,
        CancellationToken token)
    {
        const string script = """
            awk '$1 ~ /^\/dev\// && $2 ~ /^\/(mnt|media|tmp\/mountd)\// && $2 !~ /[\\]/ {print $2}' /proc/mounts
            """;
        return AdminRun<IReadOnlyList<AdminFile>>(profile, password, AdminShell(script), TimeSpan.FromSeconds(15), async (ssh, ct) =>
        {
            ssh.process.StandardInput.Close();
            var bytes = await AdminRead(ssh.process.StandardOutput.BaseStream, 65536, ct);
            await ssh.AdminExit(ct);
            return Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal)
                .Select(path => new AdminFile(AdminPath(path), true, null)).ToArray();
        }, token);
    }

    internal static Task AdminDownload(Profile profile, string? password, string remote, Stream output,
        long limit, CancellationToken token)
    {
        string path = AdminQuote(AdminPath(remote));
        string script = AdminFileScope + $"\nresolve {path} read\ntest -f \"$resolved\"\nexec cat \"$resolved\"";
        return AdminRun(profile, password, AdminShell(script), TimeSpan.FromHours(2), async (ssh, ct) =>
        {
            ssh.process.StandardInput.Close();
            await AdminCopy(ssh.process.StandardOutput.BaseStream, output, limit, ct);
            await ssh.AdminExit(ct);
            return true;
        }, token);
    }

    internal static async Task AdminUpload(Profile profile, string? password, Stream file, string destination,
        bool allowed, CancellationToken token)
    {
        AdminRequireChanging(allowed);
        string path = AdminPath(destination);
        string parent = AdminQuote(path[..path.LastIndexOf('/')]);
        string name = AdminQuote(path[(path.LastIndexOf('/') + 1)..]);
        string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
        file.Position = 0;
        string script = AdminFileScope + "\n" + $$"""
            resolve {{parent}} write
            test -d "$resolved"
            dest="$resolved"/{{name}}
            test ! -e "$dest" -a ! -L "$dest"
            umask 077
            staging=$(mktemp "$resolved/.flintbox.XXXXXXXX")
            trap 'rm -f "$staging"' EXIT
            trap 'exit 1' HUP INT TERM
            cat >"$staging"
            test "$(sha256sum <"$staging" | cut -d' ' -f1)" = {{digest}}
            mv -n "$staging" "$dest"
            test ! -e "$staging"
            """;
        await AdminRun(profile, password, AdminShell(script), TimeSpan.FromHours(2), async (ssh, ct) =>
        {
            await AdminCopy(file, ssh.process.StandardInput.BaseStream, file.Length, ct);
            ssh.process.StandardInput.Close();
            await ssh.AdminExit(ct);
            return true;
        }, token);
    }
}
