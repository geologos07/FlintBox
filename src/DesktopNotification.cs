// SPDX-License-Identifier: MPL-2.0
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace FlintBox;

// Shell_NotifyIcon needs a registration to deliver a Windows notification.
// It belongs to one alert, never to the lifetime of the monitor.
internal sealed class DesktopNotification : IDisposable
{
    const int Add = 0, Delete = 2;
    const int Message = 1, Icon = 2, State = 8, Info = 16, Hidden = 1;
    const int Callback = 0x8000 + 0x46B;
    const int BalloonHide = 0x403, BalloonTimeout = 0x404, BalloonClick = 0x405;
    const int GetIcon = 0x7F;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Tray
    {
        public int Size;
        public IntPtr Window;
        public int Id, Flags, Callback;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public int State, Mask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public int Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public int Kind;
        public Guid Guid;
        public IntPtr Balloon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool Shell_NotifyIcon(int action, ref Tray data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr param, IntPtr data);

    delegate bool ShellCall(int action, ref Tray data);
    readonly ShellCall shell;
    readonly HwndSource? source;
    readonly DispatcherTimer expiry = new() { Interval = TimeSpan.FromSeconds(15) };
    Tray current;
    int serial;
    bool disposed;

    internal DesktopNotification(Window window) : this(Shell_NotifyIcon)
    {
        source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        source?.AddHook(OnMessage);
    }

    DesktopNotification(ShellCall shell)
    {
        this.shell = shell;
        expiry.Tick += (_, _) => Clear();
    }

    internal void Show(string text)
    {
        if (disposed || source == null || source.IsDisposed) return;
        // Borrow the WPF window's icon. Windows owns the handle.
        var icon = SendMessage(source.Handle, GetIcon, 0, 0);
        if (icon == 0) icon = SendMessage(source.Handle, GetIcon, 1, 0);
        Publish(source.Handle, icon, text);
    }

    void Publish(IntPtr window, IntPtr icon, string text)
    {
        Clear();
        current = new Tray
        {
            Size = Marshal.SizeOf<Tray>(), Window = window, Id = ++serial,
            Flags = Message | State | Info | (icon == 0 ? 0 : Icon), Callback = Callback,
            State = Hidden, Mask = Hidden, Icon = icon, Title = "FlintBox",
            Info = text[..Math.Min(254, text.Length)], Kind = 1
        };
        // Explorer can suppress alerts or omit the dismissal callback.
        if (shell(Add, ref current)) expiry.Start();
        else current = default;
    }

    IntPtr OnMessage(IntPtr hwnd, int message, IntPtr id, IntPtr code, ref bool handled)
    {
        // Default NOTIFYICONDATA version uses wParam for the icon ID.
        if (message == Callback && hwnd == current.Window && id == current.Id &&
            (int)code is BalloonHide or BalloonTimeout or BalloonClick)
        {
            handled = true;
            Clear();
        }
        return 0;
    }

    void Clear()
    {
        expiry.Stop();
        if (current.Window == 0) return;
        var previous = current;
        current = default;
        shell(Delete, ref previous);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Clear();
        if (source is { IsDisposed: false }) source.RemoveHook(OnMessage);
    }

    internal static void CheckOffline()
    {
        var ids = new HashSet<int>();
        bool allow = true, handled = false;
        using var test = new DesktopNotification((int action, ref Tray data) =>
        {
            if (action == Delete)
            {
                if (!ids.Remove(data.Id)) throw new InvalidOperationException("Duplicate deletion");
                return true;
            }
            if (action != Add || data.State != Hidden || data.Mask != Hidden ||
                data.Flags != (Message | State | Info | Icon) || data.Callback != Callback ||
                data.Icon != 2 || data.Title != "FlintBox" || data.Info.Length > 254 || ids.Count > 0)
                throw new InvalidOperationException("Notification registration");
            return allow && ids.Add(data.Id);
        });
        foreach (var code in new[] { BalloonHide, BalloonTimeout, BalloonClick })
        {
            test.Publish(1, 2, new string('x', 300));
            int old = test.current.Id;
            test.Publish(1, 2, "FlintBox");
            handled = false;
            test.OnMessage(1, Callback, old, code, ref handled);
            if (handled || !test.expiry.IsEnabled || ids.Count != 1) throw new InvalidOperationException("Stale notification");
            test.OnMessage(1, Callback, test.current.Id, code, ref handled);
            if (!handled || test.expiry.IsEnabled || ids.Count != 0) throw new InvalidOperationException("Notification cleanup");
        }
        allow = false;
        test.Publish(1, 2, "FlintBox");
        if (test.expiry.IsEnabled || test.current.Window != 0) throw new InvalidOperationException("Shell failure");
        allow = true;
        test.Publish(1, 2, "FlintBox");
        test.Dispose();
        if (test.expiry.IsEnabled || ids.Count != 0) throw new InvalidOperationException("Window cleanup");
    }
}
