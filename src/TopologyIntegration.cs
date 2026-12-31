// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;

namespace FlintBox;

public partial class MainWindow
{
    private readonly TopologyHistory topologyHistory = new();
    private TopologyWindow? topology;
    private Snapshot? topologyFlintSeen;
    private IReadOnlyList<Client>? topologyApSeen;
    private AccessPointProfile? topologyPoint;
    private DateTimeOffset topologyFlintAt, topologyApAt;
    private bool topologyPairFlint, topologyPairAp;

    private TimeSpan TopologyMaxGap => TimeSpan.FromSeconds(Math.Max(30, 4L * profile.Seconds));

    private void ObserveTopology()
    {
        if (!ReferenceEquals(topologyPoint, point))
        {
            topologyPoint = point;
            topologyFlintSeen = null;
            topologyApSeen = null;
            topologyHistory.Reset();
            topology?.Invalidate("Профиль точки изменился. Обновите состояние линии.");
        }

        var now = DateTimeOffset.UtcNow;
        if (!ReferenceEquals(topologyFlintSeen, data) && data != null && !failed)
        {
            if (topologyFlintSeen is { } before && data.Uptime < before.Uptime)
                topologyHistory.BreakContinuity();
            topologyFlintSeen = data;
            topologyFlintAt = now;
            topologyPairFlint = true;
        }
        if (!ReferenceEquals(topologyApSeen, stations))
        {
            topologyApSeen = stations;
            topologyApAt = now;
            topologyPairAp = stations != null;
        }

        var state = CurrentTopology(now);
        if (!state.CanFollow)
        {
            topologyHistory.BreakContinuity();
            // Re-establish the baseline only after both sources have polled again.
            topologyPairFlint = false;
            topologyPairAp = false;
        }
        else if (topologyPairFlint && topologyPairAp && data is { } local && stations is { } ap)
        {
            topologyHistory.ObservePair(local.Clients, ap, now, TopologyMaxGap);
            topologyPairFlint = false;
            topologyPairAp = false;
            state = state with { Moves = topologyHistory.Events.ToArray() };
        }
        topology?.Update(state);
    }

    private TopologyView CurrentTopology(DateTimeOffset now)
    {
        bool canReadFlint = data != null && session != null && !failed;
        bool canReadAgent = point != null && stations != null;
        bool freshFlint = !paused && canReadFlint && data!.FlintRegistrationsVerified && IsCurrent(now, topologyFlintAt);
        bool freshAp = !paused && canReadAgent && IsCurrent(now, topologyApAt);
        var options = canReadFlint
            ? data!.Interfaces.Select(x => x.Name).Where(x => Regex.IsMatch(x, @"\A(?:lan|eth|wan)[0-9]{0,3}\z"))
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray()
            : [];
        var flint = canReadFlint
            ? $"{data!.Model} · GL.iNet {data.Firmware}" +
              (data.FlintRegistrationsVerified ? "" : "\nТаблица Wi-Fi неполна")
            : "Опрос Flint недоступен";
        var ap = point is { } configured
            ? $"{configured.Connection.Address} · {(freshAp ? "опрос доступен" : "нет свежих регистраций")}"
            : "Профиль точки не настроен";
        var availableRows = TopologyRows(freshFlint ? data : null, freshAp ? stations : null, point != null);
        return new(flint, ap, canReadFlint, point != null, paused, freshFlint, freshAp,
            freshFlint && data!.Wan != "-" ? data!.Wan : null,
            availableRows, topologyHistory.Events.ToArray(), options, freshFlint && freshAp);
    }

    private static IReadOnlyList<Client> TopologyRows(Snapshot? flint, IReadOnlyList<Client>? ap, bool configured) =>
        Telemetry.Merge(flint, ap, configured).Where(c => c.AccessPoint is TopologyHistory.Flint or TopologyHistory.MikroTik ||
            c.Status == "Подключён по Wi-Fi" && c.AccessPoint == "Не определена").ToArray();

    private bool IsCurrent(DateTimeOffset now, DateTimeOffset received) =>
        received <= now && now - received <= TopologyMaxGap;

    private void OpenTopology()
    {
        if (topology != null)
        {
            if (topology.WindowState == WindowState.Minimized) topology.WindowState = WindowState.Normal;
            topology.Activate();
            return;
        }

        var window = new TopologyWindow(ReadTopology, OpenTopologyPort, lifetime.Token) { Owner = this };
        topology = window;
        window.Closed += (_, _) => { if (topology == window) topology = null; };
        window.Update(CurrentTopology(DateTimeOffset.UtcNow));
        window.Show();
    }

    private void OpenTopologyPort(Window owner, string port)
    {
        if (paused || failed || session == null || !EthernetSample.ValidPort(port) ||
            data?.Interfaces.Any(i => i.Name == port) != true) return;
        var dialog = new EthernetWindow(this, port, async token =>
        {
            if (paused || failed || session == null || deviceOperation)
                throw new InvalidOperationException();
            if (!GetOperationPassword(out var password)) throw new OperationCanceledException(token);
            return await Operations.Ethernet(password, port, token);
        }, lifetime.Token);
        dialog.Owner = owner;
        dialog.Show();
    }

    private async Task<TopologyLine> ReadTopology(string? selectedPort, CancellationToken token)
    {
        if (paused || deviceOperation) throw new InvalidOperationException();
        var flintSession = session;
        var flintProfile = profile;
        var apProfile = point;
        bool requestFlint = !failed && flintSession != null;
        string? password = null;
        if (requestFlint && !GetOperationPassword(out password))
            throw new OperationCanceledException(token);

        var flintTask = requestFlint
            ? TryTopology<TopologyFeatures>(async () => await Router.ReadTopologyFeatures(flintProfile, password, apProfile?.Connection.Address, token), token)
            : Task.FromResult<TopologyFeatures?>(null);
        var apTask = apProfile == null || apBlocked || apApplying
            ? Task.FromResult<TopologyAgent?>(null)
            : TryTopology<TopologyAgent>(async () =>
            {
                var checkedPoint = await SshTrust.PreparePointAsync(apProfile, token);
                token.ThrowIfCancellationRequested();
                if (apBlocked || apApplying || point != apProfile) return null;
                var ap = checkedPoint.Connection;
                var secret = ap.PasswordMode ? sessionPassword ?? ap.ReadPassword() : null;
                if (ap.PasswordMode && secret == null) return null;
                return await Router.ReadTopologyAgent(checkedPoint, secret, token);
            }, token);
        await Task.WhenAll(flintTask, apTask);
        EnsureCurrent();

        TopologyFeatures? features = await flintTask;
        TopologyAgent? agent = await apTask;
        bool automatic = selectedPort == null;
        var port = selectedPort;
        if (automatic && features is { LearnedPort: { } learned } &&
            features.AgentIp == apProfile?.Connection.Address)
            port = learned;
        EthernetSample? ethernet = null;
        if (requestFlint && port is { } requested && EthernetSample.ValidPort(requested) &&
            data?.Interfaces.Any(i => i.Name == requested) == true)
            ethernet = await TryTopology<EthernetSample>(async () => await Operations.Ethernet(password, requested, token), token);
        EnsureCurrent();
        if (features == null && agent == null && ethernet == null)
            throw new IOException("Источники топологии недоступны.");
        return new(DateTimeOffset.UtcNow, features, agent, ethernet, port, automatic && port != null);

        void EnsureCurrent()
        {
            token.ThrowIfCancellationRequested();
            if (paused || deviceOperation || !ReferenceEquals(apProfile, point) ||
                requestFlint && (failed || !ReferenceEquals(session, flintSession) || !ReferenceEquals(flintProfile, profile)))
                throw new OperationCanceledException(token);
        }
    }

    private static async Task<T?> TryTopology<T>(Func<Task<T?>> task, CancellationToken token) where T : class
    {
        try { return await task(); }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is OperationCanceledException or IOException or FormatException or InvalidOperationException or
                System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
