// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;

public partial class MainWindow
{
    private void CheckTopologyOffline()
    {
        const string mac = "02:00:00:00:00:01";
        var flint = new Client("Телефон", "192.0.2.2", mac, "Подключён по Wi-Fi", "5", "-55",
            "Wi-Fi 6", 36, 5180, 80, 650, 540, false, TopologyHistory.Flint);
        var ap = flint with { AccessPoint = TopologyHistory.MikroTik };
        var lease = flint with { AccessPoint = "—", Status = "Только DHCP" };
        var uncertain = ap with { AccessPoint = "Не определена" };
        var tracker = new TopologyHistory();
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var gap = TimeSpan.FromSeconds(30);

        void Pair(Client[] local, Client[] remote, int second) =>
            tracker.ObservePair(local, remote, now.AddSeconds(second), gap);
        void Count(int expected)
        {
            if (tracker.Events.Count != expected) throw new InvalidOperationException("Ложный переход Wi-Fi.");
        }

        Pair([flint], [], 0);
        Pair([flint], [ap], 3);
        Pair([lease], [], 6);
        Pair([lease], [ap], 9);
        Pair([lease], [uncertain], 12);
        Pair([lease], [ap], 15);
        Count(0);
        Pair([lease], [ap], 18);
        Pair([], [ap], 21);
        Count(1);
        var move = tracker.Events[0];
        if (move.Mac != mac || move.From != TopologyHistory.Flint || move.To != TopologyHistory.MikroTik ||
            move.ObservedAt != now.AddSeconds(18))
            throw new InvalidOperationException("Неверные данные перехода Wi-Fi.");

        Pair([flint], [], 24);
        Pair([flint], [], 27);
        Count(2);
        tracker.BreakContinuity();
        Pair([], [ap], 30);
        Pair([], [ap], 33);
        Count(2);
        Pair([flint], [], 85);
        Pair([flint], [], 88);
        Count(2);

        var features = TopologyFeatures.Parse(
            "role\tMulti-AP-Controller-and-Agent\nlearned-port\tlan3\nagent-ip\t192.0.2.6\ntopology-flint-end\n");
        var agent = TopologyAgent.Parse(
            "model\tExample AP\nfirmware\t7.20.1 (testing)\nmesh\twired-backhaul-connected\n" +
            "port\tether2\nlink\tlink-ok\nrate\t1Gbps\nduplex\ttrue\ntopology-agent-end");
        var unknown = TopologyFeatures.Parse("role\tunknown\nlearned-port\tlo\ntopology-flint-end");
        if (features.LearnedPort != "lan3" || features.AgentIp != "192.0.2.6" || features.Bluetooth != null ||
            agent is not { Port: "ether2", Link: "link-ok", Mesh: "wired-backhaul-connected" } ||
            unknown.LearnedPort != null || unknown.Role != null)
            throw new InvalidOperationException("Проверка чтения полей топологии.");
        try
        {
            TopologyAgent.Parse("mesh\tdisabled\nmesh\twired-backhaul-connected\ntopology-agent-end");
            throw new InvalidOperationException("Повторное поле не отклонено.");
        }
        catch (FormatException) { }

        string EthernetFrame(int uptime, int dropped) => $"ethernet lan3\n" +
            "boot 12345678-1234-1234-1234-123456789012\niface port lan3 5\n" +
            "link port carrier 1\nlink port speed 1000\nlink port duplex full\nlink port operstate up\n" +
            $"uptime {uptime}\ncounter port linux rx_dropped {dropped}\nethernet-end";
        var before = EthernetSample.Parse(EthernetFrame(100, 8), "lan3", now);
        var after = EthernetSample.Parse(EthernetFrame(103, 26), "lan3", now.AddSeconds(3));
        var report = EthernetReport.Compare(before, after);
        if (report.Warning || report.Finding != "Причина не определена" || report.Counters.Single().Delta != 18)
            throw new InvalidOperationException("RX Dropped сам по себе не подтверждает неисправность линии.");
        var state = new TopologyView("GL-MT6000", "MikroTik AP", true, true, false, true, true,
            "192.0.2.10", [flint], [move], ["lan3"], true);
        TopologyWindow.CheckLayout(state, new(now.AddSeconds(3), features, agent, after, "lan3", true));
        Console.WriteLine("Topology WPF, uncertain associations, roam deduplication, Ethernet and access loss OK.");
    }
}
