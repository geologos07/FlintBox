// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

internal static class OpenWrtChecks
{
    internal static void CheckOffline() => Task.Run(Exercise).GetAwaiter().GetResult();

    static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("OpenWrt test: " + reason);
    }

    static async Task Exercise()
    {
        string Frame(char hash, int metric = 10) =>
            $"access ready\ndigest {new string(hash,64)}\nnetwork.uplink=interface\nnetwork.uplink.proto='dhcp'\nnetwork.uplink.metric='{metric}'\nFBX_NET OK";
        string before = Frame('a'), trial = Frame('b', 20);
        foreach (var scenario in new[] { "confirm", "cancel", "readonly", "stale", "blocked", "lost", "changed",
            "mismatch", "unverified", "restore-failed", "unknown", "observation", "cancelled", "expired", "lost-confirm",
            "permissions-lost", "platform-changed", "apply-rejected", "reconnected", "capture-failed" })
        {
            int snapshots = 0, requests = 0, confirms = 0, cancels = 0, starts = 0, callbacks = 0, closed = 0, captures = 0;
            bool observing = false;
            Task<string> Run(string command, CancellationToken token)
            {
                requests++;
                if (command.EndsWith("\now_read\n", StringComparison.Ordinal))
                {
                    snapshots++;
                    if (snapshots == 1) return Task.FromResult(before);
                    if (scenario == "stale" && snapshots == 2) return Task.FromResult(Frame('c'));
                    if (scenario == "blocked") return Task.FromResult("FBX_NET UNSUPPORTED");
                    if (scenario == "permissions-lost" && snapshots == 2)
                        return Task.FromResult(before.Replace("access ready", "access readonly"));
                    if (scenario == "platform-changed" && snapshots == 2)
                        throw new IOException("internal-fixture-data");
                    if (starts == 0) return Task.FromResult(before);
                    if (cancels > 0) return Task.FromResult(scenario == "restore-failed" ? trial : before);
                    if (scenario == "mismatch" || scenario == "changed" && callbacks > 0) return Task.FromResult(Frame('c', 30));
                    if (scenario == "unverified" && confirms > 0) return Task.FromResult(Frame('f', 20));
                    return Task.FromResult(trial);
                }
                if (command.Contains("\nworker='", StringComparison.Ordinal))
                {
                    starts++;
                    Check(captures == 1, "protected history saved before the worker");
                    var encoded = Regex.Match(command, @"\npayload='([^']+)'").Groups[1].Value;
                    Check(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)) == "set network.uplink.metric='20'\n",
                        "single canonical UCI command");
                    Check(command.Contains("ow_path='network.uplink.metric'") && command.Contains("ow_guard || result CONFLICT"),
                        "checked writer");
                    if (scenario is "lost" or "reconnected") throw new IOException("internal-fixture-data");
                    if (scenario == "apply-rejected") return Task.FromResult("FBX_NET INVALID");
                    if (scenario == "unknown") return Task.FromResult("FBX_NET UNKNOWN");
                    return Task.FromResult("FBX_NET PENDING");
                }
                if (command.Contains("operation='remaining'"))
                    return Task.FromResult(scenario == "expired" ? "FBX_NET LEFT_9" : "FBX_NET LEFT_47");
                if (command.Contains("operation='confirm'"))
                {
                    confirms++;
                    if (scenario == "lost-confirm") throw new IOException("internal-fixture-data");
                    return Task.FromResult("FBX_NET CONFIRMED");
                }
                Check(command.Contains("operation='cancel'"), "unexpected command");
                cancels++;
                return Task.FromResult("FBX_NET ROLLED_BACK");
            }
            using var session = new OpenWrtSession(Run, () => closed++, observe: () => observing ? "busy" : null,
                capture: (config, _) =>
                {
                    captures++;
                    Check(config.Digest == new string('a',64), "checked pre-change digest");
                    return scenario == "capture-failed" ? Task.FromException(new IOException("internal-fixture-data")) : Task.CompletedTask;
                });
            var page = await session.ReadAsync("Сеть", default);
            var field = page.Fields.Single();
            Task<bool> Decide(TimeSpan remaining, CancellationToken token)
            {
                Check(remaining.TotalSeconds is > 0 and <= 29, "server deadline");
                callbacks++;
                if (scenario == "observation") observing = true;
                return Task.FromResult(scenario is not ("cancel" or "restore-failed"));
            }
            string? outcome = null;
            bool failed = false;
            try
            {
                outcome = await session.ApplyAsync(page, field, "20", scenario != "readonly", Decide,
                    new CancellationToken(scenario == "cancelled"));
            }
            catch (InvalidDataException ex)
            {
                Check(!ex.Message.Contains("internal-fixture-data"), "error redaction");
                failed = true;
            }
            catch (OperationCanceledException) when (scenario == "cancelled") { failed = true; }
            bool applied = scenario == "confirm";
            bool undone = scenario is "expired" or "cancel" or "mismatch" or "changed" or "observation";
            Check(failed == !(applied || undone), scenario);
            if (applied) Check(outcome!.Contains("сохранено") && snapshots == 5, "confirmed readback");
            if (undone) Check(outcome!.Contains("отменено") && cancels == 1, "verified rollback");
            Check(starts == (scenario is "readonly" or "stale" or "blocked" or "cancelled" or
                "permissions-lost" or "platform-changed" or "capture-failed" ? 0 : 1), "no replay");
            if (scenario == "capture-failed") Check(captures == 1 && callbacks == 0, "capture failure blocks writes");
            if (scenario is "apply-rejected" or "reconnected" or "permissions-lost" or "platform-changed")
                Check(callbacks == 0 && cancels == 0, "no confirmation of rejected or unknown write");
            Check(confirms == (scenario is "confirm" or "unverified" or "lost-confirm" ? 1 : 0), "permission");
            int count = requests;
            try
            {
                await session.ApplyAsync(page, field, "20", true, Decide, default);
                throw new InvalidOperationException("stale snapshot reused");
            }
            catch (InvalidDataException) { }
            Check(requests == count, "page consumed");
            session.Dispose();
            Check(closed == 1, "session cleanup");
            if (scenario == "reconnected")
            {
                using var replacement = new OpenWrtSession((command, _) =>
                {
                    Check(command.EndsWith("\now_read\n", StringComparison.Ordinal), "reconnect uses readback only");
                    return Task.FromResult(before);
                }, () => { }, observe: () => null);
                var restored = await replacement.ReadAsync("Сеть", default);
                Check(restored.Config?.Digest == page.Config?.Digest && restored.Fields.Single().Current == "10",
                    "verify original after reconnect");
            }
        }
        foreach (var reply in new[] { "FBX_NET CONFLICT", "FBX_NET SCHEMA", "FBX_NET UNSUPPORTED",
            before.Replace("access ready", "access readonly") })
        {
            using var disabled = new OpenWrtSession((_,_) => Task.FromResult(reply), () => { }, observe: () => null);
            Check((await disabled.ReadAsync("Сеть", default)).Block != null, "deny unknown or readonly contract");
        }
        using var restricted = new OpenWrtSession((_,_) => throw new InvalidOperationException(), () => { }, "restricted");
        Check((await restricted.ReadAsync("DNS", default)).Block == "restricted", "non-privileged session blocked");

        string DnsFrame(char hash, string value) =>
            $"access ready\ndigest {new string(hash,64)}\ndhcp.main=dnsmasq\ndhcp.main.cachesize='{value}'\nFBX_NET OK";
        bool writeStarted = false, writeConfirmed = false;
        using var dns = new OpenWrtSession((command, _) =>
        {
            if (command.EndsWith("\now_read\n", StringComparison.Ordinal))
                return Task.FromResult(writeStarted ? DnsFrame('b', "500") : DnsFrame('a', "150"));
            if (command.Contains("\nworker='", StringComparison.Ordinal))
            {
                var match = Regex.Match(command, @"\npayload='([^']+)'");
                Check(command.Contains("kind='dnsmasq'", StringComparison.Ordinal) &&
                    command.Contains("ow_path='dhcp.main.cachesize'", StringComparison.Ordinal) &&
                    Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups[1].Value)) == "set dhcp.main.cachesize='500'\n",
                    "DNS cache uses the guarded UCI writer");
                writeStarted = true;
                return Task.FromResult("FBX_NET PENDING");
            }
            if (command.Contains("operation='remaining'", StringComparison.Ordinal)) return Task.FromResult("FBX_NET LEFT_47");
            Check(command.Contains("operation='confirm'", StringComparison.Ordinal), "DNS cache confirmation");
            writeConfirmed = true;
            return Task.FromResult("FBX_NET CONFIRMED");
        }, () => { }, observe: () => null);
        var dnsPage = await dns.ReadAsync("DNS", default);
        var cache = dnsPage.Fields.Single(field => field.Option == "cachesize");
        var saved = await dns.ApplyAsync(dnsPage, cache, "500", true, (_, _) => Task.FromResult(true), default);
        Check(writeStarted && writeConfirmed && saved.Contains("сохранено", StringComparison.Ordinal), "DNS cache verified");
    }
}
