// SPDX-License-Identifier: MPL-2.0
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlintBox;

public sealed record AccessPointProfile(Profile Connection, string HostKeyAlias);

public sealed record Profile(
    string Address,
    string Key,
    int Seconds,
    string Login = "",
    int Port = 22,
    bool PasswordMode = false,
    string Name = "Flint 2",
    string? Secret = null)
{
    public AccessPointProfile? AccessPoint { get; init; }
    public bool UseSudo { get; init; }
    public string? PinnedHostKey { get; init; }

    // Only the isolated loopback acceptance harness supplies a separate host key file.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? LoopbackHosts { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? SessionHostKey { get; init; }

    // Restrict legacy known_hosts trust to the exact key shown during this connection.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? VerifiedHostKey { get; init; }

    // Never promote temporary consent, or a key from an unsuccessful connection.
    internal Profile AfterSuccessfulLogin() =>
        SessionHostKey == null && PinnedHostKey == null && VerifiedHostKey is { } key
            ? this with { PinnedHostKey = key, VerifiedHostKey = null }
            : this;

    internal Profile ForStorage() => this with
    {
        SessionHostKey = null, VerifiedHostKey = null,
        AccessPoint = AccessPoint is { } ap ? ap with { Connection = ap.Connection with { SessionHostKey = null, VerifiedHostKey = null } } : null
    };

    public static Profile Default => new("", "", 5, PasswordMode: true);

    public static bool Valid(string? address) =>
        IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        ip.ToString() == address;

    public void Validate()
    {
        if (!Valid(Address))
            throw new IOException("Введите корректный IPv4-адрес роутера.");
        if (Port is < 1 or > 65535)
            throw new IOException("Введите порт SSH от 1 до 65535.");
        if (Login is null || !Regex.IsMatch(Login, @"\A[A-Za-z_][A-Za-z0-9._-]{0,63}\z"))
            throw new IOException("В логине SSH допустимы латинские буквы, цифры, точка, дефис и подчёркивание. Начните с буквы или подчёркивания.");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name.Any(char.IsControl))
            throw new IOException("Укажите название профиля длиной до 80 символов.");
        if (Seconds is not (3 or 5 or 10 or 30))
            throw new IOException("Выберите интервал опроса 3, 5, 10 или 30 секунд.");
        if (!PasswordMode && !IsLocalAbsolutePath(Key))
            throw new IOException("Выберите SSH-ключ по полному пути на локальном диске.");
        if (PinnedHostKey is not null && !LanHostPin.Valid(PinnedHostKey) ||
            SessionHostKey is not null && !LanHostPin.Valid(SessionHostKey) ||
            VerifiedHostKey is not null && !LanHostPin.Valid(VerifiedHostKey))
            throw new IOException("Закреплённый ключ SSH имеет недопустимый формат.");
    }

    internal void ValidateAccessPoint()
    {
        if (UseSudo)
            throw new IOException("Повышение прав через sudo доступно только для Flint.");
        Validate();
    }

    public Profile WithPassword(string password)
    {
        Validate();
        if (!PasswordMode || string.IsNullOrEmpty(password))
            throw new IOException("Введите пароль для сохранения.");

        var plain = Encoding.UTF8.GetBytes(password);
        try
        {
            return this with { Secret = Convert.ToBase64String(PasswordProtection.Transform(plain, Entropy(), protect: true)) };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public string ReadPassword()
    {
        Validate();
        if (!PasswordMode || string.IsNullOrEmpty(Secret))
            throw new IOException("В профиле нет сохранённого пароля.");

        byte[] cipher;
        try
        {
            cipher = Convert.FromBase64String(Secret);
        }
        catch (FormatException error)
        {
            throw new IOException("Сохранённый пароль повреждён. Введите его заново.", error);
        }

        var plain = PasswordProtection.Transform(cipher, Entropy(), protect: false);
        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private byte[] Entropy() =>
        Encoding.UTF8.GetBytes(FormattableString.Invariant($"FlintBox/SSH/v1\n{Address}\n{Login}\n{Port}"));

    private static bool IsLocalAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(path) || !Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]"))
            return false;

        try
        {
            // Avoid mapped network drives as well as UNC and device paths.
            return new DriveInfo(path[..3]).DriveType != DriveType.Network;
        }
        catch (IOException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

public sealed record Profiles(List<Profile> Items, int Selected, bool Auto)
{
    internal static string DirectoryPath
    {
        get
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return Path.Combine(@"D:\FlintBox\Public\Profiles", identity.User?.Value
                ?? throw new IOException("Не удалось определить пользователя Windows."));
        }
    }
    public static Profiles Load(string? directory = null)
    {
        var root = directory ?? DirectoryPath;
        if (directory == null && !Directory.Exists(@"D:\"))
            throw new IOException("Диск D: с профилями FlintBox недоступен.");
        var path = Path.Combine(root, "profiles.json");

        try
        {
            if (File.Exists(path))
            {
                var store = JsonSerializer.Deserialize<Profiles>(File.ReadAllText(path))
                    ?? throw new IOException("Файл профилей пуст.");
                store.Validate();
                return store;
            }

            return new Profiles([], -1, false);
        }
        catch (JsonException error)
        {
            throw new IOException("Не удалось прочитать файл профилей FlintBox.", error);
        }
    }

    public void Save(string? directory = null)
    {
        Validate();
        var root = directory ?? DirectoryPath;
        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, "profiles.json");
        var pending = Path.Combine(root, $"profiles-{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(pending))
                File.Delete(pending);
        }
    }

    private void Validate()
    {
        if (Items is {Count:0} && Selected == -1 && !Auto) return;
        if (Items is null || Selected < 0 || Selected >= Items.Count || Items.Any(profile => profile is null))
            throw new IOException("В файле профилей не выбрано устройство.");

        foreach (var profile in Items)
        {
            profile.Validate();
            if (profile.AccessPoint is { } ap)
            {
                if (ap.Connection is null || ap.Connection.AccessPoint != null || ap.HostKeyAlias is null ||
                    (!ap.Connection.PasswordMode && ap.Connection.Secret != null))
                    throw new IOException("Проверьте профиль MikroTik.");
                ap.Connection.ValidateAccessPoint();
            }
            if (!profile.PasswordMode && profile.Secret is not null)
                throw new IOException("Удалите сохранённый пароль из профиля входа по ключу.");
        }

        if (Auto && Items[Selected].PasswordMode && string.IsNullOrWhiteSpace(Items[Selected].Secret))
            throw new IOException("Для автоматического входа по паролю включите его сохранение.");
    }

}

internal static class PasswordProtection
{
    private const uint UiForbidden = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    public static byte[] Transform(byte[] input, byte[] entropy, bool protect)
    {
        var inputHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        GCHandle entropyHandle = default;
        Blob output = default;
        try
        {
            entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
            var inputBlob = new Blob { Size = input.Length, Data = inputHandle.AddrOfPinnedObject() };
            var entropyBlob = new Blob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            var success = protect
                ? CryptProtectData(ref inputBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!success)
                throw new IOException(
                    protect ? "Windows не смогла защитить сохранённый пароль." :
                    "Windows не смогла прочитать сохранённый пароль. Введите его заново.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                if (!protect)
                {
                    for (int i = 0; i < output.Size; i++)
                        Marshal.WriteByte(output.Data, i, 0);
                }
                LocalFree(output.Data);
            }
            if (entropyHandle.IsAllocated)
                entropyHandle.Free();
            inputHandle.Free();
        }
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt,
        uint flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt,
        uint flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}

