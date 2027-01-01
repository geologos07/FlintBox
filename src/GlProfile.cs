// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Text;

namespace FlintBox;

internal sealed partial class GlProfile
{
    internal static GlProfile? Manual(PlatformSample sample)
    {
        if (sample.FullAccess || !sample.Administrative || sample.Family != "GL.iNet" ||
            sample.Kernel.Length == 0 || !sample.Tools.Contains("ubus")) return null;
        var match = Identify(sample.Board, sample.Firmware);
        return match == Flint ? null : match;
    }
}

internal sealed record GlStatus(int? Wireless, int? Cable, bool? Mesh, bool? Dpi)
{
    internal const string End = "FBX_GL_END\n";
    internal static GlStatus Parse(GlProfile profile, string frame)
    {
        if (frame.Length > 256 || !frame.StartsWith("FBX_GL_V1\n", StringComparison.Ordinal) ||
            !frame.EndsWith(End, StringComparison.Ordinal) || profile == GlProfile.Flint)
            throw Invalid();
        int? wireless = null, cable = null;
        bool? mesh = null, dpi = null;
        var lines = frame.Split('\n');
        foreach (var line in lines[1..^2])
        {
            var fields = line.Split(' ');
            if (fields.Length != 2) throw Invalid();
            switch (fields[0])
            {
                case "wireless" when wireless == null: wireless = Count(fields[1]); break;
                case "cable" when cable == null: cable = Count(fields[1]); break;
                case "mesh" when mesh == null && profile.Mesh: mesh = Flag(fields[1]); break;
                case "dpi" when dpi == null: dpi = Flag(fields[1]); break;
                default: throw Invalid();
            }
        }
        if (wireless.HasValue != cable.HasValue) throw Invalid();
        return new(wireless, cable, mesh, dpi);
    }

    static int Count(string s) => ushort.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        && n.ToString(CultureInfo.InvariantCulture) == s ? n : throw Invalid();
    static bool Flag(string s) => s switch { "true" => true, "false" => false, _ => throw Invalid() };
    static PlatformRejected Invalid() => new("Сведения о службах GL.iNet не подтверждены. Войдите заново.");

    internal string Describe(GlProfile profile)
    {
        string clients = Wireless.HasValue ? $"Wi-Fi  ·  {Wireless}     Ethernet  ·  {Cable}" : "Клиенты  ·  нет данных";
        var mesh = !profile.Mesh ? "" : Mesh switch
        {
            true => "\nMesh  ·  настроена", false => "\nMesh  ·  не настроена", _ => "\nMesh  ·  нет данных"
        };
        var dpi = Dpi switch { true => "включён", false => "выключен", _ => "нет данных" };
        return $"{clients}{mesh}\nАнализ трафика (DPI)  ·  {dpi}";
    }
}

public sealed partial class Router
{
    internal async Task<string> ReadGlStatus(PlatformSample previous, CancellationToken token)
    {
        if (!BasicOnly || GlProfile.Manual(previous) is not { } expected)
            throw new PlatformRejected("Запрос служб для этого сеанса недоступен.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(14));
        var input = process.StandardInput;
        var output = process.StandardOutput;
        var frame = await ProbePlatform(input, output, true, limit.Token).ConfigureAwait(false);
        if (frame == null || GlProfile.Manual(PlatformSample.Parse(frame, previous)) != expected)
            throw new PlatformRejected("Сведения о платформе изменились. Войдите заново.");
        string script = "(\nexpected_board='" + expected.Board + "'\nexpected_gl='" + expected.Firmware +
            "'\n" + MaintenanceScript("gl-status.sh") + "\n) 2>/dev/null\nprintf 'FBX_GL_END\\n'\n";
        await input.WriteAsync(script.AsMemory(), limit.Token).ConfigureAwait(false);
        await input.FlushAsync(limit.Token).ConfigureAwait(false);
        var result = new StringBuilder();
        var buffer = new char[257];
        while (result.Length <= 256)
        {
            int read = await output.ReadAsync(buffer.AsMemory(), limit.Token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            result.Append(buffer, 0, read);
            if (result[^1] == '\n' && result.ToString().EndsWith(GlStatus.End, StringComparison.Ordinal))
            {
                var raw = result.ToString();
                GlStatus.Parse(expected, raw);
                return raw;
            }
        }
        throw new PlatformRejected("Превышен размер ответа служб GL.iNet.");
    }
}
