// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;

namespace FlintBox;

// All input belongs to one SSH process. Nothing is replayed after reconnect.
internal sealed class TerminalSession
{
    internal const string Shell = """
        test -t 0 && test -t 1 || exit 70;
        export TERM=xterm-256color HISTFILE=/dev/null;
        for bash in /bin/bash /usr/bin/bash; do
          if [ -x "$bash" ]; then
            printf 'FlintBox | Bash | PTY\n';
            exec "$bash" --noprofile --norc -i;
          fi;
        done;
        printf 'FlintBox | sh | PTY\n';
        exec /bin/sh -i;
        """;
    internal const int MaximumInputLength = 65536;
    readonly Channel<string> keyboard = Channel.CreateBounded<string>(512);
    readonly object gate=new();
    LocalPty? console;
    int width, height;

    internal TerminalSession(int columns, int rows) => Resize(columns,rows);

    internal void Resize(int columns, int rows)
    {
        lock(gate)
        {
            width=Math.Clamp(columns,2,500);
            height=Math.Clamp(rows,2,250);
            console?.Resize(width,height);
        }
    }

    internal bool Send(string data) => data.Length <= MaximumInputLength && keyboard.Writer.TryWrite(data);

    async Task WriteInput(Stream input, CancellationToken token)
    {
        await foreach(var value in keyboard.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            await input.WriteAsync(Encoding.UTF8.GetBytes(value),token).ConfigureAwait(false);
            await input.FlushAsync(token).ConfigureAwait(false);
        }
    }

    static async Task ReadOutput(Stream output, Action<string> display, CancellationToken token)
    {
        using var reader = new StreamReader(output, new UTF8Encoding(false), false, 8192, leaveOpen: true);
        var buffer = new char[8192];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0)
                return;
            display(new string(buffer, 0, count));
        }
    }

    internal async Task Run(Profile profile, string? password, Action<string> display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        using var readStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var name="FlintBox-"+Guid.NewGuid().ToString("N");
        using var pipe=profile.PasswordMode ? new NamedPipeServerStream(name,PipeDirection.Out,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly) : null;
        var info=Router.SshStart(profile,password,name,true,null,null,Shell.Replace("\r","").Replace("\n"," "));
        LocalPty terminal;
        lock(gate) console=terminal=new LocalPty(info,width,height);
        using var scope=terminal;
        var authentication=pipe==null?Task.CompletedTask:AskPass.Send(pipe,password!,stop.Token);
        var writer=WriteInput(terminal.Input,stop.Token);
        var exit=terminal.Child.WaitForExitAsync(stop.Token);
        var output = ReadOutput(terminal.Output, display, readStop.Token);
        try
        {
            var completed = await Task.WhenAny(output, exit, writer, authentication).ConfigureAwait(false);
            if (completed == authentication && authentication.IsCompletedSuccessfully)
                completed = await Task.WhenAny(output, exit, writer).ConfigureAwait(false);

            if (completed == output)
            {
                await output.ConfigureAwait(false);
            }
            else
            {
                token.ThrowIfCancellationRequested();

                // ConPTY can keep its output pipe open after SSH exits. Preserve the active read and bound the drain.
                readStop.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    await output.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (readStop.IsCancellationRequested && !token.IsCancellationRequested)
                {
                }

                if (!exit.IsCompleted && completed != exit)
                    await completed.ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            await exit.WaitAsync(TimeSpan.FromSeconds(3),token).ConfigureAwait(false);
            if(terminal.Child.ExitCode!=0) throw new IOException("Сеанс SSH прерван.");
        }
        finally
        {
            lock(gate)console=null;
            stop.Cancel();
            readStop.Cancel();
            keyboard.Writer.TryComplete();
            try { await Task.WhenAll(output, exit, writer, authentication).ConfigureAwait(false); } catch when(stop.IsCancellationRequested) { }
        }
    }
}
