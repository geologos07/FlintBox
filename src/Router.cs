// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Security.Cryptography;

namespace FlintBox;

// OpenSSH starts a second copy of this executable as its one-shot askpass helper.
// The environment contains only the random pipe name. Never pass secrets via argv.
internal static class AskPass
{
    internal const string Variable = "FLINTBOX_ASKPASS_PIPE";

    internal static int Reply(string pipeName, string[] args)
    {
        if (!pipeName.StartsWith("FlintBox-", StringComparison.Ordinal) ||
            !args.Any(arg => arg.Contains("password", StringComparison.OrdinalIgnoreCase))) return 1;
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In,
                PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
            pipe.Connect(3000);
            using var output = Console.OpenStandardOutput();
            using var reader=new BinaryReader(pipe,Encoding.UTF8,true);
            int length=reader.ReadInt32();
            if(length<1 || length>4096)return 1;
            byte[] data=reader.ReadBytes(length);
            try { if(data.Length!=length)return 1; output.Write(data); }
            finally { CryptographicOperations.ZeroMemory(data); }
            output.WriteByte(10);
            output.Flush();
            return 0;
        }
        catch { return 1; }
    }

    internal static async Task Send(NamedPipeServerStream pipe, string password, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token);
        byte[] bytes = Encoding.UTF8.GetBytes(password);
        try {
            await pipe.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
            await pipe.WriteAsync(bytes, token);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

public sealed partial class Router : IDisposable
{
    static readonly string Discovery = MaintenanceScript("device-discovery.sh") + "\n";
    static readonly string PollScript = MaintenanceScript("device-status.sh") + "\n" + MaintenanceScript("snapshot.sh") + "\n";

    internal static string DeviceId(Profile profile) => $"{profile.Address}:{profile.Port}";

    private static string MaintenanceScript(string resource)
    {
        using var stream = typeof(Router).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing embedded script '{resource}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r", "", StringComparison.Ordinal);
    }

    private static string MaintenanceArg(string value) => AdminQuote(value);

    bool discoverySent;
    readonly Process process;
    readonly Task<string> errors;
    readonly bool useSudo, passwordMode;
    bool disposed;
    Router(Process ssh, bool useSudo, bool passwordMode)
    {
        process = ssh;
        errors = ssh.StandardError.ReadToEndAsync();
        this.useSudo = useSudo;
        this.passwordMode = passwordMode;
    }

    internal static async Task<(Router Session, string Raw)> Connect(Profile p, string? password,
        CancellationToken token, string? testHosts = null) =>
        await Connect(p, password, token, testHosts, null, static (session, ct) => session.Read(ct), "sh", "-s");

    internal static async Task<IReadOnlyList<Client>> ReadMikroTik(Profile p, string? password,
        CancellationToken token, string? hostKeyAlias = null)
    {
        p.ValidateAccessPoint();
        var (session, raw) = await Connect(p, password, token, null, hostKeyAlias,
            static (session, ct) => session.ReadMikroTikResponse(ct), MikroTik.Command);
        using (session)
            return MikroTik.Parse(raw);
    }

    internal static ProcessStartInfo SshStart(Profile p, string? password, string name, bool pty,
        string? testHosts, string? hostKeyAlias, params string[] command)
    {
        p.Validate();
        if (!p.PasswordMode && !File.Exists(p.Key)) throw new IOException("Закрытый ключ SSH не найден.");
        if (p.PasswordMode && (string.IsNullOrEmpty(password) || password.IndexOfAny(['\r','\n','\0']) >= 0))
            throw new IOException("Введите пароль без переносов строк.");
        var exe = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (!File.Exists(exe)) throw new IOException("Установите компонент Windows «Клиент OpenSSH».");
        var info = new ProcessStartInfo(exe) {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true,
            RedirectStandardOutput=true, RedirectStandardError=true,
            StandardInputEncoding=new UTF8Encoding(false), StandardOutputEncoding=Encoding.UTF8
        };
        void Add(params string[] args) { foreach (var arg in args) info.ArgumentList.Add(arg); }
        if (pty) { Add("-tt","-e","none"); info.Environment["TERM"]="xterm-256color"; }
        else Add("-T");
        Add("-F","none","-o","StrictHostKeyChecking=yes","-o","UpdateHostKeys=no",
            "-o","ConnectTimeout=5","-o","ServerAliveInterval=15","-o","ServerAliveCountMax=2",
            "-p",p.Port.ToString(),"-l",p.Login);
        if (hostKeyAlias is not null && p.PinnedHostKey is null && p.SessionHostKey is null && p.VerifiedHostKey is null)
        {
            if (hostKeyAlias.Length is 0 or > 253 || hostKeyAlias[0] == '-' ||
                hostKeyAlias.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
                throw new IOException("Недопустимый псевдоним ключа SSH.");
            Add("-o", "HostKeyAlias=" + hostKeyAlias);
        }
        if ((p.SessionHostKey ?? p.PinnedHostKey ?? p.VerifiedHostKey) is { } confirmed)
        {
            if (p.LoopbackHosts is not null || testHosts is not null)
                throw new InvalidOperationException("Для закреплённого ключа нужен отдельный файл OpenSSH.");
            var known = LanHostPin.KnownHostsFile(p);
            var algorithm = confirmed.Split(' ')[0];
            Add("-o", "HostKeyAlgorithms=" + (algorithm=="ssh-rsa" ? "rsa-sha2-512,rsa-sha2-256" : algorithm));
            Add("-o","UserKnownHostsFile=\""+known.Replace('\\','/')+"\"","-o","GlobalKnownHostsFile=none");
        }
        testHosts ??= p.LoopbackHosts;
        if (testHosts != null)
        {
            if (p.Address!="127.0.0.1") throw new InvalidOperationException();
            Add("-o","UserKnownHostsFile=\""+testHosts.Replace('\\','/')+"\"","-o","GlobalKnownHostsFile=none");
        }
        if(p.PasswordMode)
        {
            Add("-o","PreferredAuthentications=password","-o","PubkeyAuthentication=no",
                "-o","NumberOfPasswordPrompts=1","-o","BatchMode=no");
            info.Environment["SSH_ASKPASS"]=Environment.ProcessPath!;
            info.Environment["SSH_ASKPASS_REQUIRE"]="force";
            info.Environment["DISPLAY"]="flintbox:0";
            info.Environment[AskPass.Variable]=name;
        }
        else Add("-o","PreferredAuthentications=publickey","-o","BatchMode=yes","-o","IdentitiesOnly=yes","-i",p.Key);
        Add(p.Address);
        if (p.UseSudo)
        {
            // OpenSSH joins the remote command arguments with spaces before invoking the remote shell.
            var original = string.Join(' ', command);
            if (original.Length == 0) original = "exec /bin/sh -i";
            Add("sudo -n -H /bin/sh -c " + AdminQuote(original));
        }
        else Add(command);
        return info;
    }

    private static async Task<(Router Session, T Raw)> Connect<T>(Profile p, string? password,
        CancellationToken token, string? testHosts, string? hostKeyAlias,
        Func<Router, CancellationToken, Task<T>> read, params string[] command)
    {
        token.ThrowIfCancellationRequested();
        var name="FlintBox-"+Guid.NewGuid().ToString("N");
        using var pipe=p.PasswordMode ? new NamedPipeServerStream(name,PipeDirection.Out,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly) : null;
        var info=SshStart(p,password,name,false,testHosts,hostKeyAlias,command);
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(token);
        var session=new Router(Process.Start(info) ?? throw new IOException("Ошибка запуска OpenSSH."), p.UseSudo, p.PasswordMode);
        var sending=pipe==null?Task.CompletedTask:AskPass.Send(pipe,password!,cts.Token);
        try
        {
            var raw=await read(session, token);
            await sending.WaitAsync(TimeSpan.FromSeconds(2),token);
            return (session,raw);
        }
        catch { session.Dispose(); throw; }
        finally
        {
            cts.Cancel();
            if(sending.IsCompleted) _=sending.Exception;
        }
    }

    private async Task<string> ReadMikroTikResponse(CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(14));
        try
        {
            process.StandardInput.Close();
            var result = new StringBuilder();
            while (await process.StandardOutput.ReadLineAsync(cts.Token) is { } line)
            {
                if (line.Length > 1048576 - result.Length)
                    throw new FormatException("Ответ MikroTik превышает допустимый размер.");
                result.AppendLine(line);
            }
            await process.WaitForExitAsync(cts.Token);
            if (process.ExitCode == 0)
                return result.ToString();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Истекло время ожидания ответа MikroTik.");
        }
        catch (IOException)
        {
            // Report the same sanitized diagnostics for both SSH targets.
        }
        throw await ReadSshError(token);
    }

    public async Task<string> Read(CancellationToken token)
    {
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(14));
        try
        {
            if (!discoverySent)
            {
                var frame = await ProbePlatform(process.StandardInput, process.StandardOutput, BasicOnly, cts.Token);
                if (frame != null)
                {
                    BasicOnly = true;
                    return frame;
                }
                await process.StandardInput.WriteAsync(Discovery.AsMemory(),cts.Token);
                discoverySent = true;
            }
            await process.StandardInput.WriteAsync(PollScript.AsMemory(),cts.Token);
            await process.StandardInput.FlushAsync(cts.Token);
            var result=new StringBuilder();
            while(await process.StandardOutput.ReadLineAsync(cts.Token) is { } line)
            {
                if (line == "end") return result.ToString();
                if(result.Length>1048576) throw new FormatException();
                result.AppendLine(line);
            }
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        {
            Dispose();
            throw new IOException("Истекло время ожидания ответа роутера.");
        }
        catch(PlatformRejected) { Dispose(); throw; }
        catch(IOException) { }
        var failure = await ReadSshError(token);
        Dispose();
        throw failure;
    }

    private async Task<IOException> ReadSshError(CancellationToken token)
    {
        var err = await Task.WhenAny(errors, Task.Delay(750, token)) == errors ? await errors : "";
        token.ThrowIfCancellationRequested();
        if (useSudo && err.Split('\n').Any(line => line.StartsWith("sudo:", StringComparison.Ordinal) ||
            line.Contains("sudo: not found", StringComparison.Ordinal)))
            return new IOException("Не удалось запустить sudo -n на роутере. Проверьте настройку sudo без пароля для этой учётной записи.");
        return SshTrust.Failure(err, passwordMode);

    }

    public void Dispose()
    {
        if(disposed) return;
        disposed=true;
        try { if(!process.HasExited) process.Kill(true); }
        catch(InvalidOperationException){} catch(System.ComponentModel.Win32Exception){}
        process.Dispose();
    }
}
