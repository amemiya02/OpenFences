using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenFences.Interop;

namespace OpenFences.App;

/// <summary>Minimal Win32 window base: one shared class, instance dispatch via GWLP_USERDATA.</summary>
public abstract unsafe class Win32Window : IDisposable
{
    private const string ClassName = "OpenFences.Window";
    private static bool s_registered;
    private GCHandle _self;

    public nint Hwnd { get; private set; }

    protected void Create(uint exStyle, uint style, int x, int y, int w, int h, nint parent, string? title = null)
    {
        EnsureClass();
        _self = GCHandle.Alloc(this);
        Hwnd = Native.CreateWindowExW(exStyle, ClassName, title, style, x, y, w, h, parent, 0,
            Native.GetModuleHandleW(null), GCHandle.ToIntPtr(_self));
        if (Hwnd == 0)
        {
            _self.Free();
            throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastPInvokeError()}).");
        }
    }

    private static void EnsureClass()
    {
        if (s_registered) return;
        fixed (char* name = ClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = 0x0008, // CS_DBLCLKS
                lpfnWndProc = &WndProc,
                hInstance = Native.GetModuleHandleW(null),
                hCursor = Native.LoadCursorW(0, Native.IDC_ARROW),
                lpszClassName = name,
            };
            Native.RegisterClassExW(&wc);
        }
        s_registered = true;
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint w, nint l)
    {
        if (msg == 0x0081 /*WM_NCCREATE*/)
        {
            nint self = *(nint*)l; // CREATESTRUCTW.lpCreateParams is the first field
            Native.SetWindowLongPtrW(hwnd, Native.GWLP_USERDATA, self);
            var win = (Win32Window)GCHandle.FromIntPtr(self).Target!;
            win.Hwnd = hwnd;
        }

        nint ud = Native.GetWindowLongPtrW(hwnd, Native.GWLP_USERDATA);
        if (ud == 0) return Native.DefWindowProcW(hwnd, msg, w, l);
        var target = (Win32Window)GCHandle.FromIntPtr(ud).Target!;
        try
        {
            nint r = target.OnMessage(msg, w, l, out bool handled);
            if (msg == Native.WM_DESTROY) target.OnDestroyed();
            return handled ? r : Native.DefWindowProcW(hwnd, msg, w, l);
        }
        catch (Exception ex)
        {
            // Never let an exception unwind into user32 (it would tear down Explorer's input queue).
            App.Log.Error($"WndProc 0x{msg:X4}", ex);
            return Native.DefWindowProcW(hwnd, msg, w, l);
        }
    }

    protected abstract nint OnMessage(uint msg, nint w, nint l, out bool handled);

    private void OnDestroyed()
    {
        Native.SetWindowLongPtrW(Hwnd, Native.GWLP_USERDATA, 0);
        Hwnd = 0;
        if (_self.IsAllocated) _self.Free();
        OnWindowDestroyed();
    }

    /// <summary>Called when the HWND is gone — including when Explorer destroys our parent.</summary>
    protected virtual void OnWindowDestroyed() { }

    public virtual void Dispose()
    {
        if (Hwnd != 0) Native.DestroyWindow(Hwnd);
    }
}

/// <summary>
/// Posts async continuations back onto the Win32 UI thread, so `await` in UI code resumes on the
/// message loop without any WinForms/WPF dependency.
/// </summary>
public sealed class Win32SyncContext : SynchronizationContext
{
    public const uint WM_DISPATCH = Native.WM_APP + 1;
    private readonly ConcurrentQueue<(SendOrPostCallback, object?)> _queue = new();
    private readonly nint _hwnd;

    public Win32SyncContext(nint hwnd) => _hwnd = hwnd;

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        Native.PostMessageW(_hwnd, WM_DISPATCH, 0, 0);
    }

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    public void Drain()
    {
        while (_queue.TryDequeue(out var item))
        {
            try { item.Item1(item.Item2); }
            catch (Exception ex) { App.Log.Error("UI continuation", ex); }
        }
    }
}

public static class Log
{
    private static readonly string s_path = AppPaths.File("openfences.log");
    private static readonly Lock s_lock = new();
    private const long MaxBytes = 1 << 20;
    private static bool s_sizeChecked;

    public static void Info(string msg) => Write("INFO", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex is null ? msg : $"{msg}: {ex}");

    private static void Write(string level, string msg)
    {
        try
        {
            lock (s_lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(s_path)!);
                if (!s_sizeChecked) // once per start is enough: a few lines a day
                {
                    s_sizeChecked = true;
                    if (new FileInfo(s_path) is { Exists: true, Length: > MaxBytes }) File.Move(s_path, s_path + ".old", overwrite: true);
                }
                File.AppendAllText(s_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        System.Diagnostics.Debug.WriteLine($"[{level}] {msg}");
    }
}
