// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace FlintBox;

internal enum DeviceOperation { System, Lan, Wan, ConfigRead, ConfigChange, ManagedFile, Ethernet, Journal, Terminal, Vendor }
internal enum DeviceAccess { Unavailable, Shell, Ubus, Uci, VendorUbus }

// Capabilities are observed in the effective SSH context (after sudo), never loaded from a profile.
internal sealed record DeviceCapabilities
{
    internal static readonly DeviceCapabilities Unknown = new();
    public string Firmware { get; init; } = "";
    public string Board { get; init; } = "";
    public int? Uid { get; init; }
    public string? BoardKernel { get; init; }
    public string? BoardModel { get; init; }
    public bool ConfigReadable { get; init; }
    public bool HasDriverStats { get; init; }
    public bool HasQueues { get; init; }
    public bool HasLogread { get; init; }
    public bool HasKernelLog { get; init; }
    public bool VendorRead { get; init; }
    public string VendorObjects { get; init; } = "";
    public string? Lan { get; init; }
    public string? Wan { get; init; }
    public bool LanMismatch { get; init; }
    public bool WanMismatch { get; init; }
    public bool Discovered { get; init; }

    internal bool SupportedPlatform => Discovered && Uid == 0 && GlProfile.Identify(Board, Firmware) == GlProfile.Flint;

    internal DeviceAccess Route(DeviceOperation operation) => operation switch
    {
        DeviceOperation.System when BoardKernel != null => DeviceAccess.Ubus,
        DeviceOperation.Lan when Lan != null => DeviceAccess.Ubus,
        DeviceOperation.Wan when Wan != null => DeviceAccess.Ubus,
        DeviceOperation.ManagedFile => SupportedPlatform ? DeviceAccess.Shell : DeviceAccess.Unavailable,
        DeviceOperation.ConfigRead or DeviceOperation.ConfigChange => ConfigReadable && SupportedPlatform
            ? DeviceAccess.Uci : DeviceAccess.Unavailable,
        DeviceOperation.Vendor when SupportedPlatform && VendorRead => DeviceAccess.VendorUbus,
        DeviceOperation.Vendor => DeviceAccess.Unavailable,
        DeviceOperation.System or DeviceOperation.Lan or DeviceOperation.Wan or DeviceOperation.Journal
            or DeviceOperation.Terminal or DeviceOperation.Ethernet => DeviceAccess.Shell,
        _ => DeviceAccess.Unavailable
    };

    internal static DeviceCapabilities Read(IReadOnlyDictionary<string,string> fields, DeviceCapabilities previous)
    {
        string Value(string key) => fields.GetValueOrDefault(key, "");
        string firmware = Value("firmware");
        var caps = previous.Firmware == firmware ? previous : Unknown with { Firmware = firmware };
        if (Value("fb_discovery") == "1")
        {
            string? kernel = null, model = null;
            try
            {
                using var board = JsonDocument.Parse(Value("fb_board"));
                var root = board.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("kernel", out var k) && k.ValueKind == JsonValueKind.String &&
                    root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String &&
                    k.GetString() == Value("kernel") && !string.IsNullOrWhiteSpace(k.GetString()) &&
                    m.GetString() is { Length: >0 and <=128 } label && !label.Any(char.IsControl))
                {
                    kernel = k.GetString();
                    model = label;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
            caps = new DeviceCapabilities
            {
                Discovered = true, Firmware = firmware, Board = Value("fb_board_id"),
                Uid = int.TryParse(Value("fb_uid"), out var uid) && uid >= 0 ? uid : null,
                BoardKernel = kernel, BoardModel = model,
                ConfigReadable = Value("fb_tool_uci") == "yes" && Value("fb_uci_read") == "yes",
                HasDriverStats = Value("fb_tool_ethtool") == "yes", HasQueues = Value("fb_tool_tc") == "yes",
                HasLogread = Value("fb_tool_logread") == "yes", HasKernelLog = Value("fb_tool_dmesg") == "yes",
                VendorRead = Value("fb_vendor") == "yes" && Value("fb_tool_jsonfilter")=="yes",
                VendorObjects = Value("fb_gl")
            };
        }
        // Never reuse a previous IP when a method stops responding or a route changes.
        var lan = SelectAddress(Value("fb_ip_lan"), Value("lan"), out var lanMismatch);
        var wan = SelectAddress(Value("fb_ip_wan"), Value("wan"), out var wanMismatch);
        return caps with { Lan = lan, Wan = wan, LanMismatch = lanMismatch, WanMismatch = wanMismatch,
            BoardKernel = caps.BoardKernel == Value("kernel") ? caps.BoardKernel : null };
    }

    private static string? SelectAddress(string json, string original, out bool mismatch)
    {
        mismatch = false;
        if (json.Length is 0 or > 2048) return null;
        try
        {
            using var response = JsonDocument.Parse(json);
            if (response.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var item in response.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("address", out var ip) ||
                    ip.ValueKind != JsonValueKind.String || ip.GetString() is not string value ||
                    !IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
                    address.ToString() != value) continue;
                // The default route can belong to a different WAN. Do not substitute an inactive one.
                if (value == original) { mismatch = false; return value; }
                mismatch = true;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return null;
    }
}
