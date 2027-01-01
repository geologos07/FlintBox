// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed record OpenWrtPage(NetworkConfig? Config, IReadOnlyList<OpenWrtField> Fields, string? Block);

// Explicit login only. No stored password, automatic reconnect or replay of a lost request.
internal sealed class OpenWrtSession : IDisposable
{
    readonly Func<string, CancellationToken, Task<string>> run;
    readonly Action close;
    readonly Func<string?> observation;
    readonly Func<NetworkConfig, CancellationToken, Task>? capture;
    readonly string? board;
    readonly Profile? profile;
    readonly string? revisionPlatform;
    readonly string? restriction;
    OpenWrtPage? current;
    bool closed;
    int busy;

    internal OpenWrtSession(Func<string, CancellationToken, Task<string>> run, Action dispose,
        string? restriction = null, Func<string?>? observe = null,
        Func<NetworkConfig, CancellationToken, Task>? capture = null, string? board = null,
        Profile? profile = null, string? revisionPlatform = null)
    {
        this.run = run;
        close = dispose;
        this.restriction = restriction;
        observation = observe ?? (() => LocalObservation.BlockReason());
        this.capture = capture;
        this.board = board;
        this.profile = profile;
        this.revisionPlatform = revisionPlatform;
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        current = null;
        close();
    }

    static (string Package, string Kind) Map(string group) => group switch
    {
        "Сеть" => ("network", "interface"),
        "DHCP" => ("dhcp", "dhcp"),
        "DNS" => ("dhcp", "dnsmasq"),
        "Wi-Fi" => ("wireless", "wifi-iface"),
        "Клиенты" => ("dhcp", "host"),
        _ => throw new InvalidDataException("Неизвестный раздел OpenWrt.")
    };

    static string Header(string group, string? board = null)
    {
        var (package, kind) = Map(group);
        return NetworkChangesScripts.Common + "\n" + Router.OpenWrtGuard +
            $"\npackage='{package}'\nkind='{kind}'\n" +
            (board is null ? "" : $"ow_board={NetworkInput.Quote(board)}\n");
    }

    void Enter()
    {
        if (closed) throw new InvalidDataException("Сеанс завершён. Подключитесь заново.");
        if (Interlocked.Exchange(ref busy, 1) != 0)
            throw new InvalidDataException("Дождитесь завершения операции.");
    }

    internal async Task<OpenWrtPage> ReadAsync(string group, CancellationToken token)
    {
        Enter();
        try
        {
            current = null;
            return current = await Snapshot(group, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { throw new InvalidDataException("Не удалось проверить настройки. Проверьте соединение и войдите повторно."); }
        finally { Volatile.Write(ref busy, 0); }
    }

    async Task<OpenWrtPage> Snapshot(string group, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (restriction != null) return new(null, [], restriction);
        var (package, _) = Map(group);
        var response = await run(Header(group, board) + "ow_read\n", token);
        if (response is "FBX_NET STALE" or "FBX_NET CONFLICT")
            return new(null, [], "Есть несохранённые или параллельные изменения UCI. Обновите данные позже.");
        if (response == "FBX_NET SCHEMA")
            return new(null, [], "В этом разделе нет подтверждённой скалярной схемы UCI.");
        int end = response.IndexOf('\n');
        if (end < 0 || response[..end] is not ("access ready" or "access readonly"))
            return new(null, [], "Не подтверждены методы ubus, права или служба выбранного раздела.");
        NetworkConfig config = Router.ParseNetworkConfig(package, response[(end + 1)..]);
        var fields = OpenWrtSettings.Fields(config).Where(f => f.Group == group).ToArray();
        string? block = !fields.Any(field => field.Writable) ? "В разделе доступны только сведения для чтения."
            : response[..end] != "access ready" ? "Недоступны средства безопасного применения и отката."
            : profile != null && revisionPlatform == null ? "Для записи требуются идентификатор платы и версия прошивки."
            : observation();
        return new(config, fields, block);
    }

    static string Encode(string data) => Convert.ToBase64String(Encoding.UTF8.GetBytes(data));

    internal static string Prepare(OpenWrtField field, string input, NetworkConfig config, string ticket, string? board = null)
    {
        if (!Regex.IsMatch(ticket, @"\A[a-f0-9]{32}\z")) throw new InvalidDataException();
        var plan = OpenWrtSettings.Plan(config, field, input);
        var header = Header(field.Group, board) +
            $"ow_path='{config.Package}.{NetworkInput.Section(field.Section)}.{NetworkInput.Name(field.Option)}'\n" +
            $"ow_value='{Encode(OpenWrtSettings.Target(field, input))}'\n";
        string worker = Encode((header + NetworkChangesScripts.Worker + "\n").Replace("\r", ""));
        return header + $"ticket='{ticket}'\nexpected='{config.Digest}'\npayload='{Encode(plan.Batch)}'\nworker='{worker}'\n" +
            NetworkChangesScripts.Prepare;
    }

    static string Status(string reply)
    {
        if (!Regex.IsMatch(reply, @"\AFBX_NET [A-Z_]{1,48}\z"))
            throw new InvalidDataException("Не удалось прочитать состояние операции.");
        return reply[8..];
    }

    internal async Task<string> ApplyAsync(OpenWrtPage page, OpenWrtField field, string input, bool writeAllowed,
        Func<TimeSpan,CancellationToken,Task<bool>> confirm, CancellationToken token)
    {
        Enter();
        bool started = false;
        try
        {
            var active = current;
            current = null;
            if (!writeAllowed || !ReferenceEquals(active, page) || restriction != null || page.Block != null ||
                page.Config is not { } config || !page.Fields.Contains(field))
                throw new InvalidDataException("Изменения запрещены или снимок устарел. Обновите раздел.");
            var plan = OpenWrtSettings.Plan(config, field, input);
            var fresh = await Snapshot(field.Group, token);
            if (fresh.Block != null || fresh.Config?.Digest != config.Digest || !fresh.Fields.Contains(field) || observation() != null)
                throw new InvalidDataException("Условия изменились. Применение отменено до записи. Обновите раздел.");
            if (capture is not null)
            {
                try { await capture(fresh.Config!, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                { throw new InvalidDataException("Не удалось сохранить защищённую версию. Запись заблокирована."); }
                if (closed || observation() != null) throw new InvalidDataException("Условия изменились после сохранения версии.");
            }
            string ticket = Guid.NewGuid().ToString("N");
            Task<string> Command(string operation) => run(NetworkChangesScripts.Common +
                $"\nticket='{ticket}'\noperation='{operation}'\n" + NetworkChangesScripts.Finish, token);
            async Task<string> Wait(string state, bool afterDecision)
            {
                var elapsed = Stopwatch.StartNew();
                while (state == "STARTED" || (afterDecision && state == "PENDING"))
                {
                    if (elapsed.Elapsed > TimeSpan.FromSeconds(35)) return "UNKNOWN";
                    await Task.Delay(450, token);
                    state = Status(await Command("status"));
                }
                return state;
            }
            var script = Prepare(field, input, fresh.Config, ticket, board);
            token.ThrowIfCancellationRequested();
            started = true;
            var state = await Wait(Status(await run(script, token)), false);
            string? trialDigest = null;
            bool accepted = false;
            if (state == "PENDING")
            {
                var trial = await Snapshot(field.Group, token);
                if (trial.Block == null && trial.Config is { } temporary && plan.Verify?.Invoke(temporary) == true)
                {
                    trialDigest = temporary.Digest;
                    var roundtrip = Stopwatch.StartNew();
                    var reply = await Command("remaining");
                    var time = Regex.Match(reply, @"\AFBX_NET LEFT_([1-9]|[1-5][0-9]|60)\z");
                    // Reserve time for the final remote guards and readback. A slow
                    // response must shorten the prompt rather than reset the timer.
                    if (time.Success)
                    {
                        var budget = TimeSpan.FromSeconds(Math.Min(40, int.Parse(time.Groups[1].Value) - 18)) - roundtrip.Elapsed;
                        if (budget > TimeSpan.Zero)
                        {
                            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                            limit.CancelAfter(budget);
                            try { accepted = await confirm(budget, limit.Token).WaitAsync(limit.Token); }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested) { accepted = false; }
                            if (limit.IsCancellationRequested || observation() != null) accepted = false;
                        }
                    }
                }
                if (accepted)
                {
                    var check = await Snapshot(field.Group, token);
                    if (check.Block != null || check.Config?.Digest != trialDigest || check.Config == null ||
                        plan.Verify?.Invoke(check.Config) != true || observation() != null) accepted = false;
                }
                token.ThrowIfCancellationRequested();
                state = await Wait(Status(await Command(accepted ? "confirm" : "cancel")), true);
            }
            if (state == "CONFIRMED" && accepted)
            {
                var saved = await Snapshot(field.Group, token);
                if (saved.Config is not null && saved.Config.Digest == trialDigest && plan.Verify?.Invoke(saved.Config) == true)
                    return "Изменение сохранено и проверено повторным чтением.";
                throw new InvalidDataException("Сохранение не удалось проверить. Перечитайте раздел до следующего действия.");
            }
            if (state == "ROLLED_BACK")
            {
                var restored = await Snapshot(field.Group, token);
                if (restored.Config?.Digest == config.Digest && restored.Fields.Contains(field))
                    return "Изменение отменено. Исходная конфигурация проверена повторным чтением.";
                throw new InvalidDataException("Откат не подтверждён повторным чтением. Проверьте настройки.");
            }
            if (state is "STALE" or "BUSY" or "CONFLICT" or "INVALID" or "SAME" or "ROLLBACK_FAILED" or "PORT_CONNECTED")
                throw new InvalidDataException(Router.NetworkStatusText(state));
            if (state is "ROUTING_GUARD" or "UNSUPPORTED" or "PLATFORM")
                throw new InvalidDataException("Проверка платформы, маршрутов или средств отката не пройдена.");
            throw new InvalidDataException("Итог не подтверждён. Перед новой попыткой проверьте состояние роутера.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (InvalidDataException) { throw; }
        catch
        {
            throw new InvalidDataException(started
                ? "Итог операции неизвестен. Без подтверждения через 60 секунд начнётся откат. Войдите заново и проверьте настройки."
                : "Не удалось сверить конфигурацию. Откройте сеанс заново.");
        }
        finally { Volatile.Write(ref busy, 0); }
    }

    internal void ShowDnsRevisions(System.Windows.Window owner)
    {
        if (profile is null) return;
        OpenWrtPage? latest = null;
        var window = new RevisionWindow(profile, async (_, token) =>
        {
            latest = await ReadAsync("DNS", token);
            return latest.Config ?? throw new InvalidDataException();
        }, () => revisionPlatform, async (dialog, plan, token) =>
        {
            var page = latest ?? throw new InvalidDataException();
            var match = Regex.Match(plan.Batch,
                @"\Aset dhcp\.([A-Za-z0-9_]{1,128}|@dnsmasq\[[0-9]{1,6}\])\.(domainneeded|local_ttl|cachesize)='([0-9]{1,5})'\n\z");
            if (!match.Success || page.Config?.Digest != plan.Config.Digest || page.Block != null)
                throw new InvalidDataException("Снимок устарел или запись недоступна.");
            var field = page.Fields.Single(item => item.Section == match.Groups[1].Value && item.Option == match.Groups[2].Value);
            bool Ask(string text) => System.Windows.MessageBox.Show(dialog, text, "Возврат поля DNS",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
            if (!Ask(plan.Description + "\nПрименить с автоматическим откатом при отсутствии подтверждения?"))
                return "Возврат отменён.";
            return await ApplyAsync(page, field, match.Groups[3].Value, true, (remaining, ct) => Task.FromResult(
                !ct.IsCancellationRequested && Ask($"Проверьте DNS. Сохранить результат в оставшиеся {Math.Floor(remaining.TotalSeconds)} с?") &&
                !ct.IsCancellationRequested), token);
        }, onlyPackage: "dhcp") { Owner = owner };
        window.ShowDialog();
    }
}

public sealed partial class Router
{
    internal static readonly string OpenWrtGuard = MaintenanceScript("openwrt-guard.sh");

    internal static async Task<(OpenWrtSession Session, PlatformSample Sample)> OpenStandard(Profile profile,
        string? password, CancellationToken token)
    {
        if ((profile.PinnedHostKey ?? profile.SessionHostKey ?? profile.VerifiedHostKey) is null)
            throw new IOException("Сначала подтвердите ключ SSH.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var (connection, sample) = await Connect(profile, password, limit.Token, null, null, async (router, ct) =>
        {
            try
            {
                var frame = await ProbePlatform(router.process.StandardInput, router.process.StandardOutput, false, ct);
                if (frame == null || !PlatformSample.Parse(frame).StandardOpenWrt)
                    throw new PlatformRejected("Для GL.iNet используйте обычную кнопку «Подключиться». Этот режим предназначен для стандартной OpenWrt.");
                return PlatformSample.Parse(frame);
            }
            catch (EndOfStreamException) { throw await router.ReadSshError(ct); }
        }, "sh", "-s");
        string? restriction = !sample.Administrative ? "Для настройки необходимы административные права."
            : !sample.Tools.Contains("uci") || !sample.Tools.Contains("ubus") ? "Не найдены обе утилиты uci и ubus."
            : null;
        // The isolated SSH fixture stores its keys and observation logs under the same test root.
        Func<string?>? observe = profile.Address == "127.0.0.1" && LanHostPin.LoopbackDirectory is { } lab
            ? () => LocalObservation.BlockReason(lab) : null;
        var identity = RevisionWindow.PlatformIdentity(sample.Family, sample.Board, sample.Firmware);
        return (new OpenWrtSession((script, ct) => connection.RunStandard(sample, script, ct),
            connection.Dispose, restriction, observe,
            (config, ct) => RevisionWindow.CaptureBeforeChangeAsync(profile, config, ct, identity),
            identity is null ? null : sample.Board, profile, identity), sample);
    }

    async Task<string> RunStandard(PlatformSample first, string script, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var input = process.StandardInput;
            var output = process.StandardOutput;
            var raw = await ProbePlatform(input, output, true, limit.Token);
            if (raw == null || !PlatformSample.Parse(raw, first).Administrative) throw new IOException();
            // The subshell contains 'exit' and 'set -eu'. A random frame terminator prevents
            // malformed data from desynchronizing the persistent SSH channel.
            var end = "\nFBX_END_" + Guid.NewGuid().ToString("N") + "\n";
            var command = "(\n" + script.Replace("\r", "") + "\n) 2>/dev/null\nprintf '%s' '" + end + "'\n";
            await input.WriteAsync(command.AsMemory(), limit.Token);
            await input.FlushAsync(limit.Token);
            var response = new StringBuilder();
            var buffer = new char[4096];
            while (response.Length <= 524288)
            {
                int n = await output.ReadAsync(buffer.AsMemory(), limit.Token);
                if (n == 0) break;
                response.Append(buffer, 0, n);
                if (response.Length >= end.Length && response[^1] == '\n' &&
                    response.ToString(response.Length - end.Length, end.Length) == end)
                    return response.ToString(0, response.Length - end.Length).TrimEnd('\n');
            }
            throw new IOException();
        }
        catch
        {
            Dispose();
            throw new IOException("Сеанс SSH прерван.");
        }
    }
}
