// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace FlintBox;

internal sealed partial class UpdateCenter
{
    private const string SwitchHomeName = ".flintbox-update";
    private const string SwitchHelperName = "FlintBox.Updater.exe";
    private const string SwitchHealthArgument = "--update-health";
    private const string SwitchSmokeVariable = "FLINTBOX_UPDATE_SMOKE";
    private const string SwitchStateName = "state.bin";
    private const string SwitchPlanName = "plan.bin";
    private const int SwitchRecordLimit = 2 * ManifestLimit;

    private sealed record SwitchState(int Schema, string? Pending, string? Previous);
    private sealed record SwitchSnapshot(string Version, string Mode, Component[] Files);
    private sealed record SwitchPlan(int Schema, string Id, int Pid, long StartTicks, bool Restart,
        bool SignedRollback, string? ReturnFrom, SwitchSnapshot Before, SwitchSnapshot? After);

    private static string SwitchRoot => Path.GetDirectoryName(typeof(UpdateCenter).Assembly.Location)!;
    private static string SwitchEdition => typeof(UpdateCenter).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion
        .Contains("-public", StringComparison.Ordinal) ? "public" : "working";
    private static string SwitchVersion => typeof(UpdateCenter).Assembly.GetName().Version!.ToString(3);

    internal static bool CanReturn
    {
        get
        {
            try
            {
                string home = SwitchPath(SwitchRoot, SwitchHomeName);
                var state = ReadSwitchState(home);
                return state is { Pending: null, Previous: not null } &&
                    Directory.Exists(SwitchPath(home, state.Previous, "before"));
            }
            catch (Exception ex) when (IsSwitchFailure(ex)) { return false; }
        }
    }

    internal static void ScheduleSwitch(string bundleFolder, bool restart, bool rollback = false) =>
        ScheduleSwitchCore(bundleFolder, restart, rollback);

    internal static void ScheduleReturn(bool restart) => ScheduleSwitchCore(null, restart, false);

    private static void ScheduleSwitchCore(string? bundleFolder, bool restart, bool signedRollback)
    {
        string root = SwitchRoot;
        string home = CreateSwitchDirectory(root, SwitchHomeName);
        using var gate = AcquireSwitchGate(home);
        var state = ReadSwitchState(home);
        if (state.Pending is not null) throw new InvalidOperationException("An update is pending.");
        if (bundleFolder is null && state.Previous is null) throw new InvalidOperationException("No previous program backup.");

        string id = Guid.NewGuid().ToString("N");
        string operation = CreateSwitchDirectory(home, id);
        try
        {
            string before = CreateSwitchDirectory(operation, "before");
            var snapshot = SaveSwitchSnapshot(root, before);
            if (bundleFolder is not null)
            {
                string bundle = CreateSwitchDirectory(operation, "bundle");
                CopySwitchInput(bundleFolder, bundle, "manifest.json", ManifestLimit);
                CopySwitchInput(bundleFolder, bundle, "manifest.sig", 128);
                CopySwitchInput(bundleFolder, bundle, "package.zip", PackageLimit);
                VerifyAutoBundle(bundle, CancellationToken.None, signedRollback);
            }
            else
            {
                var previous = ReadSwitchPlan(home, state.Previous!);
                VerifySwitchSnapshot(SwitchPath(home, previous.Id, "before"), previous.Before);
                if (previous.Before.Mode != snapshot.Mode)
                    throw new InvalidDataException("The backup uses a different application mode.");
            }

            CopySwitchInput(before, before, "FlintBox.exe", FileLimit, SwitchHelperName);
            using var current = Process.GetCurrentProcess();
            var plan = new SwitchPlan(1, id, current.Id, current.StartTime.ToUniversalTime().Ticks, restart,
                signedRollback, bundleFolder is null ? state.Previous : null, snapshot, null);
            WriteSwitchRecord(operation, SwitchPlanName, plan);
            WriteSwitchRecord(home, SwitchStateName, state with { Pending = id });
            using var worker = StartSwitchProcess(before, SwitchHelperName, "--apply-update");
            AutoLog("Application switch scheduled.");
        }
        catch
        {
            if (ReadSwitchState(home).Pending == id)
                WriteSwitchRecord(home, SwitchStateName, state);
            RemoveSwitchTree(operation);
            throw;
        }
    }

    internal static bool IsSwitchProbe { get; private set; }

    internal static bool RunSwitch(string[] args)
    {
        if (args.Length != 0 && args[0] == "--apply-update")
        {
            try
            {
                if (args is not ["--apply-update"] && args is not ["--apply-update", "--recover"])
                    throw new InvalidDataException("Unknown application switch command.");
                FinishSwitch(args.Length == 2);
                Environment.ExitCode = 0;
            }
            catch (Exception ex) when (IsSwitchFailure(ex))
            {
                AutoLog($"Application switch failed ({ex.GetType().Name}).");
                Environment.ExitCode = 1;
            }
            return true;
        }

        try
        {
            string home = SwitchPath(SwitchRoot, SwitchHomeName);
            var state = ReadSwitchState(home);
            if (state.Pending is null) return false;
            if (args is ["--verify-offline"] && Environment.GetEnvironmentVariable(SwitchSmokeVariable) == state.Pending)
            {
                IsSwitchProbe = true;
                return false;
            }
            if (args is ["--no-auto", SwitchHealthArgument, var id] && id == state.Pending) return false;

            using var gate = TryAcquireSwitchGate(home);
            if (gate is not null && ReadSwitchState(home).Pending == state.Pending)
            {
                string helper = SwitchPath(home, state.Pending, "before");
                using var recovery = StartSwitchProcess(helper, SwitchHelperName, "--apply-update", "--recover");
            }
            Environment.ExitCode = 1;
            return true;
        }
        catch (Exception ex) when (IsSwitchFailure(ex))
        {
            AutoLog($"Application switch recovery could not start ({ex.GetType().Name}).");
            Environment.ExitCode = 1;
            return true;
        }
    }

    internal static void ConfirmStartup()
    {
        string[] args = Environment.GetCommandLineArgs();
        if (args is not [_, "--no-auto", SwitchHealthArgument, var id] || !ValidSwitchId(id)) return;
        try
        {
            string home = SwitchPath(SwitchRoot, SwitchHomeName);
            if (ReadSwitchState(home).Pending != id) return;
            var plan = ReadSwitchPlan(home, id);
            if (plan.After?.Version != SwitchVersion) return;
            string operation = SwitchPath(home, id);
            string staged = Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var output = CreateSwitchFile(operation, staged))
                {
                    output.WriteByte(1);
                    output.Flush(true);
                }
                File.Move(SwitchPath(operation, staged), SwitchPath(operation, "healthy"));
            }
            finally { File.Delete(SwitchPath(operation, staged)); }
        }
        catch (Exception ex) when (IsSwitchFailure(ex))
        {
            AutoLog($"Application startup confirmation failed ({ex.GetType().Name}).");
        }
    }

    private static void FinishSwitch(bool recover)
    {
        string before = SwitchRoot;
        var operation = Directory.GetParent(before) ?? throw new InvalidDataException("Missing switch operation.");
        var home = operation.Parent ?? throw new InvalidDataException("Missing switch home.");
        var root = home.Parent ?? throw new InvalidDataException("Missing application folder.");
        if (Path.GetFileName(Environment.ProcessPath) != SwitchHelperName || !ValidSwitchId(operation.Name) ||
            home.Name != SwitchHomeName || !before.Equals(SwitchPath(root.FullName, SwitchHomeName, operation.Name, "before"),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid switch worker location.");

        using var gate = WaitForSwitchGate(home.FullName);
        var state = ReadSwitchState(home.FullName);
        if (state.Pending != operation.Name) throw new InvalidDataException("The scheduled switch is no longer active.");
        var plan = ReadSwitchPlan(home.FullName, operation.Name);
        WaitForOriginalProcess(plan);
        if (recover || plan.After is not null)
        {
            if (plan.After is not null) RestoreSwitch(root.FullName, before, operation.FullName, plan);
            WriteSwitchRecord(home.FullName, SwitchStateName, state with { Pending = null });
            AutoLog("Interrupted application switch recovered.");
            return;
        }

        string after;
        SwitchSnapshot next;
        try
        {
            VerifySwitchSnapshot(before, plan.Before);
            VerifySwitchSnapshot(root.FullName, plan.Before);
            after = CreateSwitchDirectory(operation.FullName, "after");
            next = StageSwitchPayload(home.FullName, operation.FullName, after, plan);
            ValidateSwitchChange(root.FullName, plan.Before, next);
            EnsureSwitchSpace(root.FullName, plan.Before, next);
            WaitForInstalledProcesses(root.FullName);
            plan = plan with { After = next };
            WriteSwitchRecord(operation.FullName, SwitchPlanName, plan);
        }
        catch
        {
            WriteSwitchRecord(home.FullName, SwitchStateName, state with { Pending = null });
            if (plan.Restart)
            {
                using var previous = StartSwitchProcess(root.FullName, "FlintBox.exe", "--no-auto");
            }
            throw;
        }
        try
        {
            InstallSwitchSnapshot(root.FullName, after, operation.FullName, plan.Before, next);
            VerifySwitchStartup(root.FullName, plan);
            WriteSwitchRecord(home.FullName, SwitchStateName, state with { Pending = null, Previous = operation.Name });
        }
        catch
        {
            RestoreSwitch(root.FullName, before, operation.FullName, plan);
            WriteSwitchRecord(home.FullName, SwitchStateName, state with { Pending = null });
            AutoLog("Previous program files restored after an application switch failure.");
            if (plan.Restart)
            {
                using var previous = StartSwitchProcess(root.FullName, "FlintBox.exe", "--no-auto");
            }
            throw;
        }
        AutoLog(plan.ReturnFrom is null ? "Application switch committed." : "Local application rollback committed.");
        RemoveSwitchTree(after);
        RemoveSwitchTree(SwitchPath(operation.FullName, "smoke"));
        RemoveSwitchTree(SwitchPath(operation.FullName, "bundle"));
        if (state.Previous is not null) RemoveSwitchTree(SwitchPath(home.FullName, state.Previous));
    }

    private static SwitchSnapshot SaveSwitchSnapshot(string root, string destination)
    {
        var bundled = SwitchPath(root, "runtime");
        bool hasBundledRuntime = Directory.Exists(bundled) &&
            Directory.Exists(SwitchPath(bundled, "host", "fxr"));
        bool hasFlatRuntime = File.Exists(SwitchPath(root, "coreclr.dll"));
        string mode = hasBundledRuntime || hasFlatRuntime ? "offline" : "portable";
        var names = Directory.EnumerateFiles(root).Select(Path.GetFileName)
            .OfType<string>().Where(name => AllowedName(name, "portable")).ToHashSet(StringComparer.Ordinal);
        foreach (string folder in new[] { "ThirdParty", "docs" })
        {
            string path = SwitchPath(root, folder);
            if (Directory.Exists(path))
                names.UnionWith(Directory.EnumerateFiles(path).Select(file => folder + "/" + Path.GetFileName(file))
                    .Where(name => AllowedName(name, mode)));
        }
        if (hasBundledRuntime) AddBundledSwitchRuntime(root, names);
        if (hasFlatRuntime)
        {
            names.UnionWith(SwitchRuntimeAssets(root, "FlintBox.deps.json", ""));
            names.UnionWith(RuntimeNames.Concat(OfflineRequired)
                .Where(name => File.Exists(SwitchPath(root, name))));
        }
        names.RemoveWhere(name => !AllowedName(name, mode) ||
            name.StartsWith("docs/", StringComparison.Ordinal) && name != $"docs/{SwitchVersion}.md" ||
            name.EndsWith("-Guide.ru.pdf", StringComparison.Ordinal) && name != $"FlintBox-{SwitchVersion}-Guide.ru.pdf");

        long total = 0;
        var files = new List<Component>();
        foreach (string name in names)
        {
            using var source = OpenLocal(SwitchPath(root, name));
            long length = source.Length;
            total += length;
            if (length > FileLimit || total > PackageLimit) throw new InvalidDataException("Program backup is too large.");
            using var output = CreateSwitchFile(destination, name);
            string hash = CopyHash(source, output, length, CancellationToken.None);
            output.Flush(true);
            files.Add(new(name, length, hash));
        }
        var snapshot = new SwitchSnapshot(SwitchVersion, mode, files.ToArray());
        VerifySwitchSnapshot(destination, snapshot);
        return snapshot;
    }

    private static void AddBundledSwitchRuntime(string root, HashSet<string> names)
    {
        string host = SwitchPath(root, "runtime", "host", "fxr");
        var versions = Directory.EnumerateDirectories(host).Select(Path.GetFileName).OfType<string>()
            .Where(version => BundledComponent($"runtime/host/fxr/{version}/hostfxr.dll") &&
                File.Exists(SwitchPath(host, version, "hostfxr.dll"))).ToArray();
        if (versions.Length != 1) throw new InvalidDataException("Expected one installed bundled runtime.");
        string selected = versions[0];
        names.Add($"runtime/host/fxr/{selected}/hostfxr.dll");
        names.Add("runtime/LICENSE.txt");
        names.Add("runtime/ThirdPartyNotices.txt");
        foreach (string framework in new[] { "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App" })
        {
            string prefix = $"runtime/shared/{framework}/{selected}/";
            string deps = prefix + framework + ".deps.json";
            names.Add(deps);
            names.UnionWith(SwitchRuntimeAssets(root, deps, prefix));
            foreach (string optional in new[] { prefix + ".version", prefix + framework + ".runtimeconfig.json" })
                if (File.Exists(SwitchPath(root, optional))) names.Add(optional);
        }
    }

    private static IEnumerable<string> SwitchRuntimeAssets(string root, string deps, string prefix)
    {
        using var document = JsonDocument.Parse(SmallFile(SwitchPath(root, deps), ManifestLimit));
        var json = document.RootElement;
        if (!json.TryGetProperty("runtimeTarget", out var runtime) ||
            !runtime.TryGetProperty("name", out var name) ||
            name.GetString() is not string targetName || !targetName.EndsWith("/win-x64", StringComparison.Ordinal) ||
            !json.TryGetProperty("targets", out var targets) || !targets.TryGetProperty(targetName, out var target))
            throw new InvalidDataException("Missing installed runtime inventory.");
        foreach (var library in target.EnumerateObject())
        foreach (string kind in new[] { "runtime", "native", "resources" })
        {
            if (!library.Value.TryGetProperty(kind, out var assets)) continue;
            foreach (var asset in assets.EnumerateObject())
            {
                string path = prefix + asset.Name;
                if (AllowedName(path, "offline")) yield return path;
            }
        }
    }

    private static SwitchSnapshot StageSwitchPayload(string home, string operation, string after, SwitchPlan plan)
    {
        if (plan.ReturnFrom is not null)
        {
            var previous = ReadSwitchPlan(home, plan.ReturnFrom);
            string source = SwitchPath(home, previous.Id, "before");
            VerifySwitchSnapshot(source, previous.Before);
            foreach (var component in previous.Before.Files)
                CopySwitchComponent(source, after, component);
            return previous.Before;
        }

        string bundle = SwitchPath(operation, "bundle");
        var release = VerifyAutoBundle(bundle, CancellationToken.None, plan.SignedRollback);
        using var input = OpenLocal(SwitchPath(bundle, "package.zip"));
        if (input.Length != release.PackageBytes ||
            !Matches(release.PackageSha256, HashStream(input, input.Length, CancellationToken.None)))
            throw new InvalidDataException("The staged ZIP has changed.");
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
        foreach (var component in release.Files)
        {
            var entry = zip.GetEntry(component.Name) ?? throw new InvalidDataException("Missing staged component.");
            using var source = entry.Open();
            using var target = CreateSwitchFile(after, component.Name);
            if (!Matches(component.Sha256, CopyHash(source, target, component.Bytes, CancellationToken.None)))
                throw new InvalidDataException("The staged component has changed.");
            target.Flush(true);
        }
        var snapshot = new SwitchSnapshot(release.Version, release.Mode, release.Files);
        VerifySwitchSnapshot(after, snapshot);
        return snapshot;
    }

    private static void VerifySwitchSnapshot(string root, SwitchSnapshot snapshot)
    {
        _ = ParseVersion(snapshot.Version);
        VerifyInventory(snapshot.Files, snapshot.Mode);
        foreach (var component in snapshot.Files)
            if (!SwitchFileMatches(SwitchPath(root, component.Name), component))
                throw new InvalidDataException("Program snapshot contents have changed.");
        CheckFrameworks(snapshot.Files.Select(file => file.Name),
            name => SmallFile(SwitchPath(root, name), ManifestLimit));
        using var assembly = OpenLocal(SwitchPath(root, "FlintBox.dll"));
        VerifyIdentity(assembly, assembly.Length, snapshot.Version, SwitchEdition);
    }

    private static void ValidateSwitchChange(string root, SwitchSnapshot before, SwitchSnapshot after)
    {
        if (before.Mode != after.Mode) throw new InvalidDataException("Update changes the application mode.");
        var names = before.Files.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var component in after.Files)
        {
            string path = SwitchPath(root, component.Name);
            if (Directory.Exists(path) || File.Exists(path) && !names.Contains(component.Name))
                throw new InvalidDataException("A new program file would replace existing data.");
        }
    }

    private static void InstallSwitchSnapshot(string root, string source, string operation,
        SwitchSnapshot existing, SwitchSnapshot desired)
    {
        var desiredNames = desired.Files.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var component in desired.Files.OrderBy(file => file.Name == "FlintBox.exe"))
        {
            string path = SwitchPath(root, component.Name);
            if (SwitchFileMatches(path, component)) continue;
            string staged = Guid.NewGuid().ToString("N") + ".part";
            try
            {
                CopySwitchComponent(source, operation, component, staged);
                Directory.CreateDirectory(SwitchPath(root, Path.GetRelativePath(root, Path.GetDirectoryName(path)!)));
                File.Move(SwitchPath(operation, staged), SwitchPath(root, component.Name), true);
            }
            finally { File.Delete(SwitchPath(operation, staged)); }
        }
        var oldDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in existing.Files.Where(file => !desiredNames.Contains(file.Name)))
        {
            string path = SwitchPath(root, component.Name);
            if (SwitchFileMatches(path, component)) File.Delete(path);
            for (string? directory = Path.GetDirectoryName(path); directory is not null &&
                !directory.Equals(root, StringComparison.OrdinalIgnoreCase); directory = Path.GetDirectoryName(directory))
                oldDirectories.Add(directory);
        }
        foreach (string directory in oldDirectories.OrderByDescending(path => path.Length))
        {
            string path = SwitchPath(root, Path.GetRelativePath(root, directory));
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path, false);
        }
        VerifySwitchSnapshot(root, desired);
    }

    private static void RestoreSwitch(string root, string before, string operation, SwitchPlan plan)
    {
        VerifySwitchSnapshot(before, plan.Before);
        WaitForInstalledProcesses(root);
        var old = plan.Before.Files.ToDictionary(file => file.Name, StringComparer.OrdinalIgnoreCase);
        var staged = plan.After!.Files.ToDictionary(file => file.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in old.Keys.Union(staged.Keys, StringComparer.OrdinalIgnoreCase))
        {
            string path = SwitchPath(root, name);
            if (Directory.Exists(path) || File.Exists(path) &&
                (!old.TryGetValue(name, out var original) || !SwitchFileMatches(path, original)) &&
                (!staged.TryGetValue(name, out var replacement) || !SwitchFileMatches(path, replacement)))
                throw new InvalidDataException("A recovery target has changed since the switch started.");
        }
        InstallSwitchSnapshot(root, before, operation, plan.After!, plan.Before);
    }

    private static void EnsureSwitchSpace(string root, SwitchSnapshot before, SwitchSnapshot after)
    {
        long minimumFree = Math.Max(before.Files.Sum(file => file.Bytes), after.Files.Sum(file => file.Bytes));
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < minimumFree + SwitchRecordLimit)
            throw new IOException("Insufficient free space to switch and restore program files.");
    }

    private static void VerifySwitchStartup(string root, SwitchPlan plan)
    {
        // The offline test stages an isolated bundle and must never write inside the install tree.
        string scratch = SwitchPath(Path.GetTempPath(), "FlintBox-Verify-" + Guid.NewGuid().ToString("N"));
        if (Path.Exists(scratch) || scratch.StartsWith(Path.TrimEndingDirectorySeparator(root) +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Verification requires temporary storage outside the installed application.");
        Directory.CreateDirectory(scratch);
        try
        {
            using var smoke = StartSwitchProcess(root, "FlintBox.exe", ["--verify-offline"], plan.Id, scratch);
            if (!smoke.WaitForExit(120_000))
            {
                StopSwitchProcess(smoke);
                throw new IOException("Application smoke check timed out.");
            }
            if (smoke.ExitCode != 0) throw new IOException("Application smoke check failed.");
        }
        finally { RemoveSwitchTree(scratch); }
        if (!plan.Restart) return;

        string health = SwitchPath(root, SwitchHomeName, plan.Id, "healthy");
        using var startup = StartSwitchProcess(root, "FlintBox.exe", "--no-auto", SwitchHealthArgument, plan.Id);
        bool confirmed = false;
        try
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(30) && !startup.WaitForExit(100))
            {
                if (!File.Exists(SwitchPath(root, SwitchHomeName, plan.Id, "healthy")) ||
                    SmallFile(health, 1)[0] != 1) continue;
                confirmed = true;
                return;
            }
            throw new IOException("Application startup was not confirmed.");
        }
        finally { if (!confirmed) StopSwitchProcess(startup); }
    }

    private static void StopSwitchProcess(Process process)
    {
        if (process.HasExited) return;
        process.Kill();
        if (!process.WaitForExit(10_000)) throw new IOException("Updated process did not stop.");
    }

    private static Process StartSwitchProcess(string folder, string executable, params string[] args) =>
        StartSwitchProcess(folder, executable, args, null);

    private static Process StartSwitchProcess(string folder, string executable, string[] args, string? smokeId, string? scratch = null)
    {
        string path = SwitchPath(folder, executable);
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = folder };
        string runtime = SwitchPath(folder, "runtime");
        if (Directory.Exists(SwitchPath(runtime, "host", "fxr")))
        {
            start.Environment["DOTNET_ROOT"] = runtime;
            start.Environment["DOTNET_ROOT_X64"] = runtime;
        }
        start.Environment.Remove(AskPass.Variable);
        start.Environment.Remove(SwitchSmokeVariable);
        if (smokeId is not null)
        {
            ArgumentNullException.ThrowIfNull(scratch);
            scratch = SwitchPath(scratch);
            start.Environment[SwitchSmokeVariable] = smokeId;
            start.Environment["TEMP"] = scratch;
            start.Environment["TMP"] = scratch;
            start.Environment["TMPDIR"] = scratch;
            start.Environment["APPDATA"] = CreateSwitchDirectory(scratch, "roaming");
            start.Environment["LOCALAPPDATA"] = CreateSwitchDirectory(scratch, "local");
        }
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new IOException("Program process could not start.");
    }

    private static void WaitForOriginalProcess(SwitchPlan plan)
    {
        try
        {
            using var process = Process.GetProcessById(plan.Pid);
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == plan.StartTicks &&
                !process.WaitForExit(60_000))
                throw new IOException("The original application is still running.");
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static void WaitForInstalledProcesses(string root)
    {
        string executable = SwitchPath(root, "FlintBox.exe");
        var candidates = Process.GetProcessesByName("FlintBox");
        try
        {
            foreach (var candidate in candidates)
            {
                if (candidate.HasExited || !string.Equals(candidate.MainModule?.FileName, executable,
                    StringComparison.OrdinalIgnoreCase)) continue;
                if (!candidate.WaitForExit(5_000))
                    throw new IOException("Another instance of the installed application is still running.");
            }
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private static FileStream? TryAcquireSwitchGate(string home)
    {
        try { return AcquireSwitchGate(home); }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33) { return null; }
    }

    private static FileStream AcquireSwitchGate(string home) =>
        new(SwitchPath(home, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static FileStream WaitForSwitchGate(string home)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (TryAcquireSwitchGate(home) is { } gate) return gate;
            Thread.Sleep(100);
        }
        throw new IOException("The update lock is held by another process.");
    }

    private static SwitchState ReadSwitchState(string home)
    {
        if (!File.Exists(SwitchPath(home, SwitchStateName))) return new SwitchState(1, null, null);
        var state = ReadSwitchRecord<SwitchState>(home, SwitchStateName);
        if (state.Schema != 1 || state.Pending is not null && !ValidSwitchId(state.Pending) ||
            state.Previous is not null && !ValidSwitchId(state.Previous) || state.Pending is not null && state.Pending == state.Previous)
            throw new InvalidDataException("Invalid switch state.");
        return state;
    }

    private static SwitchPlan ReadSwitchPlan(string home, string id)
    {
        if (!ValidSwitchId(id)) throw new InvalidDataException("Invalid switch identifier.");
        var plan = ReadSwitchRecord<SwitchPlan>(SwitchPath(home, id), SwitchPlanName);
        if (plan.Schema != 1 || plan.Id != id || plan.Pid <= 0 || plan.StartTicks <= 0 || plan.Before is null ||
            plan.ReturnFrom is not null && (!ValidSwitchId(plan.ReturnFrom) || plan.ReturnFrom == plan.Id))
            throw new InvalidDataException("Invalid switch plan.");
        return plan;
    }

    private static byte[] SwitchEntropy(string folder, string name) =>
        Encoding.UTF8.GetBytes($"FlintBox/ProgramSwitch/1/{SwitchEdition}/{Path.GetFullPath(folder).ToUpperInvariant()}/{name}");

    private static T ReadSwitchRecord<T>(string folder, string name) where T : class
    {
        using var input = new FileStream(SwitchPath(folder, name), FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        byte[] cipher = SmallStream(input, input.Length, SwitchRecordLimit);
        byte[] bytes = PasswordProtection.Transform(cipher, SwitchEntropy(folder, name), false);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Missing switch record.");
    }

    private static void WriteSwitchRecord<T>(string folder, string name, T record)
    {
        byte[] cipher = PasswordProtection.Transform(JsonSerializer.SerializeToUtf8Bytes(record, Json),
            SwitchEntropy(folder, name), true);
        if (cipher.Length > SwitchRecordLimit) throw new InvalidDataException("Switch record is too large.");
        string temporary = name + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var output = CreateSwitchFile(folder, temporary))
            {
                output.Write(cipher);
                output.Flush(true);
            }
            File.Move(SwitchPath(folder, temporary), SwitchPath(folder, name), true);
        }
        finally { File.Delete(SwitchPath(folder, temporary)); }
    }

    private static bool ValidSwitchId(string value) =>
        Guid.TryParseExact(value, "N", out var guid) && guid.ToString("N") == value;

    private static bool SwitchFileMatches(string path, Component component)
    {
        if (!File.Exists(path)) return false;
        using var source = OpenLocal(path);
        return source.Length == component.Bytes &&
            Matches(component.Sha256, HashStream(source, source.Length, CancellationToken.None));
    }

    private static void CopySwitchComponent(string source, string destination, Component component, string? targetName = null)
    {
        using var input = OpenLocal(SwitchPath(source, component.Name));
        using var output = CreateSwitchFile(destination, targetName ?? component.Name);
        if (input.Length != component.Bytes ||
            !Matches(component.Sha256, CopyHash(input, output, component.Bytes, CancellationToken.None)))
            throw new InvalidDataException("Program component has changed.");
        output.Flush(true);
    }

    private static void CopySwitchInput(string source, string destination, string name, long limit, string? targetName = null)
    {
        using var input = OpenLocal(SwitchPath(source, name));
        if (input.Length <= 0 || input.Length > limit) throw new InvalidDataException("Invalid switch input length.");
        using var output = CreateSwitchFile(destination, targetName ?? name);
        CopyHash(input, output, input.Length, CancellationToken.None);
        output.Flush(true);
    }

    private static FileStream CreateSwitchFile(string folder, string name)
    {
        string path = SwitchPath(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(SwitchPath(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    private static string CreateSwitchDirectory(string root, string name) =>
        Directory.CreateDirectory(SwitchPath(root, name)).FullName;

    private static string SwitchPath(string folder, params string[] segments)
    {
        string root = Path.TrimEndingDirectorySeparator(SafePath(folder));
        string path = SafePath(Path.GetFullPath(Path.Combine([root, .. segments])));
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!path.Equals(root, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Switch path is outside the expected folder.");
        for (string? item = path; item is not null; item = Path.GetDirectoryName(item))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(item); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Update paths cannot contain reparse points.");
        }
        return path;
    }

    private static void RemoveSwitchTree(string path)
    {
        try
        {
            if (Directory.Exists(SwitchPath(path))) RemoveSwitchDirectory(path);
        }
        catch (Exception ex) when (IsSwitchFailure(ex))
        {
            AutoLog($"Application switch cleanup deferred ({ex.GetType().Name}).");
        }
    }

    private static void RemoveSwitchDirectory(string directory)
    {
        foreach (string file in Directory.EnumerateFiles(directory))
            File.Delete(SwitchPath(directory, Path.GetFileName(file)));
        foreach (string child in Directory.EnumerateDirectories(directory))
            RemoveSwitchDirectory(SwitchPath(directory, Path.GetFileName(child)));
        Directory.Delete(SwitchPath(directory), false);
    }

    private static bool IsSwitchFailure(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or JsonException or InvalidOperationException or NotSupportedException or CheckException or
        System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException or BadImageFormatException;

    internal static void CheckSwitchOffline()
    {
        const string example = "5dc91db45dc14bf0aabd94ef1e87ebdf";
        if (!ValidSwitchId(example) || ValidSwitchId(example + "0") || ValidSwitchId("../" + example) ||
            ValidSwitchId(example.ToUpperInvariant()) ||
            AllowedName("profiles.json", "portable") || AllowedName("runtime/../FlintBox.exe", "offline"))
            throw new InvalidDataException("Application switch input validation.");
    }
}
