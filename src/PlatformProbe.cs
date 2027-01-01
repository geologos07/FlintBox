// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Text;

namespace FlintBox;

internal sealed class PlatformRejected(string message) : IOException(message);

public sealed partial class Router
{
    static readonly string PlatformScript = MaintenanceScript("platform-probe.sh") + "\n";
    internal bool BasicOnly { get; private set; }

    // Only the login window can open a basic session. A reconnect of the full
    // dashboard must never interpret this response as a native snapshot.
    internal static async Task<string?> ProbePlatform(TextWriter input, TextReader output, bool basicOnly, CancellationToken token)
    {
        await input.WriteAsync(PlatformScript.AsMemory(), token).ConfigureAwait(false);
        await input.FlushAsync(token).ConfigureAwait(false);
        const string end = "FBX_PLATFORM_END\n";
        const int limit = 32768;
        var raw = new StringBuilder();
        var buffer = new char[1024];
        while (raw.Length < limit)
        {
            int n = await output.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            raw.Append(buffer, 0, n);
            if (raw.Length > limit) break;
            if (raw[^1] != '\n' || raw.Length < end.Length ||
                raw.ToString(raw.Length - end.Length, end.Length) != end) continue;
            var frame = raw.ToString();
            try
            {
                var sample = PlatformSample.Parse(frame);
                if (basicOnly && sample.FullAccess)
                    throw new PlatformRejected("Платформа изменилась. Войдите заново.");
                return sample.FullAccess ? null : frame;
            }
            catch (FormatException)
            {
                throw new PlatformRejected("Не удалось подтвердить OpenWrt или GL.iNet. Проверьте устройство и доступ к системным данным.");
            }
        }
        throw new PlatformRejected("Слишком большой ответ при определении платформы.");
    }

    internal static void CheckPlatformTransport()
    {
        const string basic = "FBX_PLATFORM_V1\nsystem Linux\nkernel 6.1\ndistro OpenWrt\nFBX_PLATFORM_END\n";
        const string full = "FBX_PLATFORM_V1\nsystem Linux\nkernel 6.1\nboard glinet,gl-mt6000\ngl 4.11.5\nuid 0\nFBX_PLATFORM_END\n";
        using var sent = new StringWriter();
        string? Probe(string text, bool locked = false) =>
            ProbePlatform(sent, new StringReader(text), locked, CancellationToken.None).GetAwaiter().GetResult();
        if (Probe(basic) != basic || Probe(basic, true) != basic || sent.ToString() != PlatformScript + PlatformScript ||
            Probe(full) != null) throw new InvalidDataException("Platform selection");
        foreach (var text in new[] { full, new string('a', 33000), "FBX_PLATFORM_V1\nsystem Linux\nFBX_PLATFORM_END\n" })
        {
            try { Probe(text, true); throw new InvalidDataException("Unexpected admission"); }
            catch (PlatformRejected) { }
        }
        try { Probe("FBX_PLATFORM_V1\n"); throw new InvalidDataException("Truncated reply"); }
        catch (EndOfStreamException) { }
    }
}
