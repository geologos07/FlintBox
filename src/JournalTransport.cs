// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Text;

namespace FlintBox;

public sealed partial class Router
{
    private const string JournalReady = "FLINTBOX-JOURNAL-READY";

    internal static async Task JournalFollow(Profile profile, string? password, Action<string> accept,
        Action ready, CancellationToken token)
    {
        const string script = """
            export LC_ALL=C
            command -v logread >/dev/null 2>&1 || exit 127
            printf '%s\n' FLINTBOX-JOURNAL-READY
            exec 3<&0
            logread -l 800 -f </dev/null 3<&- 2>/dev/null &
            reader=$!
            ( IFS= read -r unused <&3; kill "$reader" 2>/dev/null ) &
            watcher=$!
            trap 'kill "$reader" "$watcher" 2>/dev/null' EXIT
            trap 'exit 1' HUP INT TERM
            wait "$reader"
            """;
        var (session, _) = await Connect<bool>(profile, password, token, null, null, async (ssh, ct) =>
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            var reader = new JournalLineReader(ssh.process.StandardOutput, requireNewline: true);
            string? first;
            try
            {
                using var timeout = startup.Token.Register(ssh.StopJournal);
                first = await reader.Read(startup.Token);
                startup.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("Истекло время ожидания logread.");
            }
            if (first != JournalReady)
            {
                await ssh.JournalExit(ct, "logread недоступен.");
                throw new IOException("logread вернул неожиданный ответ.");
            }
            using var stop = ct.Register(ssh.StopJournal);
            ready();
            while (await reader.Read(ct) is { } line)
                accept(line);
            await ssh.JournalExit(ct, "Источник недоступен. Поток logread завершился с ошибкой.");
            throw new IOException("Источник недоступен. Поток logread завершился.");
        }, "sh -c " + AdminQuote(script));
        session.Dispose();
    }

    internal static async Task<IReadOnlyList<string>> JournalKernel(Profile profile, string? password,
        CancellationToken token)
    {
        const string script = "export LC_ALL=C; dmesg -r 2>/dev/null || dmesg 2>/dev/null";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var (session, rows) = await Connect(profile, password, limit.Token, null, null, async (ssh, ct) =>
        {
            using var stop = ct.Register(ssh.StopJournal);
            ssh.process.StandardInput.Close();
            var recent = new Queue<string>();
            var reader = new JournalLineReader(ssh.process.StandardOutput);
            while (await reader.Read(ct) is { } value)
            {
                if (recent.Count == JournalHistory.ReplayLimit) recent.Dequeue();
                recent.Enqueue(value);
            }
            await ssh.JournalExit(ct, "dmesg недоступен.");
            return recent.ToArray();
        }, "sh -c " + AdminQuote(script));
        using (session) return rows;
    }

    // A pending synchronous Windows pipe read may outlive token cancellation.
    private void StopJournal()
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private async Task JournalExit(CancellationToken token, string failure)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        await process.WaitForExitAsync(limit.Token);
        if (process.ExitCode == 255)
        {
            var failureMessage = await ReadSshError(token);
            if (errors.IsCompletedSuccessfully &&
                (errors.Result.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                 errors.Result.Contains("host key", StringComparison.OrdinalIgnoreCase) ||
                 errors.Result.Contains("REMOTE HOST", StringComparison.Ordinal)))
                throw new JournalSshRejected(failureMessage.Message);
            throw failureMessage;
        }
        if (process.ExitCode != 0) throw new IOException(failure);
    }
}

internal sealed class JournalSshRejected(string message) : IOException(message);

internal sealed class JournalLineReader(TextReader input, bool requireNewline = false)
{
    internal const int Limit = 8192;
    internal const string Oversized = "⟨Запись пропущена из-за размера⟩";

    private readonly char[] buffer = new char[4096];
    private readonly StringBuilder line = new();
    private int start;
    private int end;
    private bool oversized;

    internal async ValueTask<string?> Read(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (start == end)
            {
                end = await input.ReadAsync(buffer.AsMemory(), token);
                start = 0;
                if (end == 0) return !requireNewline && (line.Length > 0 || oversized) ? Complete() : null;
            }
            var newline = Array.IndexOf(buffer, '\n', start, end - start);
            int stop = newline < 0 ? end : newline;
            int length = stop - start;
            if (length > Limit - line.Length) oversized = true;
            if (!oversized) line.Append(buffer, start, length);
            start = newline < 0 ? end : newline + 1;
            if (newline >= 0) return Complete();
        }
    }

    private string Complete()
    {
        string value = oversized ? Oversized : line.ToString().TrimEnd('\r');
        line.Clear();
        oversized = false;
        return value;
    }
}
