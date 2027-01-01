// SPDX-License-Identifier: MPL-2.0
using FlintBox;
using System.IO;
using System.Diagnostics;

// Explicit review is required for every new embedded command.
var appAssembly = typeof(Profile).Assembly;
string[] expected = [
    "access-audit.sh",
    "device-discovery.sh",
    "device-services.sh",
    "device-status.sh",
    "ethernet.sh",
    "family-guard.sh",
    "family-panel.sh",
    "family-profile-provider.lua",
    "family-read.lua",
    "family-uci.lua",
    "family-write.lua",
    "family-write.sh",
    "ipv6.sh",
    "lan-check.sh",
    "local-access.sh",
    "openwrt-guard.sh",
    "gl-status.sh",
    "platform-probe.sh",
    "snapshot.sh",
    "storage-center.sh",
    "system-timers.sh",
    "topology-status.sh",
    "uplinks.sh",
    "FlintBox.g.resources"
];
var actual = appAssembly.GetManifestResourceNames();
if (!actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
    throw new InvalidDataException("Unexpected embedded resource set.");
foreach (var resource in actual) {
    using var stream = appAssembly.GetManifestResourceStream(resource);
    if (stream is null || stream.Length == 0) throw new InvalidDataException("Empty embedded resource.");
}
Console.WriteLine("PASS reviewed embedded resources");

var empty = Profile.Default;
if (empty.Login.Length != 0 || empty.Address.Length != 0 || empty.Key.Length != 0 ||
    empty.Secret != null || empty.PinnedHostKey != null || empty.AccessPoint != null)
    throw new InvalidDataException("Profile contains deployment data.");
var profiles = Profiles.Load(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
if (profiles.Items.Count != 0 || profiles.Auto || profiles.Selected != -1)
    throw new InvalidDataException("Unexpected default connection.");
try { empty.Validate(); throw new InvalidOperationException("Empty profile is usable."); }
catch (IOException) { }
Console.WriteLine("PASS empty profiles, no automatic connection and input validation");
var app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "../../../../src/bin/Release/net10.0-windows/FlintBox.exe"));
using var child = Process.Start(new ProcessStartInfo(app, "--verify-offline")
    { UseShellExecute = false, CreateNoWindow = true })!;
if (!child.WaitForExit(90000)) { child.Kill(); throw new TimeoutException(); }
if (child.ExitCode != 0) throw new InvalidOperationException($"Offline WPF checks failed ({child.ExitCode}).");
Console.WriteLine("PASS offline WPF checks");
