// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;

internal sealed partial class DeviceOperations
{
    internal Task<SystemTimerData> ReadSystemTimers(string? password, CancellationToken token)
    {
        RequireUci(DeviceOperation.ConfigRead);
        return Router.QuerySystemTimers(Connection, password, token);
    }
}

public sealed partial class Router
{
    internal static async Task<SystemTimerData> QuerySystemTimers(Profile profile, string? password, CancellationToken token)
    {
        string script = NetworkChangesScripts.Common + "\n" + MaintenanceScript("system-timers.sh") + "\ntimer_read\n";
        string response = await RunNetworkScript(profile, password, script, token);
        if (response.StartsWith("FBX_NET ", StringComparison.Ordinal))
            throw new InvalidOperationException(NetworkStatusText(response));
        return SystemTimerData.Parse(response);
    }
}
