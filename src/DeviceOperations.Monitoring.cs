// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;

internal sealed class DeviceMonitor(Router transport) : IDisposable
{
    internal bool BasicOnly => transport.BasicOnly;
    internal Task<string> ReadGlStatus(PlatformSample previous, CancellationToken token) =>
        transport.ReadGlStatus(previous, token);
    internal Task<string> Read(CancellationToken token) => transport.Read(token);

    public void Dispose() => transport.Dispose();
}

internal sealed partial class DeviceOperations
{
    internal async Task<(DeviceMonitor Session, string Raw)> OpenMonitor(string? password, CancellationToken token, bool allowBasic = false)
    {
        var (transport, raw) = await Router.Connect(Connection, password, token);
        if (transport.BasicOnly && !allowBasic)
        {
            transport.Dispose();
            throw new PlatformRejected("Доступен только базовый мониторинг. Откройте профиль заново.");
        }
        return (new DeviceMonitor(transport), raw);
    }

    // The AP has its own credentials, host-key alias and polling lifecycle.
    internal static Task<IReadOnlyList<Client>> ReadAccessPoint(AccessPointProfile point, string? password,
        CancellationToken token) =>
        Router.ReadMikroTik(point.Connection, password, token,
            string.IsNullOrEmpty(point.HostKeyAlias) ? null : point.HostKeyAlias);

    internal Task<(long Rx, long Tx, double RxRate, double TxRate)> MeasureClient(string? password, string ip,
        CancellationToken token) =>
        Router.MeasureClient(Connection, password, ip, token);

    internal Task<MemorySample> ReadMemory(string? password, MemorySample? previous, CancellationToken token) =>
        Router.ReadMemory(Connection, password, previous, token);

    internal Task<string> ChangeMemory(string? password, MemoryAction action, bool permitted, int port, string? auth,
        CancellationToken token) =>
        Router.ChangeMemory(Connection, password, action, permitted, port, auth, token);

    internal Task<string> ReadWirelessSurvey(string? password, CancellationToken token) =>
        Router.ReadWirelessSurvey(Connection, password, token);

    internal Task CheckReservedAddress(string? password, string address, string mac, CancellationToken token) =>
        Router.CheckReservedAddress(Connection, password, address, mac, token);

    // Probe these optional tools through the journal transport so its errors and retries remain visible.
    internal Task<IReadOnlyList<string>> ReadKernelJournal(string? password, CancellationToken token) =>
        Router.JournalKernel(Connection, password, token);

    internal Task FollowSystemJournal(string? password, Action<string> accept, Action ready, CancellationToken token) =>
        Router.JournalFollow(Connection, password, accept, ready, token);

    internal Task RunTerminal(TerminalSession session, string? password, Action<string> display, CancellationToken token) =>
        session.Run(Connection, password, display, token);
}
