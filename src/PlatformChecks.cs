// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;

internal static class PlatformChecks
{
    private const string SupportedIdentity = "system Linux\nkernel 5.4.238\narch aarch64\nuid 0\n" +
        "board glinet,gl-mt6000\nmodel GL.iNet Flint 2\ngl 4.11.5\n";
    private const string OtherIdentity = "system Linux\nkernel 6.6.1\nuid 0\nboard example,router\n";
    private const string Cpu = "cpu 1 2 3 4 5 6 7 8 9 10\n";
    private const string LaterCpu = "cpu 11 12 13 24 15 16 12 13 999 999\n";
    private const string ProbeText = "synthetic-router-output-marker";

    internal static void CheckOffline()
    {
        CheckAdmission();
        CheckGlContracts();
        CheckHardwareLimits();
        CheckMetrics();
        CheckMalformedFrames();
    }

    private static void CheckHardwareLimits()
    {
        var current = new AdminDevice(GlProfile.Flint.Board, GlProfile.Flint.Firmware, true, false);
        Check(current.CanRestore && !(current with { Board = GlProfile.Brume.Board }).CanRestore &&
            !(current with { Firmware = "4.11.6" }).CanRestore && !(current with { Firmware = "" }).CanRestore,
            "restore admission");
        bool Setup(string json)
        {
            using var reply = System.Text.Json.JsonDocument.Parse(json);
            return FirstSetupProtocol.SetupFirmware(reply.RootElement);
        }
        Check(Setup("{\"firmware_version\":\"4.11.5\"}") && !Setup("{}") &&
            !Setup("{\"firmware_version\":\"4.11.5\",\"glversion\":\"4.11.6\"}") &&
            !Setup("{\"firmware\":false}"), "initialization version evidence");
    }

    private static void CheckGlContracts()
    {
        const string prefix = "system Linux\nkernel 5.4\nuid 0\ntool ubus\n";
        foreach (var item in new[] { GlProfile.Beryl, GlProfile.Brume })
        {
            var fields = prefix + $"board {item.Board}\ngl {item.Firmware}\n";
            var sample = Read(fields);
            Check(!sample.FullAccess && !sample.StandardOpenWrt && GlProfile.Manual(sample) == item, "isolated model");
            var caps = DeviceCapabilities.Unknown with { Discovered = true, Board = item.Board, Firmware = item.Firmware,
                Uid = 0, ConfigReadable = true, VendorRead = true };
            Check(!caps.SupportedPlatform && caps.Route(DeviceOperation.ConfigChange) == DeviceAccess.Unavailable &&
                caps.Route(DeviceOperation.Vendor) == DeviceAccess.Unavailable &&
                caps.Route(DeviceOperation.ManagedFile) == DeviceAccess.Unavailable, "no native operations");
            foreach (var bad in new[] { fields.Replace("uid 0", "uid 1000"), fields.Replace("tool ubus\n", ""),
                     fields.Replace("kernel 5.4", "kernel "), fields.Replace(item.Board, item.Board + "-v2"),
                     fields.Replace(item.Firmware, item.Firmware + "-test"), fields.Replace(item.Firmware, "4.11.5") })
            {
                var other = Read(bad);
                Check(!other.FullAccess && !other.StandardOpenWrt && GlProfile.Manual(other) == null, "unqualified model");
            }
        }
        Check(GlProfile.Manual(Read(SupportedIdentity + "tool ubus\n")) == null, "native session isolated");
        const string header = "FBX_GL_V1\n";
        GlStatus Parse(string text, GlProfile? model = null) =>
            GlStatus.Parse(model ?? GlProfile.Beryl, header + text + GlStatus.End);
        Check(Parse("wireless 0\ncable 65535\nmesh false\ndpi true\n") == new GlStatus(0, 65535, false, true), "service values");
        Check(Parse("") == new GlStatus(null, null, null, null), "missing services");
        Check(!Parse("dpi false\n", GlProfile.Brume).Describe(GlProfile.Brume).Contains("Mesh"), "no Mesh on wired profile");
        foreach (var data in new[] { "mesh true\nmesh false\n", "dpi 1\n", "wireless 5\n", "cable 0\n", "dpi true \n",
            "wireless 65536\ncable 1\n", "wireless 01\ncable 2\n", "mesh false\nFBX_GL_END\n", ProbeText + " 1\n",
            new string('x', 257), "wireless -1\ncable 1\n" })
        {
            try { Parse(data); throw new InvalidOperationException("Bad service reply accepted"); }
            catch (PlatformRejected ex) { Check(!ex.Message.Contains(ProbeText), "safe error"); }
        }
        try { Parse("mesh false\n", GlProfile.Brume); throw new InvalidOperationException("Unexpected Mesh"); }
        catch (PlatformRejected) { }
    }

    private static void CheckAdmission()
    {
        var supported = Read(SupportedIdentity);
        Check(supported is
        {
            FullAccess: true, Board: "glinet,gl-mt6000", Model: "GL.iNet Flint 2",
            Family: "GL.iNet", Firmware: "4.11.5", Kernel: "5.4.238", Architecture: "aarch64"
        }, "supported identity");

        var nextFirmware = SupportedIdentity.Replace("4.11.5", "4.11.6", StringComparison.Ordinal);
        var otherBoard = SupportedIdentity.Replace("gl-mt6000", "gl-mt6000-example", StringComparison.Ordinal);
        var nonRoot = SupportedIdentity.Replace("uid 0", "uid 1000", StringComparison.Ordinal);
        var noKernel = SupportedIdentity.Replace("kernel 5.4.238", "kernel ", StringComparison.Ordinal);
        var noUid = SupportedIdentity.Replace("uid 0\n", "", StringComparison.Ordinal);
        foreach (var identity in new[] { nextFirmware, otherBoard, nonRoot, noKernel, noUid })
        {
            var basic = Read(identity);
            Check(!basic.FullAccess && !string.IsNullOrWhiteSpace(basic.Reason), "restricted GL.iNet access");
        }

        var distro = Read(OtherIdentity + "distro OpenWrt\nrelease 24.10.0\n");
        Check(distro is { FullAccess: false, Family: "OpenWrt", Firmware: "24.10.0" }, "OpenWrt distribution");
        var os = Read(OtherIdentity + "os openwrt\nversion 24.10.0\n");
        Check(os is { FullAccess: false, Family: "OpenWrt", Firmware: "24.10.0" }, "OpenWrt OS identity");

        Reject(Frame(nextFirmware), "changed firmware", supported);
        Reject(Frame(otherBoard), "changed board", supported);
        Reject(Frame(nonRoot), "changed effective UID", supported);
        Reject(Frame(SupportedIdentity.Replace("system Linux", "system FreeBSD", StringComparison.Ordinal)),
            "non-Linux system");
        Reject(Frame(OtherIdentity + $"os debian\nmodel {ProbeText}\n"), "generic Linux");
    }

    private static void CheckMetrics()
    {
        var first = Read(SupportedIdentity + "uptime 12.34\n" + Cpu +
            "tool uci\ntool ubus\ntool iwinfo\ntool ethtool\ntool logread\n" +
            "total 1000\navailable 400\nnet eth0 123 234\nnet eth1 456 567\n");
        Check(first is { CpuPercent: null, TotalKiB: 1000, AvailableKiB: 400 } &&
            first.Uptime == TimeSpan.FromMilliseconds(12340), "initial metrics");
        Check(first.Tools.ToHashSet(StringComparer.Ordinal).SetEquals(["uci", "ubus", "iwinfo", "ethtool", "logread"]) &&
            first.Tools.Count == 5, "available tools");
        Check(first.Interfaces.Count == 2 && first.Interfaces.Contains(new PlatformLink("eth0", 123, 234)) &&
            first.Interfaces.Contains(new PlatformLink("eth1", 456, 567)), "interface counters");

        var later = Read(SupportedIdentity + "uptime 14\n" + LaterCpu, first);
        Check(later.CpuPercent is double cpu && Math.Abs(cpu - 62.5) < 0.0001, "CPU delta with iowait and guest counters");
        Check(Read(SupportedIdentity + "uptime 1\n" + LaterCpu, first).CpuPercent is null, "reboot CPU sample");
        Check(Read(SupportedIdentity + "uptime 15\n" + Cpu, later).CpuPercent is null, "reset CPU counters");
        Check(Read(SupportedIdentity + "uptime 13\n" + Cpu, first).CpuPercent is null, "unchanged CPU counters");

        var varied = Read(OtherIdentity + "os openwrt\nnet lan@guest 100 200\nnet br.2 3 4\n");
        Check(varied.Interfaces.Count == 2 && varied.Interfaces[0].Name == "lan@guest", "unusual interface names");
        Reject(Frame(SupportedIdentity + "net bad/name 1 2\n"), "invalid interface name");
        var absent = Read(SupportedIdentity);
        var empty = Read(SupportedIdentity + "uptime \ncpu \ntotal \navailable \n");
        foreach (var sample in new[] { absent, empty })
        {
            Check(sample is { Uptime: null, CpuPercent: null, TotalKiB: null, AvailableKiB: null } &&
                sample.Tools.Count == 0 && sample.Interfaces.Count == 0, "missing optional metrics");
        }
    }

    private static void CheckMalformedFrames()
    {
        var valid = Frame(SupportedIdentity);
        Reject(ProbeText + "\n" + valid, "leading output");
        Reject(valid + ProbeText + "\n", "trailing output");
        Reject(valid + valid, "multiple frames");
        Reject(valid[..^1], "missing final newline");
        Reject("FBX_PLATFORM_V1\n" + SupportedIdentity, "truncated frame");
        Reject(Frame(SupportedIdentity + "uid 0\n"), "duplicate field");
        Reject(Frame(SupportedIdentity + "tool uci\ntool uci\n"), "duplicate tool");
        Reject(Frame(SupportedIdentity + "net eth0 1 2\nnet eth0 3 4\n"), "duplicate interface");
        Reject(Frame(SupportedIdentity + $"net eth0 {ProbeText} 0\n"), "invalid interface counter");
        Reject(Frame(SupportedIdentity + "net eth0 18446744073709551616 0\n"), "overflowing interface counter");
        Reject(Frame(SupportedIdentity + $"tool {ProbeText}\n"), "unknown tool");
        Reject(Frame(SupportedIdentity + $"{ProbeText} value\n"), "unknown field");
        Reject(Frame(OtherIdentity + "distro OpenWrt\nmodel " + new string('x', 1_000_000) + "\n"), "oversized frame");
    }

    private static string Frame(string fields) => "FBX_PLATFORM_V1\n" + fields + "FBX_PLATFORM_END\n";

    private static PlatformSample Read(string fields, PlatformSample? previous = null) =>
        PlatformSample.Parse(Frame(fields), previous);

    private static void Reject(string raw, string scenario, PlatformSample? previous = null)
    {
        try
        {
            PlatformSample.Parse(raw, previous);
        }
        catch (FormatException error)
        {
            Check(!error.Message.Contains(ProbeText, StringComparison.Ordinal), "sanitized rejection for " + scenario);
            return;
        }

        throw new InvalidOperationException("Platform probe accepted " + scenario);
    }

    private static void Check(bool success, string scenario)
    {
        if (!success) throw new InvalidOperationException("Platform probe check failed: " + scenario);
    }
}
