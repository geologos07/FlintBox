// SPDX-License-Identifier: MPL-2.0
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace FlintBox;

internal sealed record LanPreflight(string ClientAddress, IReadOnlyList<string> Dependencies,
    IReadOnlyList<(string Label, string Content)> Policy);

internal static class LanHostPin
{
    // Tests redirect only the loopback endpoint. Production profiles cannot set this.
    internal static string? LoopbackDirectory { get; set; }
    private static readonly string SessionId = Guid.NewGuid().ToString("N");
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> SessionFiles = new();

    static LanHostPin() => AppDomain.CurrentDomain.ProcessExit += (_, _) => ClearSessionFiles();

    internal static void ClearSessionFiles()
    {
        foreach (var path in SessionFiles.Keys)
        {
            try { File.Delete(path); SessionFiles.TryRemove(path, out _); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string Endpoint(Profile profile) => profile.Port == 22
        ? profile.Address : FormattableString.Invariant($"[{profile.Address}]:{profile.Port}");

    internal static bool Valid(string? key)
    {
        if (key is null || key.Length > 8192) return false;
        var fields = key.Split(' ');
        if (fields.Length != 2 || fields[0] is not ("ssh-ed25519" or "ssh-rsa" or
            "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521")) return false;
        try
        {
            byte[] data = Convert.FromBase64String(fields[1]);
            return Convert.ToBase64String(data) == fields[1] && data.Length > fields[0].Length + 4 &&
                BinaryPrimitives.ReadUInt32BigEndian(data) == fields[0].Length &&
                Encoding.ASCII.GetString(data.AsSpan(4, fields[0].Length)) == fields[0];
        }
        catch (FormatException) { return false; }
    }

    internal static async Task<string> ReadKnownKey(Profile profile, CancellationToken token)
    {
        if (profile.PinnedHostKey is { } stored) return stored;
        var executable = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
        if (!File.Exists(executable)) throw new InvalidDataException("Для проверки ключа SSH нужен Windows OpenSSH.");
        string user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        string global = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ssh");
        string[] paths = [Path.Combine(user, "known_hosts"), Path.Combine(user, "known_hosts2"),
            Path.Combine(global, "ssh_known_hosts"), Path.Combine(global, "ssh_known_hosts2")];
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths.Where(File.Exists))
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string arg in new[] { "-F", Endpoint(profile), "-f", path }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить ssh-keygen.");
            string lines = await process.StandardOutput.ReadToEndAsync(token);
            string diagnostic = await process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode is not (0 or 1) || diagnostic.Length != 0)
                throw new InvalidDataException("Не удалось проверить записи известных ключей OpenSSH.");
            foreach (string line in lines.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith('#')) continue;
                string[] fields = LocalNetworkSettings.Items(line);
                if (fields.Length < 3 || fields[0].StartsWith('@') || !Valid(fields[1] + " " + fields[2]))
                    throw new InvalidDataException("Известный адрес имеет специальную или неподдерживаемую запись ключа SSH.");
                keys.Add(fields[1] + " " + fields[2]);
            }
        }
        return keys.Count == 1 ? keys.Single() :
            throw new InvalidDataException("Для исходного адреса нужен ровно один однозначный известный ключ OpenSSH.");
    }

    internal static string KnownHostsFile(Profile profile)
    {
        var key = profile.SessionHostKey ?? profile.PinnedHostKey ?? profile.VerifiedHostKey;
        if (!Valid(key)) throw new InvalidDataException("Закреплённый ключ SSH повреждён.");
        string content = Endpoint(profile) + " " + key + "\n";
        string id = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(content)));
        string root = profile.Address=="127.0.0.1" && LoopbackDirectory is { } loopback ? loopback : Profiles.DirectoryPath;
        string directory = Path.Combine(root, "known-hosts");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, SessionId+"-"+id);
        SessionFiles.TryAdd(path, 0);
        if (!File.Exists(path))
        {
            string staged = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(Encoding.ASCII.GetBytes(content));
                    stream.Flush(flushToDisk: true);
                }
                File.Move(staged, path);
            }
            catch (IOException) when (File.Exists(path)) { }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }
        if (File.ReadAllText(path, Encoding.ASCII) != content)
            throw new IOException("Локальная запись закреплённого ключа повреждена.");
        return path;
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class LanWindowsConnection
{
    internal static void RequireReachable(LanPreflight preflight, LocalLan before, LocalLan next)
    {
        var active = NetworkInterface.GetAllNetworkInterfaces().Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .Select(nic => nic.GetIPProperties().UnicastAddresses.Where(item => item.Address.AddressFamily ==
                System.Net.Sockets.AddressFamily.InterNetwork && item.DuplicateAddressDetectionState ==
                DuplicateAddressDetectionState.Preferred && item.Address.GetAddressBytes()[0] is > 0 and < 224 and not 127)
                .ToArray()).ToArray();
        if (active.SelectMany(nic => nic).Any(item => item.Address.ToString() == next.Address))
            throw new InvalidDataException("Новый адрес роутера уже указан у сетевого адаптера Windows.");
        var adapters = active.Where(nic => nic.Any(item => item.Address.ToString() == preflight.ClientAddress)).ToArray();
        if (adapters.Length != 1 || !LanMigrationModel.Usable(before, preflight.ClientAddress))
            throw new InvalidDataException("Windows не подтвердила прямое соединение с текущим IPv4 LAN.");
        bool CanReach(UnicastIPAddressInformation item)
        {
            if (item.PrefixLength is < 1 or > 30 || !LanMigrationModel.Usable(next, item.Address.ToString())) return false;
            int shift = 32 - item.PrefixLength;
            return NetworkInput.IpNumber(item.Address.ToString()) >> shift == NetworkInput.IpNumber(next.Address) >> shift;
        }
        if (!adapters[0].Any(CanReach))
            throw new InvalidDataException("На подключённом адаптере Windows нужен свободный дополнительный IPv4 новой подсети с доступом к её адресу роутера. Сохраните текущий IPv4 до завершения.");
        if (active.Where(nic => nic != adapters[0]).Any(nic => nic.Any(CanReach)))
            throw new InvalidDataException("Новая подсеть уже доступна через другой адаптер Windows. Устраните неоднозначность маршрута.");
    }
}
