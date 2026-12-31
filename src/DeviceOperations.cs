// SPDX-License-Identifier: MPL-2.0
using System.IO;

namespace FlintBox;

// UI code supplies credentials for the current operation only. No fallback may replay a write.
internal sealed partial class DeviceOperations(Profile connection, DeviceCapabilities capabilities)
{
    internal Profile Connection => connection;
    internal DeviceCapabilities Features => capabilities;

    // Key by object identity, never by login/address, so a second login cannot inherit privileges.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Profile, DeviceCapabilities> discovered = new();
    internal static void Remember(Profile profile, DeviceCapabilities facts) => discovered.AddOrUpdate(profile, facts);
    internal static DeviceOperations For(Profile profile) =>
        new(profile, discovered.TryGetValue(profile, out var facts) ? facts : DeviceCapabilities.Unknown);

    internal Task<NetworkConfig> ReadConfig(string? password, string package, CancellationToken token)
    {
        RequireUci(DeviceOperation.ConfigRead);
        return Router.ReadNetworkConfig(connection, password, package, token);
    }

    internal Task<string> StartChange(string? password, NetworkPlan plan, string ticket, CancellationToken token)
    {
        if (plan.Raw) RequireManagedFile();
        else RequireUci(DeviceOperation.ConfigChange);
        return Router.StartNetworkChange(connection, password, plan, ticket, token);
    }

    internal Task<string> StartLanChange(string? password, LanMigrationRequest lan, string ticket, CancellationToken token)
    {
        RequireUci(DeviceOperation.ConfigChange);
        return Router.StartNetworkChange(connection, password, lan.Plan, ticket, token, lan);
    }

    // Always permit checking the existing ticket after reconnect, even if discovery failed.
    internal Task<string> ChangeStatus(string? password, string ticket, bool confirm, CancellationToken token) =>
        Router.NetworkChangeStatus(connection, password, ticket, confirm, token);

    internal Task<EthernetSample> Ethernet(string? password, string port, CancellationToken token)
    {
        if (capabilities.Route(DeviceOperation.Ethernet) != DeviceAccess.Shell)
            throw new InvalidOperationException("Диагностика Ethernet недоступна.");
        return Router.ReadEthernet(connection, password, port, token);
    }

    internal Task<(string Digest, string Content)> ReadManaged(string? password, string package, CancellationToken token)
    {
        RequireManagedFile();
        return Router.ReadManagedNetworkFile(connection, password, package, token);
    }

    private void RequireManagedFile()
    {
        if (capabilities.Route(DeviceOperation.ManagedFile) != DeviceAccess.Shell)
            throw new InvalidOperationException("Для работы с управляемыми файлами нужны GL-MT6000 4.11.5 и эффективные права UID 0.");
    }

    private void RequireUci(DeviceOperation operation)
    {
        if (capabilities.Route(operation) != DeviceAccess.Uci)
            throw new InvalidOperationException(!capabilities.ConfigReadable
                ? "При подключении не подтверждено чтение UCI. Проверьте права и подключитесь заново."
                : "Для редактора UCI нужны GL-MT6000, прошивка 4.11.5 и эффективные права UID 0.");
    }
}

public sealed partial class Router
{
    internal static async Task<EthernetSample> ReadEthernet(Profile profile, string? password, string port, CancellationToken token)
    {
        if (!EthernetSample.ValidPort(port)) throw new InvalidDataException("Недопустимый интерфейс.");
        var command = "set -- " + MaintenanceArg(port) + "\n" + MaintenanceScript("ethernet.sh");
        string response = await RunNetworkScript(profile, password, command, token);
        return EthernetSample.Parse(response, port, DateTimeOffset.Now);
    }
}

public partial class MainWindow
{
    private DeviceOperations Operations => new(profile, data?.Capabilities ?? DeviceCapabilities.Unknown);

    private static string ConnectionMethods(DeviceCapabilities c)
    {
        if (!c.Discovered) return "Методы не определены. Основные показатели получены через SSH.";
        string Method(DeviceOperation operation) => c.Route(operation) == DeviceAccess.Ubus ? "ubus" : "SSH";
        string Available(bool found) => found ? "есть" : "не обнаружено";
        string uci = c.Route(DeviceOperation.ConfigChange) == DeviceAccess.Uci ? "чтение и подготовка изменений с откатом" :
            c.ConfigReadable ? "сеть читается, редактор недоступен" : "чтение не подтверждено";
        return $"GL.iNet {c.Firmware}   ·   {c.BoardModel ?? c.Board}   ·   эффективный UID {c.Uid?.ToString() ?? "—"}\n" +
            $"Система — {Method(DeviceOperation.System)}   ·   LAN — {Method(DeviceOperation.Lan)}   ·   WAN — {Method(DeviceOperation.Wan)}" +
            (c.LanMismatch || c.WanMismatch ? "\nАдреса расходятся. Использованы адреса активных интерфейсов по SSH." : "") +
            $"\nUCI — {uci}\nДиагностика — ethtool: {Available(c.HasDriverStats)}, tc: {Available(c.HasQueues)}, " +
            $"logread: {Available(c.HasLogread)}, dmesg: {Available(c.HasKernelLog)}\n" +
            $"GL.iNet — {(c.VendorObjects.Length == 0 ? "объекты не обнаружены" : c.VendorObjects.Trim())}. " +
            (c.Route(DeviceOperation.Vendor)==DeviceAccess.VendorUbus ? "Статус служб через ubus по запросу." : "Методы чтения не подтверждены.");
    }
}
