// SPDX-License-Identifier: MPL-2.0
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FlintBox;

internal sealed class LocalPty : IDisposable
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateSuspended = 0x00000004;
    private static readonly IntPtr PseudoConsoleAttribute = new(0x00020016);
    private readonly object gate = new();
    private IntPtr console;

    internal Stream Input { get; }
    internal Stream Output { get; }
    internal Process Child { get; }

    internal LocalPty(ProcessStartInfo info, int columns, int rows)
    {
        var size = new Coord(columns, rows);
        var inputName = $"FlintBox-{Guid.NewGuid():N}";
        var outputName = $"FlintBox-{Guid.NewGuid():N}";
        var input = NewPipe(inputName, PipeDirection.Out);
        Input = input;
        try
        {
            var output = NewPipe(outputName, PipeDirection.In);
            Output = output;
            try
            {
                using var consoleInput = Connect(inputName, input, PipeDirection.In);
                using var consoleOutput = Connect(outputName, output, PipeDirection.Out);
                Marshal.ThrowExceptionForHR(CreatePseudoConsole(size, consoleInput.SafePipeHandle,
                    consoleOutput.SafePipeHandle, 0, out console));
                Child = StartChild(info, console);
            }
            catch
            {
                output.Dispose();
                if (console != IntPtr.Zero)
                    ClosePseudoConsole(console);
                throw;
            }
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    internal void Resize(int columns, int rows)
    {
        var size = new Coord(columns, rows);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(console == IntPtr.Zero, this);
            Marshal.ThrowExceptionForHR(ResizePseudoConsole(console, size));
        }
    }

    public void Dispose()
    {
        IntPtr handle;
        lock (gate)
        {
            handle = console;
            if (handle == IntPtr.Zero)
                return;
            console = IntPtr.Zero;
        }

        // Closing the host endpoints cancels pending I/O and lets older ConPTY versions close without draining output.
        Output.Dispose();
        Input.Dispose();
        try
        {
            if (!Child.HasExited)
                Child.Kill();
        }
        catch (InvalidOperationException) when (Child.HasExited)
        {
        }
        catch (Win32Exception) when (Child.HasExited)
        {
        }
        finally
        {
            ClosePseudoConsole(handle);
            Child.Dispose();
        }
    }

    private static NamedPipeServerStream NewPipe(string name, PipeDirection direction) =>
        new(name, direction, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static NamedPipeClientStream Connect(string name, NamedPipeServerStream server, PipeDirection direction)
    {
        // The console side must use synchronous handles. The host side uses overlapped I/O for cancellation.
        var client = new NamedPipeClientStream(".", name, direction, PipeOptions.None);
        try
        {
            client.Connect(0);
            server.WaitForConnection();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static Process StartChild(ProcessStartInfo info, IntPtr console)
    {
        nuint attributesSize = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributesSize);
        if (attributesSize == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var attributes = Marshal.AllocHGlobal(checked((nint)attributesSize));
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref attributesSize))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!UpdateProcThreadAttribute(attributes, 0, PseudoConsoleAttribute, console,
                        (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                var startup = new StartupInfoEx
                {
                    Startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>() },
                    Attributes = attributes
                };
                var commandLine = new StringBuilder();
                AppendArgument(commandLine, info.FileName);
                foreach (var argument in info.ArgumentList)
                {
                    commandLine.Append(' ');
                    AppendArgument(commandLine, argument);
                }

                var variables = info.Environment.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase);
                var environment = Marshal.StringToHGlobalUni(string.Join('\0',
                    variables.Select(entry => $"{entry.Key}={entry.Value}")) + "\0");
                try
                {
                    if (!CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                            ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateSuspended,
                            environment, string.IsNullOrEmpty(info.WorkingDirectory) ? null : info.WorkingDirectory,
                            ref startup, out var created))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    return ResumeChild(created);
                }
                finally
                {
                    Marshal.FreeHGlobal(environment);
                }
            }
            finally
            {
                DeleteProcThreadAttributeList(attributes);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
        }
    }

    private static Process ResumeChild(ProcessInfo created)
    {
        using var processHandle = new SafeProcessHandle(created.Process, ownsHandle: true);
        using var threadHandle = new SafeWaitHandle(created.Thread, ownsHandle: true);
        Process? child = null;
        try
        {
            child = Process.GetProcessById(created.ProcessId);
            _ = child.SafeHandle;
            if (ResumeThread(threadHandle) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return child;
        }
        catch
        {
            TerminateProcess(processHandle, 1);
            child?.Dispose();
            throw;
        }
    }

    private static void AppendArgument(StringBuilder commandLine, string argument)
    {
        if (argument.Length > 0 && !argument.Any(character => char.IsWhiteSpace(character) || character == '"'))
        {
            commandLine.Append(argument);
            return;
        }

        commandLine.Append('"');
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            commandLine.Append('\\', character == '"' ? 2 * backslashes + 1 : backslashes);
            commandLine.Append(character);
            backslashes = 0;
        }

        commandLine.Append('\\', 2 * backslashes);
        commandLine.Append('"');
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord
    {
        private readonly short columns;
        private readonly short rows;

        internal Coord(int columns, int rows)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, short.MaxValue);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, short.MaxValue);
            this.columns = (short)columns;
            this.rows = (short)rows;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        internal int Size;
        private IntPtr reserved, desktop, title;
        private uint x, y, xSize, ySize, xCharacters, yCharacters, fillAttribute, flags;
        private ushort showWindow, reservedSize;
        private IntPtr reservedBytes, standardInput, standardOutput, standardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        internal StartupInfo Startup;
        internal IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal IntPtr Process;
        internal IntPtr Thread;
        internal int ProcessId;
        private int threadId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int CreatePseudoConsole(Coord size, SafePipeHandle input, SafePipeHandle output,
        uint flags, out IntPtr console);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int ResizePseudoConsole(IntPtr console, Coord size);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void ClosePseudoConsole(IntPtr console);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value,
        nuint size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? currentDirectory,
        ref StartupInfoEx startup, out ProcessInfo process);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}
