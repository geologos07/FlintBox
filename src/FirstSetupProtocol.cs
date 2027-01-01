// SPDX-License-Identifier: MPL-2.0
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed class FirstSetupException(string message) : IOException(message);

internal sealed record FirstSetupDevice(string Mac, bool Initialized);

internal enum FirstSetupResult { Initialized, Unconfirmed, Rejected }
internal sealed class FirstSetupRejectedException : IOException { }

internal sealed class FirstSetupEndpoint(Uri uri, string? expectedCertificate)
{
    readonly bool requireWindowsTrust = expectedCertificate is null;
    string? certificate = expectedCertificate;
    internal Uri Uri { get; } = uri;

    internal bool AcceptCertificate(X509Certificate? peer, SslPolicyErrors errors)
    {
        if (peer is null || requireWindowsTrust && errors != SslPolicyErrors.None)
            return false;
        var hash = peer.GetCertHashString(HashAlgorithmName.SHA256);
        var remembered = Interlocked.CompareExchange(ref certificate, hash, null);
        return remembered is null || string.Equals(remembered, hash, StringComparison.Ordinal);
    }
}

internal sealed class FirstSetupProtocol(
    Func<FirstSetupEndpoint, HttpClient> open,
    ConcurrentDictionary<string, byte> attempts)
{
    const string PasswordSymbols = "!@#$%&*()+=,.-/\\[]^<>?{}:;\"'`~";
    const int MaxReplyBytes = 32 * 1024;
    static int requestId;

    internal static FirstSetupProtocol Local { get; } =
        new(FirstSetupLocalConnection.Open, new(StringComparer.Ordinal));

    internal static FirstSetupEndpoint Endpoint(string input, bool https, string fingerprint = "")
    {
        var host = input.Trim();
        if (!IPAddress.TryParse(host, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != host)
            throw new FirstSetupException("Введите IPv4-адрес роутера.");
        var octets = address.GetAddressBytes();
        if (!(octets[0] == 10 || octets[0] == 172 && octets[1] is >= 16 and <= 31 ||
              octets[0] == 192 && octets[1] == 168))
            throw new FirstSetupException("Для мастера нужен частный IPv4-адрес локальной сети роутера.");
        var pin = fingerprint.Trim().Replace(":", "").Replace(" ", "").ToUpperInvariant();
        if (pin.Length != 0 && (!https || pin.Length != 64 || !pin.All(char.IsAsciiHexDigit)))
            throw new FirstSetupException("Введите 64 шестнадцатеричные цифры SHA-256 сертификата.");
        var uri = new UriBuilder(https ? Uri.UriSchemeHttps : Uri.UriSchemeHttp, host) { Path = "/rpc" }.Uri;
        return new(uri, pin.Length == 0 ? null : pin);
    }

    internal static bool ValidPassword(string password)
    {
        // The 4.11.5 welcome page combines allowCharacterReg with the paired character classes.
        if (password.Length is < 10 or > 63 ||
            password.Any(c => !char.IsAsciiLetterOrDigit(c) &&
                              !PasswordSymbols.Contains(c) && c is not (' ' or '_' or '|')))
            return false;
        var lower = password.Any(char.IsAsciiLetterLower);
        var upper = password.Any(char.IsAsciiLetterUpper);
        var digit = password.Any(char.IsAsciiDigit);
        var symbol = password.Any(PasswordSymbols.Contains);
        return (lower ? 1 : 0) + (upper ? 1 : 0) + (digit ? 1 : 0) + (symbol ? 1 : 0) >= 2 ||
               upper && password.Contains('_');
    }

    internal static bool SetupFirmware(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return false;
        bool found = false;
        foreach (var item in result.EnumerateObject())
        {
            if (item.Name is not ("firmware_version" or "firmware" or "glversion")) continue;
            if (item.Value.ValueKind != JsonValueKind.String || item.Value.GetString() != GlProfile.Flint.Firmware)
                return false;
            found = true;
        }
        return found;
    }

    internal bool Attempted(FirstSetupDevice device) => attempts.ContainsKey(device.Mac);

    internal async Task<FirstSetupDevice> InspectAsync(FirstSetupEndpoint endpoint, CancellationToken token)
    {
        var result = await CallAsync(endpoint, "check_initialized", new { }, token);
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("initialized", out var state) ||
            state.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !result.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String ||
            model.GetString()?.ToLowerInvariant() is not ("mt6000" or "gl-mt6000") ||
            !result.TryGetProperty("mac", out var mac) || mac.ValueKind != JsonValueKind.String)
            throw new FirstSetupException("Роутер не вернул подтверждённое состояние GL-MT6000.");
        // A status-only reply is sufficient on an already configured device.
        // Before offering or sending init, require unambiguous firmware evidence at every inspection.
        if (!state.GetBoolean() && !SetupFirmware(result))
            throw new FirstSetupException("Панель не подтвердила прошивку GL-MT6000 4.11.5. Для первой настройки используйте штатную панель GL.iNet.");
        var rawMac = mac.GetString()!;
        if (!Regex.IsMatch(rawMac, @"\A(?:[a-fA-F0-9]{12}|[a-fA-F0-9]{2}(?::[a-fA-F0-9]{2}){5}|[a-fA-F0-9]{2}(?:-[a-fA-F0-9]{2}){5})\z"))
            throw new FirstSetupException("Роутер не вернул корректный MAC-адрес.");
        var deviceMac = rawMac.Replace(":", "").Replace("-", "").ToUpperInvariant();
        if (deviceMac is "000000000000" or "FFFFFFFFFFFF")
            throw new FirstSetupException("Роутер не вернул корректный MAC-адрес.");
        return new(deviceMac, state.GetBoolean());
    }

    internal async Task<FirstSetupResult> InitializeAsync(FirstSetupEndpoint endpoint, FirstSetupDevice approved, string password,
        string language, string zone, CancellationToken token)
    {
        if (approved.Initialized || Attempted(approved))
            throw new FirstSetupException("Установка пароля для этого роутера недоступна.");
        if (!ValidPassword(password))
            throw new FirstSetupException("Пароль не соответствует требованиям прошивки.");
        if (language is not ("en" or "ru") || !LocalManagement.Zones.TryGetValue(zone, out var timeZone))
            throw new FirstSetupException("Проверьте выбранный язык панели и часовой пояс.");

        var current = await InspectAsync(endpoint, token);
        if (current.Mac != approved.Mac || current.Initialized)
            throw new FirstSetupException("Состояние или MAC роутера изменились. Проверьте подключение заново.");
        token.ThrowIfCancellationRequested();
        if (!attempts.TryAdd(current.Mac, 0))
            throw new FirstSetupException("Запрос установки пароля уже выполнялся для этого роутера.");

        bool rejected=false;
        try
        {
            // The firmware uses the POSIX value in timezone and the zone name in zonename.
            await CallAsync(endpoint, "init", new
            {
                lang = language, timezone = timeZone, zonename = zone, username = "root", password
            }, token);
        }
        catch (FirstSetupRejectedException) { rejected=true; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            // The request may already have reached the router.
        }
        finally { password = string.Empty; }

        if (token.IsCancellationRequested)
            return FirstSetupResult.Unconfirmed;
        try
        {
            var after = await InspectAsync(endpoint, token);
            if (rejected && after.Mac==approved.Mac && !after.Initialized)
            {
                attempts.TryRemove(approved.Mac,out _);
                return FirstSetupResult.Rejected;
            }
            return after.Mac == approved.Mac && after.Initialized
                ? FirstSetupResult.Initialized : FirstSetupResult.Unconfirmed;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            return FirstSetupResult.Unconfirmed;
        }
    }

    async Task<JsonElement> CallAsync(FirstSetupEndpoint endpoint, string operation, object parameters, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = open(endpoint);
        int id = Interlocked.Increment(ref requestId);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0", id, method = "call", @params = new object[] { "", "ui", operation, parameters }
        });
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Uri)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(payload)
            };
            request.Headers.ConnectionClose = true;
            request.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!reply.IsSuccessStatusCode || reply.Content.Headers.ContentLength > MaxReplyBytes)
                throw new FirstSetupException("Панель не вернула ожидаемый ответ RPC.");
            await using var stream = await reply.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[MaxReplyBytes + 1];
            int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, limit.Token);
            if (count > MaxReplyBytes)
                throw new FirstSetupException("Ответ RPC слишком большой.");
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String ||
                version.GetString() != "2.0" || !root.TryGetProperty("id", out var replyId) ||
                replyId.ValueKind != JsonValueKind.Number || !replyId.TryGetInt32(out int returnedId) ||
                returnedId != id)
                throw new FirstSetupException("Не удалось сопоставить ответ панели с запросом.");
            if(operation=="init" && (root.TryGetProperty("error",out var error) && error.ValueKind==JsonValueKind.Object ||
                root.TryGetProperty("result",out var value) && value.ValueKind==JsonValueKind.Object &&
                value.TryGetProperty("err_code",out var code) && code.ValueKind==JsonValueKind.Number && code.TryGetInt32(out int number) && number!=0))
                throw new FirstSetupRejectedException();
            if (root.TryGetProperty("error", out _) ||
                !root.TryGetProperty("result", out var result) ||
                result.ValueKind == JsonValueKind.Object &&
                (result.TryGetProperty("err_code", out _) || result.TryGetProperty("err_msg", out _)))
                throw new FirstSetupException("Панель отклонила запрос или вернула неподдерживаемый ответ RPC.");
            return result.Clone();
        }
        finally { Array.Clear(payload); }
    }
}

internal static class FirstSetupLocalConnection
{
    // Winsock IP_UNICAST_IF pins IPv4 traffic to the selected local interface.
    const SocketOptionName IpUnicastInterface = (SocketOptionName)31;

    internal static HttpClient Open(FirstSetupEndpoint endpoint)
    {
        var target = IPAddress.Parse(endpoint.Uri.Host);
        var candidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && IsLocalAdapter(nic.NetworkInterfaceType))
            .Select(nic => nic.GetIPProperties())
            .SelectMany(ip => ip.UnicastAddresses
                .Where(local => local.Address.AddressFamily == AddressFamily.InterNetwork &&
                                OnLink(local.Address, local.IPv4Mask, target))
                .Select(local => (local.Address, Index: ip.GetIPv4Properties().Index)))
            .Take(2).ToArray();
        if (candidates.Length != 1)
            throw new FirstSetupException("Нужен один активный адаптер Ethernet или Wi-Fi в подсети роутера.");

        int connected = 0;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            MaxResponseHeadersLength = 16,
            ConnectCallback = async (_, ct) =>
            {
                if (Interlocked.Exchange(ref connected, 1) != 0)
                    throw new HttpRequestException("Повторное открытие соединения RPC запрещено.");
                var (source, index) = candidates[0];
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, IpUnicastInterface, IPAddress.HostToNetworkOrder(index));
                    socket.Bind(new IPEndPoint(source, 0));
                    await socket.ConnectAsync(new IPEndPoint(target, endpoint.Uri.Port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        if (endpoint.Uri.Scheme == Uri.UriSchemeHttps)
        {
            handler.SslOptions.CertificateChainPolicy = new()
            {
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                endpoint.AcceptCertificate(peer, errors);
        }
        return new HttpClient(handler);
    }

    static bool IsLocalAdapter(NetworkInterfaceType type) => type is NetworkInterfaceType.Ethernet or
        NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or
        NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Wireless80211;

    internal static bool OnLink(IPAddress source, IPAddress mask, IPAddress target)
    {
        static uint Number(IPAddress ip) =>
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
        var local = Number(source);
        var peer = Number(target);
        var prefix = Number(mask);
        var network = local & prefix;
        var broadcast = network | ~prefix;
        return prefix != 0 && peer != local && (peer & prefix) == network && peer != network && peer != broadcast;
    }
}
