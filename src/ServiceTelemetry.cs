// SPDX-License-Identifier: MPL-2.0
using System.Globalization;

namespace FlintBox;

internal sealed record ServiceTelemetry(bool? MeshInitialized, int? Wireless, int? Cable, bool? Dpi)
{
    internal static ServiceTelemetry Parse(string response)
    {
        var lines = response.TrimEnd('\r','\n').Split('\n');
        if (lines[^1].TrimEnd('\r') != "services-end") throw new FormatException("Неполный ответ служб.");
        var fields = new Dictionary<string,string?>(StringComparer.Ordinal);
        foreach (var line in lines[..^1])
        {
            int split = line.IndexOf(' ');
            if (split <= 0) continue;
            var key = line[..split];
            if (!fields.TryAdd(key,line[(split+1)..].TrimEnd('\r'))) fields[key] = null;
        }
        bool? Flag(string name) => fields.GetValueOrDefault(name) switch
            { "true" or "1" => true, "false" or "0" => false, _ => null };
        int? Count(string name) => int.TryParse(fields.GetValueOrDefault(name),NumberStyles.None,CultureInfo.InvariantCulture,
            out var value) ? value : null;
        return new(Flag("mesh"), Count("wireless"), Count("cable"), Flag("dpi"));
    }
}
