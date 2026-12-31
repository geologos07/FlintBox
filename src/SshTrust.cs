// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace FlintBox;

internal sealed class SshLoginRejected(string message) : IOException(message);

internal enum HostState { Known, Unknown, Changed }

internal sealed record HostInspection(string Endpoint, string Key, HostState State, string? PreviousFingerprint)
{
    internal string Fingerprint => SshTrust.Fingerprint(Key);
    internal string Algorithm => Key.Split(' ')[0];

    internal Profile Apply(Profile p, bool remember)
    {
        if (SshTrust.DisplayEndpoint(p) != Endpoint || !LanHostPin.Valid(Key))
            throw new IOException("Адрес или порт изменился. Проверьте SSH заново.");
        if (State == HostState.Known) return p.SessionHostKey == null && p.PinnedHostKey == null
            ? p with { VerifiedHostKey = Key } : p;
        return remember
            ? p with { PinnedHostKey = Key, SessionHostKey = null, VerifiedHostKey = null }
            : p with { SessionHostKey = Key, VerifiedHostKey = null };
    }
}

internal static class SshTrust
{
    // A legacy profile can rely on Windows known_hosts. Resolve that trust once,
    // before using credentials, then bind every poll to the exact key for this session.
    internal static async Task<AccessPointProfile> PreparePointAsync(AccessPointProfile point, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var p = point.Connection;
        if ((p.SessionHostKey ?? p.PinnedHostKey ?? p.VerifiedHostKey) is not null) return point;
        var inspection = await InspectAsync(p, point.HostKeyAlias, token).ConfigureAwait(false);
        if (inspection.State != HostState.Known)
            throw new SshLoginRejected("Ключ точки требует проверки. Сверьте отпечаток в разделе «Подключение».");
        return point with { Connection = inspection.Apply(p, false) };
    }

    internal static IOException Failure(string error, bool password)
    {
        string safe = ExplainFailure(error, password);
        string[] manual = ["host key", "remote host identification", "permission denied", "authentication failed",
            "no more authentication", "load key", "bad permissions", "unable to negotiate", "no matching"];
        return manual.Any(marker => error.Contains(marker, StringComparison.OrdinalIgnoreCase))
            ? new SshLoginRejected(safe) : new IOException(safe);
    }

    internal static string ExplainFailure(string error, bool password)
    {
        bool Has(string value) => error.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("host key verification") || Has("REMOTE HOST IDENTIFICATION") || Has("host key is known") ||
            Has("revoked host key") || Has("offending ") || Has("host key for"))
            return "Проверка ключа устройства не пройдена. Нажмите «Проверить SSH» и сверьте отпечаток перед повторным входом.";
        if (Has("no matching") || Has("unable to negotiate"))
            return "Нет совместимых алгоритмов SSH. Проверьте версии OpenSSH и службы устройства.";
        if (Has("load key") || Has("bad permissions") || Has("unprotected private key"))
            return "Не удалось открыть закрытый SSH-ключ. Проверьте файл, права и доступность ключа через ssh-agent.";
        if (Has("permission denied") || Has("authentication failed") || Has("no more authentication"))
            return password ? "SSH отклонил вход. Проверьте логин, пароль и разрешение входа по паролю." :
                "SSH отклонил ключ. Проверьте логин, закрытый ключ и доступ для соответствующего открытого ключа.";
        if (Has("connection refused")) return "Устройство отклонило соединение. Проверьте порт и службу SSH.";
        if (Has("timed out") || Has("timeout")) return "Истекло время ожидания SSH. Проверьте доступность устройства.";
        return "Соединение SSH прервано. Проверьте адрес, порт и доступ к сети.";
    }

    internal static string DisplayEndpoint(Profile p) => FormattableString.Invariant($"{p.Address}:{p.Port}");

    internal static string Fingerprint(string key)
    {
        if (!LanHostPin.Valid(key)) throw new IOException("Недопустимый ключ SSH.");
        var blob = Convert.FromBase64String(key.Split(' ')[1]);
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
    }

    internal static HostInspection Compare(Profile p, IEnumerable<string> received, IReadOnlyCollection<string> known)
    {
        var keys = received.Where(LanHostPin.Valid).Distinct(StringComparer.Ordinal)
            .OrderBy(k => k.StartsWith("ssh-ed25519 ") ? 0 : k.StartsWith("ecdsa-") ? 1 : 2).ToArray();
        if (keys.Length == 0) throw new IOException("Порт отвечает, но ключ SSH не получен. Проверьте службу SSH и её алгоритмы.");
        if (keys.GroupBy(k => k.Split(' ')[0]).Any(group => group.Count() > 1))
            throw new IOException("Узел вернул разные ключи одного типа. Вход заблокирован.");
        string? pin = p.SessionHostKey ?? p.PinnedHostKey ?? p.VerifiedHostKey;
        IReadOnlyCollection<string> expected = pin is null ? known : new[] { pin };
        string? match = keys.FirstOrDefault(k => expected.Contains(k));
        if (match != null) return new(DisplayEndpoint(p), match, HostState.Known, null);
        return new(DisplayEndpoint(p), keys[0], expected.Count == 0 ? HostState.Unknown : HostState.Changed,
            expected.Count == 0 ? null : string.Join("\n", expected.Select(Fingerprint)));
    }

    internal static async Task<HostInspection> InspectAsync(Profile profile, string? alias, CancellationToken token)
    {
        if (!Profile.Valid(profile.Address) || profile.Port is < 1 or > 65535)
            throw new IOException("Укажите IPv4-адрес устройства и порт от 1 до 65535.");
        if (!string.IsNullOrEmpty(alias) && !ValidAlias(alias)) throw new IOException("Проверьте HostKeyAlias.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            using (var socket = new TcpClient(AddressFamily.InterNetwork))
                await socket.ConnectAsync(profile.Address, profile.Port, ct).ConfigureAwait(false);
            var (code, lines) = await Run("ssh-keyscan.exe",
                ["-4","-T","5","-p",profile.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                 "-t","ed25519,ecdsa,rsa",profile.Address], ct).ConfigureAwait(false);
            var offered = ParseKeys(lines, scan:true);
            if (code != 0 || offered.Count == 0)
                throw new IOException("Порт доступен, но устройство не вернуло ключ SSH. Проверьте порт, службу и версию OpenSSH.");
            var known = await ReadKnownKeys(profile, alias, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Compare(profile, offered, known);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("Истекло время проверки SSH. Проверьте доступность устройства и порт."); }
        catch (SocketException e)
        {
            throw new IOException(e.SocketErrorCode switch {
                SocketError.ConnectionRefused => "Подключение отклонено. Проверьте порт и включена ли служба SSH на устройстве.",
                SocketError.TimedOut => "Истекло время ожидания SSH. Проверьте адрес и доступность сети.",
                _ => "Устройство недоступно. Проверьте кабель или Wi-Fi, адрес и порт SSH."
            });
        }
        catch (System.ComponentModel.Win32Exception)
        { throw new IOException("Не удалось запустить средства OpenSSH. Проверьте компонент Windows «Клиент OpenSSH»."); }
    }

    internal static bool ValidAlias(string s) => s.Length is > 0 and <= 253 && s[0]!='-' &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    internal static HashSet<string> ParseKeys(string output, bool scan)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n',StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('#')) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || parts[0].StartsWith('@') || !LanHostPin.Valid(parts[1]+" "+parts[2]))
                throw new IOException(scan ? "Некорректный ответ при проверке SSH." :
                    "Для узла найдена специальная или повреждённая запись OpenSSH. Проверьте known_hosts до подключения.");
            keys.Add(parts[1]+" "+parts[2]);
        }
        return keys;
    }

    private static async Task<HashSet<string>> ReadKnownKeys(Profile p, string? alias, CancellationToken token)
    {
        string user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        string global = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ssh");
        string[] paths = p.Address=="127.0.0.1" && LanHostPin.LoopbackDirectory is { } lab
            ? [Path.Combine(lab,"known_hosts")]
            : [Path.Combine(user,"known_hosts"),Path.Combine(user,"known_hosts2"),
               Path.Combine(global,"ssh_known_hosts"),Path.Combine(global,"ssh_known_hosts2")];
        var keys = new HashSet<string>(StringComparer.Ordinal);
        string name = string.IsNullOrEmpty(alias) ? LanHostPin.Endpoint(p) : alias;
        foreach (var file in paths)
        {
            try { _ = File.GetAttributes(file); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            var (code, lines) = await Run("ssh-keygen.exe", ["-F",name,"-f",file], token).ConfigureAwait(false);
            if (code is not (0 or 1)) throw new IOException("Не удалось проверить известные ключи OpenSSH.");
            keys.UnionWith(ParseKeys(lines, scan:false));
        }
        return keys;
    }

    private static async Task<(int ExitCode, string Output)> Run(string tool, string[] arguments, CancellationToken token)
    {
        string exe=Path.Combine(Environment.SystemDirectory,"OpenSSH",tool);
        if (!File.Exists(exe)) throw new IOException($"Не найден {tool}. Установите компонент Windows «Клиент OpenSSH».");
        var start=new ProcessStartInfo(exe) { UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        using var process=Process.Start(start) ?? throw new IOException("Не удалось запустить OpenSSH.");
        process.StandardInput.Close();
        try
        {
            var output=ReadBounded(process.StandardOutput,token);
            var errors=ReadBounded(process.StandardError,token);
            await Task.WhenAll(output,errors,process.WaitForExitAsync(token)).ConfigureAwait(false);
            if (tool=="ssh-keygen.exe" && !string.IsNullOrWhiteSpace(await errors))
                throw new IOException("Не удалось прочитать known_hosts. Проверьте файл и права доступа.");
            return (process.ExitCode,await output);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    private static async Task<string> ReadBounded(StreamReader reader,CancellationToken token)
    {
        var buffer = new char[65536];
        int size = await reader.ReadBlockAsync(buffer.AsMemory(),token).ConfigureAwait(false);
        if (size==buffer.Length) throw new IOException("Слишком большой ответ при проверке SSH.");
        return new string(buffer,0,size);
    }
}
