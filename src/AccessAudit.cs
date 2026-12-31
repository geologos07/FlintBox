// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

public sealed partial class Router
{
    internal static Task<string> AuditLocalAccess(Profile profile, string? password, CancellationToken token) =>
        RunNetworkScript(profile, password, MaintenanceScript("access-audit.sh"), token);
}

internal sealed partial class DeviceOperations
{
    internal async Task<AccessAudit> AuditLocalAccess(string? password, CancellationToken token)
    {
        RequireUci(DeviceOperation.ConfigRead);
        return AccessAudit.Parse(await Router.AuditLocalAccess(Connection, password, token));
    }
}

internal sealed record AccessAudit(string Cloud, string Agent, string Web, string Ssh, string Ddns, string Wan)
{
    internal static AccessAudit Parse(string raw)
    {
        string[] fields = ["cloud", "web", "ssh", "ddns", "vendor", "agent", "wan"];
        string[] lines = raw.Replace("\r", "").TrimEnd('\n').Split('\n');
        if (lines.Length != fields.Length + 1 || lines[^1] != "end 1")
            throw new InvalidDataException("Снимок неполный");
        var values = new Dictionary<string, string>();
        foreach (var line in lines[..^1])
        {
            var pair = line.Split(' ');
            if (pair.Length != 2 || !fields.Contains(pair[0]) || !values.TryAdd(pair[0],pair[1]) ||
                (pair[0] == "wan" ? pair[1] is not ("none" or "on" or "unknown") : pair[1] is not ("off" or "on" or "unknown")))
                throw new InvalidDataException("Ответ вне формата");
        }
        // One known disabled service does not establish that the other one is disabled.
        string ddns = (values["ddns"], values["vendor"]) switch
        {
            ("on", _) or (_, "on") => "on",
            ("off","off") => "off",
            ("off", _) or (_, "off") => "partial",
            _ => "unknown"
        };
        return new(values["cloud"],values["agent"],values["web"],values["ssh"],ddns,values["wan"]);
    }

    internal bool Attention => Wan == "on" || Web == "on" || Ssh == "on" || Cloud == "on" || Agent == "on";
    internal static string Label(string state) => state switch
    {
        "on" => "включено", "off" => "выключено", "partial" => "часть служб отключена, остальные неизвестны",
        _ => "нет данных"
    };
}

public partial class MainWindow
{
    void OpenAccessAudit(object sender, RoutedEventArgs e) => OpenAccessAudit();

    void OpenAccessAudit()
    {
        var dialog = CreateAccessAudit();
        dialog.Owner = this;
        dialog.ShowDialog();
    }

    Window CreateAccessAudit()
    {
        var root = new StackPanel { Margin = new Thickness(22) };
        var body = new StackPanel();
        var refresh = new Button { Content = "Проверить на Flint", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,14,0,10) };
        var dialog = new Window
        {
            Title = "Доступ и безопасность", Width = 690, Height = 605, MinWidth = 480, MinHeight = 390,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        static void Line(Panel panel, string text, string brush = "Flint.Foreground", bool title = false)
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = title ? 18 : 14,
                FontWeight = title ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0,4,0,5) };
            block.SetResourceReference(TextBlock.ForegroundProperty, brush);
            panel.Children.Add(block);
        }
        Line(root,"Подключение FlintBox",title:true);
        Line(root,$"SSH   ·   {(profile.PasswordMode ? "Логин и пароль" : "SSH-ключ")}   ·   {profile.Address}:{profile.Port}");
        Line(root,"Другой профиль выбирается после отключения. Для MikroTik используется отдельный профиль SSH. Облачный вход и управление через внешний HTTPS в этой сборке недоступны.","Flint.Muted");
        Line(root,"На роутере",title:true);
        root.Children.Add(refresh);
        root.Children.Add(body);
        Line(root,"Проверяются локальные признаки в UCI и процессы. Правила WAN проверяются для входящих TCP 22, 80 и 443. Нестандартные порты, порядок правил, права в облаке и доступность из интернета требуют отдельной проверки. DDNS сам по себе не открывает доступ.","Flint.Muted");
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        bool closed = false;
        dialog.Closed += (_,_) => { closed = true; cancel.Cancel(); cancel.Dispose(); };
        bool Available() => session != null && !failed && !paused &&
            Operations.Features.Route(DeviceOperation.ConfigRead) == DeviceAccess.Uci;
        refresh.IsEnabled = Available();
        if (!refresh.IsEnabled) Line(body,"Нужен активный сеанс с подтверждённым чтением UCI для GL-MT6000 4.11.5.","Flint.Warning");
        refresh.Click += async (_,_) =>
        {
            body.Children.Clear();
            if (!Available()) { Line(body,"Нет свежих данных подключения.","Flint.Warning"); return; }
            var owner = session;
            refresh.IsEnabled = false;
            try
            {
                if (!GetOperationPassword(out var password)) { Line(body,"Проверка отменена."); return; }
                Line(body,"Читаем параметры на Flint…","Flint.Muted");
                var audit = await Operations.AuditLocalAccess(password,cancel.Token);
                if (closed) return;
                body.Children.Clear();
                if (owner != session || !Available()) { Line(body,"Сеанс изменился. Повторите проверку.","Flint.Warning"); return; }
                Line(body,$"Снимок на {DateTime.Now:HH:mm:ss}   ·   Только чтение","Flint.Accent");
                if (audit.Attention)
                    Line(body,"Проверьте разрешения удалённого управления. Найдены активные компоненты или разрешающие правила.","Flint.Warning");
                Line(body,$"GoodCloud   ·   {AccessAudit.Label(audit.Cloud)}");
                Line(body,"Агент gl-cloud / gl-mqtt   ·   " + (audit.Agent switch { "on"=>"процесс обнаружен", "off"=>"процесс не обнаружен", _=>"нет данных" }));
                Line(body,$"Облачный веб-доступ   ·   {AccessAudit.Label(audit.Web)}");
                Line(body,$"Облачный SSH   ·   {AccessAudit.Label(audit.Ssh)}");
                Line(body,$"DDNS   ·   {AccessAudit.Label(audit.Ddns)}");
                Line(body,"WAN   ·   " + (audit.Wan switch { "on"=>"есть разрешающие правила", "none"=>"явных разрешений на проверенных портах не найдено", _=>"нет данных" }));
            }
            catch (Exception)
            {
                if (!closed) { body.Children.Clear(); Line(body,"Не удалось получить полный снимок. Проверьте соединение и права.","Flint.Warning"); }
            }
            finally { if (!closed) refresh.IsEnabled = Available(); }
        };
        return dialog;
    }

    void CheckAccessAuditOffline()
    {
        const string input="cloud off\nweb unknown\nssh off\nddns off\nvendor unknown\nagent off\nwan none\nend 1";
        var sample=AccessAudit.Parse(input);
        if (sample.Attention || sample.Ddns!="partial" || sample.Web!="unknown" ||
            !AccessAudit.Parse(input.Replace("wan none","wan on")).Attention ||
            !AccessAudit.Parse(input.Replace("web unknown","web on")).Attention ||
            AccessAudit.Parse(input.Replace("vendor unknown","vendor on")).Ddns!="on")
            throw new InvalidOperationException("Access state");
        foreach (var bad in new[] {input[..^2],input.Replace("web unknown","wan none"),input.Replace("agent off","agent true")})
        {
            try { AccessAudit.Parse(bad); throw new InvalidOperationException("Malformed access snapshot"); }
            catch (InvalidDataException) {}
        }
        var preview=CreateAccessAudit();
        var content=(FrameworkElement)preview.Content;
        content.Measure(new Size(480,390)); content.Arrange(new Rect(0,0,480,390));
        if (((StackPanel)((ScrollViewer)content).Content).Children.OfType<Button>().Single().IsEnabled)
            throw new InvalidOperationException("Offline access audit");
        preview.Close();
    }
}
