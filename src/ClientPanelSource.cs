// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace FlintBox;

internal sealed record ClientPanelSnapshot(IReadOnlyList<ClientPanelEntry> Clients, bool? AutoRemove,
    string? Mode, string? OwnIp, IReadOnlyDictionary<string, string>? Reservations, IReadOnlySet<string>? Blocked);

internal sealed record ClientPanelEntry(string Mac, string Name, string Ip, bool Online, int Type,
    double? Rx, double? Tx, ulong? TotalRx, ulong? TotalTx, string? DeviceClass = null);

internal static class ClientPanelSource
{
    internal static ClientPanelSnapshot Parse(string wire)
    {
        try
        {
            using var document = JsonDocument.Parse(wire);
            var root = document.RootElement;
            var clients = ReadClients(Field(root, "clients"));
            string? mode = Label(root, "mode");
            if (mode is not ("black" or "white" or "off")) mode = null;

            return new(clients, Flag(root, "autoRemove"), mode, Address(Label(root, "ownIp")),
                ReadReservations(Field(root, "reservations")), mode == "black" ? ReadBlocked(Field(root, "blocked")) : null);
        }
        catch (JsonException)
        {
            throw Unavailable();
        }
    }

    private static ClientPanelEntry[] ReadClients(JsonElement clients)
    {
        if (EmptyObject(clients)) return [];
        if (clients.ValueKind != JsonValueKind.Array) throw Unavailable();

        var entries = new Dictionary<string, ClientPanelEntry?>(StringComparer.Ordinal);
        foreach (var item in clients.EnumerateArray())
        {
            if (Mac(Label(item, "mac")) is not { } mac || Flag(item, "online") is not { } online) continue;

            var kind = Field(item, "type");
            int type = kind.ValueKind == JsonValueKind.Number && kind.TryGetInt32(out int parsed) && parsed is >= 0 and <= 4 or 11 or 12 or >= 15 and <= 19
                ? parsed : -1;
            var entry = new ClientPanelEntry(mac, Label(item, "name") ?? "", Address(Label(item, "ip")) ?? "",
                online, type, Speed(item, "rx"), Speed(item, "tx"), Counter(item, "totalRx"), Counter(item, "totalTx"),
                Label(item, "deviceClass"));
            if (!entries.TryAdd(mac, entry) && entries[mac] != entry) entries[mac] = null;
        }

        var result = entries.Values.OfType<ClientPanelEntry>().ToArray();
        if (result.Length == 0 && clients.GetArrayLength() > 0) throw Unavailable();
        return result;
    }

    private static Dictionary<string, string>? ReadReservations(JsonElement reservations)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (EmptyObject(reservations)) return result;
        if (reservations.ValueKind != JsonValueKind.Array) return null;

        foreach (var item in reservations.EnumerateArray())
        {
            if (Mac(Label(item, "mac")) is not { } mac || Address(Label(item, "ip"), ipv4Only: true) is not { } ip)
                return null;
            if (!result.TryAdd(mac, ip) && result[mac] != ip) return null;
        }
        return result;
    }

    private static HashSet<string>? ReadBlocked(JsonElement blocked)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (EmptyObject(blocked)) return result;
        if (blocked.ValueKind != JsonValueKind.Array) return null;

        foreach (var item in blocked.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || Mac(item.GetString()) is not { } mac) return null;
            result.Add(mac);
        }
        return result;
    }

    private static JsonElement Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    private static bool EmptyObject(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object && !item.EnumerateObject().Any();

    private static string? Label(JsonElement item, string name)
    {
        var value = Field(item, name);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: <= 256 } label ||
            label.Any(char.IsControl)) return null;
        return label;
    }

    private static bool? Flag(JsonElement item, string name) => Field(item, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static double? Speed(JsonElement item, string name)
    {
        var value = Field(item, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double speed) &&
            double.IsFinite(speed) && speed >= 0 ? speed : null;
    }

    private static ulong? Counter(JsonElement item, string name)
    {
        var value = Field(item, name);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out ulong number)) return number;
        return value.ValueKind == JsonValueKind.String &&
            ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out number) ? number : null;
    }

    private static string? Mac(string? value) => value is { Length: 17 } ? FamilyProfilesView.CanonicalMac(value) : null;

    private static string? Address(string? value, bool ipv4Only = false)
    {
        if (!IPAddress.TryParse(value, out var address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return null;
        if (address.AddressFamily == AddressFamily.InterNetwork) return address.ToString() == value ? value : null;
        return ipv4Only ? null : address.ToString();
    }

    private static InvalidDataException Unavailable() => new("Снимок клиентов GL.iNet недоступен.");
}

#if !FLINTBOX_TESTS
public sealed partial class Router
{
    internal static async Task<ClientPanelSnapshot> ReadClientPanel(Profile profile, string? password, CancellationToken token)
    {
        var wire = await RunNetworkScript(profile, password, "exec lua -e " + AdminQuote(ClientPanelScript) + " 2>/dev/null",
            token, true);
        return ClientPanelSource.Parse(wire);
    }

    private const string ClientPanelScript = """
        local json = require("cjson.safe")
        local connection = assert(require("ubus").connect())
        local function client_call(method)
            local ok, response = pcall(connection.call, connection, "gl-clients", method, {})
            if ok and type(response) == "table" then return response end
        end
        local list = assert(client_call("list"))
        assert(type(list.clients) == "table")
        local status = client_call("status")
        connection:close()

        local function field(value, kind)
            if type(value) == kind then return value end
        end
        local function counter(value)
            if type(value) == "string" and #value <= 20 and value:match("^%d+$") then return value end
            -- Lua numbers represent all integers exactly only below 2^53.
            if type(value) == "number" and value >= 0 and value < 9007199254740992 and value % 1 == 0 then
                return string.format("%.0f", value)
            end
        end
        local function rate(value)
            if type(value) == "number" and value >= 0 and value < math.huge then return value end
        end
        local function label(value, limit)
            if type(value) == "string" and #value <= limit and not value:find("%c") then return value end
        end
        local function read_details(cursor)
            local rows = {}
            if not cursor:load("gl-client") then return rows end
            cursor:foreach("gl-client", "client", function(row)
                local mac = label(row.mac, 17)
                if not mac then return end
                mac = mac:upper()
                local alias = label(row.alias, 256)
                local device_class = label(row.class, 64)
                local previous = rows[mac]
                if previous == nil then
                    rows[mac] = {alias = alias, deviceClass = device_class}
                elseif previous and (previous.alias ~= alias or previous.deviceClass ~= device_class) then
                    rows[mac] = false
                end
            end)
            return rows
        end
        local ok, cursor = pcall(function() return require("uci").cursor() end)
        local details = {}
        if ok and cursor then
            local available, rows = pcall(read_details, cursor)
            if available then details = rows end
        end
        local clients = {}
        for key, row in pairs(list.clients) do
            if type(row) ~= "table" then row = {} end
            if row.type ~= 5 and row.type ~= 6 then
                local key_mac = label(key, 17)
                local mac = label(row.mac, 17) or key_mac
                if key_mac and mac:upper() ~= key_mac:upper() then mac = nil end
                local detail = mac and details[mac:upper()] or {}
                local alias = detail.alias
                clients[#clients + 1] = {
                    mac = mac, name = alias and alias ~= "" and alias or label(row.name, 256), ip = label(row.ip, 64),
                    online = field(row.online, "boolean"), type = field(row.type, "number"),
                    rx = rate(row.rx), tx = rate(row.tx),
                    totalRx = counter(row.total_rx), totalTx = counter(row.total_tx), deviceClass = detail.deviceClass
                }
            end
        end
        local snapshot = {
            clients = clients,
            autoRemove = status and field(status.auto_remove_offline, "boolean"),
            ownIp = (os.getenv("FLINTBOX_SSH_CONNECTION") or ""):match("^(%S+) %d+ %S+ %d+$")
        }

        local function read_reservations(cursor)
            local reservations = {}
            if not cursor:load("dhcp") then return end
            cursor:foreach("dhcp", "host", function(row)
                if type(row.ip) ~= "string" or row.ip == "ignore" then return end
                local macs = type(row.mac) == "string" and {row.mac} or field(row.mac, "table") or {}
                for _, value in ipairs(macs) do
                    for mac in value:gmatch("%S+") do
                        reservations[#reservations + 1] = {mac = mac, ip = row.ip}
                    end
                end
            end)
            return reservations
        end

        local function read_access(cursor)
            local enabled = cursor:get("gl-black_white_list", "global", "enable")
            if enabled == "0" then return "off" end
            if enabled ~= "1" then return end
            local mode = cursor:get("gl-black_white_list", "global", "mode")
            if mode ~= "black" then return mode end
            local available, settings = pcall(function()
                return dofile("/usr/lib/oui-httpd/rpc/black_white_list").get_config({})
            end)
            if available and type(settings) == "table" and settings.mode == mode then
                if settings.black_mac == nil then return mode, {} end
                return mode, settings.black_mac
            end
            return mode
        end

        if ok and cursor then
            local available, reservations = pcall(read_reservations, cursor)
            if available then snapshot.reservations = reservations end
            local configured, mode, blocked = pcall(read_access, cursor)
            if configured then snapshot.mode, snapshot.blocked = mode, blocked end
        end
        print(assert(json.encode(snapshot)))
        """;
}
#endif
