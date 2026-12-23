using System.Runtime.InteropServices;
using OpenFences.App;
using OpenFences.Interop;

namespace OpenFences.Desktop;

/// <summary>
/// A desktop refresh (F5, or one Explorer performs itself) moves every off-screen icon back into
/// view, whatever the alignment settings (measured). While rebuilding, the desktop list view raises a burst
/// of accessibility events (CREATE ×n, DESTROY, REORDER). An out-of-context WinEvent hook (nothing is
/// injected into Explorer) turns that burst into one timer message, so escaped icons are hidden again
/// within a fraction of a second.
/// </summary>
internal sealed unsafe class DesktopRefreshHook(nint window, nuint timer) : IDisposable
{
    private const int SettleMs = 120;
    private static nint s_listView, s_window;
    private static nuint s_timer;
    private nint _hook;

    /// <summary>Does nothing if it watches this list view already.</summary>
    public void Watch(in DesktopHandles desktop)
    {
        if (AppPaths.Sandbox || (_hook != 0 && desktop.ListView == s_listView)) return;
        Dispose();
        if (!desktop.IsValid) return;
        (s_listView, s_window, s_timer) = (desktop.ListView, window, timer);
        uint tid = Native.GetWindowThreadProcessId(desktop.ListView, out uint pid);
        _hook = Native.SetWinEventHook(Native.EVENT_OBJECT_CREATE, Native.EVENT_OBJECT_REORDER, 0,
            &OnEvent, pid, tid, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        if (_hook == 0) Log.Error("Could not watch the desktop for refreshes; relying on the periodic check.");
    }

    /// <summary>Runs on the UI thread: out-of-context hooks are delivered through the message loop.</summary>
    [UnmanagedCallersOnly]
    private static void OnEvent(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == s_listView) Native.SetTimer(s_window, s_timer, SettleMs, 0); // re-arming it debounces the burst
    }

    public void Dispose()
    {
        if (_hook != 0) Native.UnhookWinEvent(_hook);
        _hook = 0;
    }
}
