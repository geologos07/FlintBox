// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private bool CanEditNetwork() => session!=null && !failed && !Observation && !deviceOperation;

    internal string? RevisionPlatform(Profile expected)
    {
        if (profile != expected || session == null || failed ||
            (expected.VerifiedHostKey ?? expected.PinnedHostKey ?? expected.SessionHostKey) is null ||
            !Operations.Features.SupportedPlatform) return null;
        return RevisionWindow.PlatformIdentity("GL.iNet", Operations.Features.Board, Operations.Features.Firmware);
    }

    internal async Task<string> ApplyRevisionChange(Window owner, Profile expected, string platform, NetworkPlan plan,
        CancellationToken token)
    {
        if (RevisionPlatform(expected) != platform || plan.Config.Package != "dhcp" || plan.Verify is null || plan.Raw)
            throw new InvalidDataException("Плата, профиль или тип записи не подтверждены.");
        return await ApplyNetworkChange(owner, plan, token, async (password, ct) =>
        {
            if (RevisionPlatform(expected) != platform || !CanEditNetwork())
                throw new InvalidDataException("Сеанс изменился до сохранения.");
            await Router.CheckRevisionDns(expected, password, plan, ct);
        });
    }

    private NetworkSettingsDialog CreateNetworkDialog(string heading)
    {
        return new(heading,async (package,ct)=>{
            if (!GetOperationPassword(out var password)) throw new OperationCanceledException();
            return await Operations.ReadConfig(password,package,ct);
        },ApplyNetworkChange){ Owner=this };
    }

    private async Task<string> ApplyLanMigration(Window owner, NetworkConfig network, string address, string mask,
        CancellationToken token)
    {
        if (LocalObservation.BlockReason() is string block) throw new InvalidOperationException(block);
        if (!CanEditNetwork()) throw new InvalidOperationException("Нужно рабочее SSH-подключение без активного наблюдения.");
        var original = profile;
        if (original.SessionHostKey != null || original.AccessPoint?.Connection.SessionHostKey != null)
            throw new InvalidDataException("Для переноса LAN подключитесь с постоянным доверием к ключу устройства.");
        if (original.Address != LocalLan.Read(network).Address)
            throw new InvalidDataException("Профиль должен использовать текущий IPv4 LAN, чтобы проверить прямой доступ и восстановление.");
        if (!GetOperationPassword(out var password)) throw new OperationCanceledException();
        var auth = original with { PinnedHostKey = await LanHostPin.ReadKnownKey(original, token) };
        var operations = new DeviceOperations(auth, Operations.Features);
        var dhcp = await operations.ReadConfig(password, "dhcp", token);
        var firewall = await operations.ReadConfig(password, "firewall", token);
        var request = LanMigrationModel.Build(network, dhcp, firewall, address, mask, [], []);
        var next = auth with { Address = address, Secret = null, VerifiedHostKey = null };
        if (original.Secret is not null) next = next.WithPassword(password!);
        RequireLanProfile(Profiles.Load(), original, next);
        var preflight = await Router.CheckLanMigration(auth, password, request.Before, request.After, token);
        if (!preflight.Dependencies.Contains(dhcp.Digest + " /etc/config/dhcp", StringComparer.Ordinal) ||
            !preflight.Dependencies.Contains(firewall.Digest + " /etc/config/firewall", StringComparer.Ordinal))
            throw new InvalidDataException("DHCP или Firewall изменились во время проверки LAN. Откройте свежий снимок.");
        LanWindowsConnection.RequireReachable(preflight, request.Before, request.After);
        request = LanMigrationModel.Build(network, dhcp, firewall, address, mask, preflight.Dependencies, preflight.Policy);
        if (MessageBox.Show(owner, request.Plan.Description + "\n\n" +
            "Связь может прерваться, а клиентам DHCP может понадобиться переподключение. Для подтверждения FlintBox проверит новый адрес тем же ключом SSH. Без подтверждения роутер запустит откат через 60 секунд. Подтвердите завершение наблюдений.",
            "Разрешить смену IPv4 LAN", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            throw new OperationCanceledException();
        if (profile != original || !CanEditNetwork() || busy || LocalObservation.BlockReason() is not null)
            throw new InvalidOperationException("Состояние подключения изменилось или ещё идёт опрос. Повторите проверку LAN.");
        LanWindowsConnection.RequireReachable(preflight, request.Before, request.After);
        RequireLanProfile(Profiles.Load(), original, next);

        deviceOperation = true;
        timer.Stop();
        try
        {
            string ticket = Guid.NewGuid().ToString("N");
            string status;
            string platform = RevisionPlatform(original) ?? throw new InvalidDataException("Плата или ключ SSH не подтверждены.");
            await RevisionWindow.CaptureBeforeChangeAsync(auth, network, token, platform);
            await RevisionWindow.CaptureBeforeChangeAsync(auth, dhcp, token, platform);
            await RevisionWindow.CaptureBeforeChangeAsync(auth, firewall, token, platform);
            token.ThrowIfCancellationRequested();
            if (profile != original || failed || Observation || LocalObservation.BlockReason() is not null)
                throw new InvalidOperationException("Состояние сеанса изменилось при сохранении снимка LAN.");
            try { status = await operations.StartLanChange(password, request, ticket, token); }
            catch (Exception ex) when (LanConnectionInterrupted(ex, token)) { status = "STARTED"; }
            if (status != "STARTED") return Router.NetworkStatusText(status);

            status = await WaitForLanStatus(next, password, ticket, token, TimeSpan.FromSeconds(43), "STARTED", "UNKNOWN");
            if (status != "PENDING")
                return status is "STARTED" or "UNKNOWN" ?
                    $"FlintBox не получил подтверждённый новый SSH-сеанс на {address}. Дождитесь отката и подключитесь к {original.Address}." :
                    Router.NetworkStatusText(status);

            if (MessageBox.Show(owner, $"FlintBox подключился к {address} с тем же известным ключом SSH. " +
                "Сохранить IPv4 и маску? Если время истекло или вы откажетесь, роутер вернёт исходные настройки.",
                "Подтвердить по новому IPv4", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return "Изменение ожидает отката по таймеру. Подключение профиля осталось по прежнему IPv4.";
            if (Observation || LocalObservation.BlockReason() is not null)
                return "Началось наблюдение. Дождитесь отката.";
            token.ThrowIfCancellationRequested();
            try { status = await Router.NetworkChangeStatus(next, password, ticket, true, lifetime.Token, lan: true); }
            catch (Exception ex) when (LanConnectionInterrupted(ex, lifetime.Token)) { status = "PENDING"; }
            if (status == "PENDING")
                status = await WaitForLanStatus(next, password, ticket, lifetime.Token, TimeSpan.FromSeconds(10), "PENDING", "STARTED", "UNKNOWN");
            if (status != "CONFIRMED")
                return Router.NetworkStatusText(status) + " Сохранение IPv4 в профиле требует подтверждения роутера.";

            string outcome = $"LAN сохранена. Новый IPv4 {next.Address}/{request.After.Prefix}.";
            try
            {
                var store = Profiles.Load();
                store.Items[RequireLanProfile(store, original, next)] = next;
                store.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outcome += $" Windows не сохранила адрес в профиле. Укажите {next.Address} при следующем подключении после сверки ключа.";
            }
            profile = next;
            Address.Text = next.Address;
            SessionInfo.Text = $"{next.Name}\n{next.Login}@{next.Address}:{next.Port}\n{(next.PasswordMode ? "Пароль" : "SSH-ключ")}\nИнтервал опроса   {next.Seconds} с";
            session?.Dispose();
            reconnect = true;
            DeviceMonitor? opened = null;
            try
            {
                using var monitorLimit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                monitorLimit.CancelAfter(TimeSpan.FromSeconds(12));
                var ready = await DeviceOperations.For(next).OpenMonitor(password, monitorLimit.Token);
                opened = ready.Session;
                var telemetry = new Telemetry();
                var initial = telemetry.Parse(ready.Raw);
                parser = telemetry;
                session = opened;
                opened = null;
                reconnect = false;
                failed = false;
                Display(initial);
                ObserveMemory(ready.Raw);
            }
            catch (Exception ex) when (ex is IOException or FormatException or OperationCanceledException)
            {
                outcome += " Сеанс мониторинга нужно переподключить.";
            }
            finally { opened?.Dispose(); }
            return outcome;
        }
        finally
        {
            deviceOperation = false;
            if (!paused && !lifetime.IsCancellationRequested) timer.Start();
        }
    }

    private static int RequireLanProfile(Profiles store, Profile original, Profile next)
    {
        original = original.ForStorage();
        var matches = store.Items.Select((item, index) => (item, index)).Where(row => row.item == original).ToArray();
        if (matches.Length != 1)
            throw new IOException("Исходный профиль изменился или дублирован. Заново подключитесь из сохранённого профиля.");
        if (store.Items.Any(item => item != original && item.Address == next.Address && item.Port == next.Port) ||
            original.AccessPoint?.Connection.Address == next.Address)
            throw new IOException("Новый адрес уже указан у другого устройства в профилях FlintBox.");
        return matches[0].index;
    }

    private static bool LanConnectionInterrupted(Exception ex, CancellationToken token) =>
        !token.IsCancellationRequested && ex is (IOException or TimeoutException or OperationCanceledException);

    private static async Task<string> WaitForLanStatus(Profile target, string? password, string ticket,
        CancellationToken token, TimeSpan duration, params string[] transitional)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(duration);
        string status = transitional[0];
        try
        {
            while (true)
            {
                try
                {
                    status = await Router.NetworkChangeStatus(target, password, ticket, false, limit.Token, lan: true);
                    if (!transitional.Contains(status, StringComparer.Ordinal)) return status;
                }
                catch (Exception ex) when (LanConnectionInterrupted(ex, limit.Token)) { }
                await Task.Delay(TimeSpan.FromSeconds(2), limit.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return status; }
    }

    private Task<string> ApplyNetworkChange(Window owner,NetworkPlan plan,CancellationToken token) =>
        ApplyNetworkChange(owner, plan, token, null);

    private async Task<string> ApplyNetworkChange(Window owner, NetworkPlan plan, CancellationToken token,
        Func<string?, CancellationToken, Task>? check)
    {

        if (LocalObservation.BlockReason() is string block) throw new InvalidOperationException(block);
        if (!CanEditNetwork()) throw new InvalidOperationException("Нужны рабочее подключение и завершённое наблюдение.");
        if (MessageBox.Show(owner,$"{plan.Description}\n\nИзменение может временно нарушить связь. Без подтверждения через 60 секунд запустится откат. До его завершения не перезагружайте роутер и не отключайте питание. Подтвердите, что активные эксперименты завершены.",
            "Разрешить одно изменение",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)
            throw new OperationCanceledException();
        if (!GetOperationPassword(out var password) || !CanEditNetwork()) throw new OperationCanceledException();

        if (LocalObservation.BlockReason() is string reason) throw new InvalidOperationException(reason);
        string ticket=Guid.NewGuid().ToString("N");
        string status;
        if (!plan.Raw && RevisionWindow.SupportsPackage(plan.Config.Package))
        {
            var ownerProfile = profile;
            string platform = RevisionPlatform(ownerProfile) ?? throw new InvalidDataException("Плата или ключ SSH не подтверждены.");
            await RevisionWindow.CaptureBeforeChangeAsync(ownerProfile, plan.Config, token, platform);
            token.ThrowIfCancellationRequested();
            if (profile != ownerProfile || !CanEditNetwork() || LocalObservation.BlockReason() is not null)
                throw new InvalidOperationException("Состояние сеанса изменилось при сохранении снимка.");
        }
        if (check is not null) await check(password, token);
        try { status=await Operations.StartChange(password,plan,ticket,token); }
        catch (IOException) { status="STARTED"; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { status="STARTED"; }
        if (status!="STARTED") return Router.NetworkStatusText(status);
        for (int attempt=0;attempt<16;attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2),token);
            try
            {
                status=await Operations.ChangeStatus(password,ticket,false,token);
                if (status is not ("STARTED" or "UNKNOWN")) break;
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        if (status!="PENDING") return Router.NetworkStatusText(status)+(status=="STARTED"?
            " Подтверждение не отправлено. При разрыве связи действует таймер отката.":"");

        NetworkConfig? verified = null;
        if (plan.Verify is { } verify)
        {
            try
            {
                verified = await Operations.ReadConfig(password, plan.Config.Package, token);
                if (!verify(verified))
                    return "Повторное чтение выявило отличия от плана. Подтверждение не отправлено. Дождитесь отката.";
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or OperationCanceledException)
            {
                return "Не удалось сверить новое состояние. Подтверждение не отправлено. Дождитесь отката.";
            }
        }
        if (MessageBox.Show(owner,"SSH снова доступен. Проверьте нужные службы и только затем сохраните изменение. Если закрыть это окно или не ответить вовремя, роутер вернёт исходные настройки.",
            "Подтвердить новое состояние",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)
            return "Операция оставлена без подтверждения. Роутер вернёт прежние настройки по таймеру.";
        if (!CanEditNetwork() || LocalObservation.BlockReason()!=null)
            return "Состояние изменилось. Подтверждение не отправлено. Дождитесь отката.";
        if (check is not null && verified is not null)
        {
            try
            {
                var reread = await Operations.ReadConfig(password, plan.Config.Package, token);
                if (reread.Digest != verified.Digest || plan.Verify?.Invoke(reread) != true) return "Настройки изменились. Дождитесь отката.";
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or OperationCanceledException)
            { return "Проверка перед подтверждением не удалась. Дождитесь отката."; }
        }
        status=await Operations.ChangeStatus(password,ticket,true,token);

        if(status=="CONFIRMED" && !token.IsCancellationRequested)
        {
            if (verified != null && owner is NetworkSettingsDialog dialog) dialog.Confirmed?.Invoke(verified);
            if (plan.Config.Package == "gl-client")
            {
                panelRequest?.Cancel();
                panelRequest = null;
                PollDashboard();
            }
            _=Poll();
        }
        return Router.NetworkStatusText(status);
    }
}

internal sealed class NetworkSettingsDialog : Window
{
    private readonly StackPanel options=new();
    private readonly TextBlock notice=new(){TextWrapping=TextWrapping.Wrap,Margin=new(0,12,0,0)};
    private readonly CancellationTokenSource lifetime=new();
    private bool busy;

    internal Func<string,CancellationToken,Task<NetworkConfig>> Read { get; }
    internal Action<NetworkConfig>? Confirmed { get; set; }
    internal CancellationToken Token => lifetime.Token;

    internal NetworkSettingsDialog(string title,Func<string,CancellationToken,Task<NetworkConfig>> read,
        Func<Window,NetworkPlan,CancellationToken,Task<string>> apply)
    {
        Read=read;
        Apply=apply;
        Title=title;
        Width=640;
        Height=700;
        MinHeight=370;
        MinWidth=420;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        options.Margin=new(20);
        if(LocalObservation.BlockReason() is string reason) Explain(reason);
        Content=new ScrollViewer{Content=options,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        Closed+=(_,_)=>lifetime.Cancel();
    }

    internal Func<Window,NetworkPlan,CancellationToken,Task<string>> Apply { get; }
    internal void Clear()
    {
        options.Children.Clear();
        ShowMessage("");
    }
    internal void Explain(string text)
    {
        DetachNotice();
        options.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,4)});
        options.Children.Add(notice);
    }

    internal void Add(UIElement element)
    {
        DetachNotice();
        options.Children.Add(element);
        options.Children.Add(notice);
    }

    private void DetachNotice() => options.Children.Remove(notice);
    internal void ShowMessage(string text)
    {
        notice.Text=text;
        if(text.Length!=0) notice.BringIntoView();
    }

    internal TextBox Field(string label,string? content=null)
    {
        Explain(label);
        var input=new TextBox{Text=content??"",MinHeight=28,Margin=new(0,0,0,4),MaxLength=512};
        Add(input);
        return input;
    }

    internal T Select<T>(string label,T input) where T:ComboBox
    {
        Explain(label);
        input.MinHeight=28;
        Add(input);
        return input;
    }

    internal void Button(string caption,Func<CancellationToken,Task> click)
    {
        var button=new Button{Content=caption,MinHeight=30,Margin=new(0,6,0,0),HorizontalAlignment=HorizontalAlignment.Left,
            Padding=new(10,4,10,4)};
        Add(button);
        button.Click+=async(_,_)=>
        {
            if (busy) return;
            busy=true;
            options.IsEnabled=false;
            int original=options.Children.Count;
            try
            {
                await click(Token);
                if(original>0 && options.Children.Count>original && options.Children[original-1] is FrameworkElement first)
                    first.BringIntoView();
            }
            catch (OperationCanceledException) { ShowMessage("Операция отменена либо соединение истекло. Неподтверждённое изменение имеет таймер отката."); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { ShowMessage(ex.Message); }
            catch { ShowMessage("Результат не получен. Проверьте связь и состояние роутера."); }
            finally { options.IsEnabled=true;busy=false; }
        };
    }

    internal void ApplyButton(string caption,Func<NetworkPlan> plan) =>
        Button(caption,async ct=> ShowMessage(await Apply(this,plan(),ct)));
}


public sealed partial class Router
{
    internal static async Task CheckRevisionDns(Profile target, string? password, NetworkPlan plan, CancellationToken token)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(plan.Batch,
                @"\Aset dhcp\.(?:[A-Za-z0-9_]{1,128}|@dnsmasq\[[0-9]{1,6}\])\.(?:local_ttl|domainneeded)='[0-9]{1,5}'\n\z") ||
            !System.Text.RegularExpressions.Regex.IsMatch(plan.Config.Digest, @"\A[a-f0-9]{64}\z"))
            throw new InvalidDataException("Поле недоступно для восстановления.");
        const string verify = """
            supported || result PLATFORM
            src=/etc/config/dhcp
            safe_file "$src" && [ "$(digest "$src")" = "$expected" ] || result STALE
            [ -z "$(uci -q changes dhcp)" ] || result CONFLICT
            running=$(timeout -k 1 4 ubus call service list '{"name":"dnsmasq"}' | jsonfilter -e '@.dnsmasq.instances[*].running') || result UNSUPPORTED
            [ "$running" = true ] || result UNSUPPORTED
            records=$(uci -q export dhcp) || result SCHEMA
            printf '%s\n' "$records" | awk '
                $1=="config" {active=($2=="dnsmasq"); if(active)n++}
                active && $1=="list" && ($2=="domainneeded" || $2=="local_ttl") {bad=1}
                END{exit bad || n!=1}' || result SCHEMA
            [ "$(digest "$src")" = "$expected" ] || result STALE
            result OK
            """;
        var result = await RunNetworkScript(target, password, NetworkChangesScripts.Common +
            $"\nexpected='{plan.Config.Digest}'\n" + verify, token);
        if (result != "FBX_NET OK") throw new InvalidDataException("Не подтверждён скалярный параметр запущенного dnsmasq.");
    }
}
