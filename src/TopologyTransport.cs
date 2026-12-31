// SPDX-License-Identifier: MPL-2.0
using System.Net;
using System.Net.Sockets;

namespace FlintBox;

public sealed partial class Router
{
    internal static async Task<TopologyFeatures> ReadTopologyFeatures(Profile profile, string? password,
        string? apAddress, CancellationToken token)
    {
        if (!IPAddress.TryParse(apAddress, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString() != apAddress)
            apAddress = null;
        string script = "set -- " + MaintenanceArg(apAddress ?? "") + "\n" + MaintenanceScript("topology-status.sh");
        string response = await RunNetworkScriptWithTimeout(profile, password, script, token, false, 8);
        return TopologyFeatures.Parse(response);
    }

    private static readonly string TopologyAgentCommand = """
        :do { :put ("model\t" . [/system resource get board-name]); } on-error={};
        :do { :put ("firmware\t" . [/system resource get version]); } on-error={};
        :do {
            :local readMesh [:parse ":return [/interface wifi easymesh get agent-state]"];
            :put ("mesh\t" . [$readMesh]);
        } on-error={};
        :do {
            :local activePorts [/interface ethernet find where running=yes && disabled=no];
            :if ([:len $activePorts] = 1) do={
                :local port [:pick $activePorts 0];
                :put ("port\t" . [/interface ethernet get $port name]);
                :do { :put ("rx-errors\t" . [/interface get $port rx-error]); } on-error={};
                :do { :put ("tx-errors\t" . [/interface get $port tx-error]); } on-error={};
                :local info [/interface ethernet monitor $port once as-value];
                :put ("link\t" . [:tostr ($info->"status")]);
                :put ("rate\t" . [:tostr ($info->"rate")]);
                :put ("duplex\t" . [:tostr ($info->"full-duplex")]);
            };
        } on-error={};
        :put "topology-agent-end";
        """.Replace("\r", "").Replace("\n", " ");

    internal static async Task<TopologyAgent> ReadTopologyAgent(AccessPointProfile point, string? password,
        CancellationToken token)
    {
        var connection = point.Connection;
        connection.ValidateAccessPoint();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        var alias = string.IsNullOrEmpty(point.HostKeyAlias) ? null : point.HostKeyAlias;
        var (session, raw) = await Connect(connection, password, limit.Token, null, alias,
            static (transport, ct) => transport.ReadMikroTikResponse(ct), TopologyAgentCommand);
        using (session) return TopologyAgent.Parse(raw);
    }
}
