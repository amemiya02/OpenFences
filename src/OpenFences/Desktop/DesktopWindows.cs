using System.Runtime.InteropServices;
using OpenFences.Interop;

namespace OpenFences.Desktop;

/// <summary>
/// Locates Explorer's desktop window hierarchy. Handles both layouts:
///  * Windows 11 24H2+ / default: Progman ▸ SHELLDLL_DefView ▸ SysListView32 (wallpaper WorkerW is a child of Progman)
///  * Legacy / wallpaper-engine layout: WorkerW ▸ SHELLDLL_DefView ▸ SysListView32
/// Fences are parented to SHELLDLL_DefView so they live *in* the desktop: they survive Win+D,
/// never float above applications, and move with the view if Explorer re-parents it.
/// </summary>
public readonly record struct DesktopHandles(nint Progman, nint DefView, nint ListView)
{
    public bool IsValid => DefView != 0 && Native.IsWindow(DefView) && ListView != 0;
}

public static unsafe class DesktopWindows
{
    [ThreadStatic] private static nint s_found;

    public static DesktopHandles Find()
    {
        nint progman = Native.FindWindowW("Progman", null);
        nint defView = progman != 0 ? Native.FindWindowExW(progman, 0, "SHELLDLL_DefView", null) : 0;
        if (defView == 0)
        {
            s_found = 0;
            Native.EnumWindows(&EnumProc, 0);
            defView = s_found;
        }
        nint list = defView != 0 ? Native.FindWindowExW(defView, 0, "SysListView32", null) : 0;
        return new DesktopHandles(progman, defView, list);
    }

    [UnmanagedCallersOnly]
    private static int EnumProc(nint hwnd, nint _)
    {
        nint dv = Native.FindWindowExW(hwnd, 0, "SHELLDLL_DefView", null);
        if (dv != 0) { s_found = dv; return 0; }
        return 1;
    }

    /// <summary>True when <paramref name="hwnd"/> is the desktop icon surface (or the view hosting it).</summary>
    public static bool IsDesktopSurface(nint hwnd, in DesktopHandles h) =>
        hwnd != 0 && (hwnd == h.ListView || hwnd == h.DefView || hwnd == h.Progman);

    /// <summary>
    /// True when Explorer's desktop SysListView32 currently has an item drop-highlighted (e.g. the
    /// Recycle Bin, a desktop folder, or an app shortcut that accepts drops).
    /// </summary>
    public static bool HasDropHighlightedItem(nint listView) =>
        listView != 0
        && Native.SendMessageTimeoutW(listView, Native.LVM_GETNEXTITEM, -1, Native.LVNI_DROPHILITED,
            Native.SMTO_ABORTIFHUNG, 100, out nint idx) != 0
        && idx >= 0;
}
