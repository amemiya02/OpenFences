using System.Runtime.InteropServices;
using OpenFences.Core;
using OpenFences.Interop;

namespace OpenFences.Desktop;

/// <summary>The monitors and their work areas. Asked once, until Windows says that something changed.</summary>
internal static unsafe class Monitors
{
    private static List<MonitorDesc>? s_all;
    [ThreadStatic] private static List<MonitorDesc>? s_found;

    public static IReadOnlyList<MonitorDesc> All => s_all ??= Enumerate();
    public static MonitorDesc Primary => All.FirstOrDefault(m => m.Primary) ?? All[0];

    /// <summary>A monitor, its resolution, its scaling or the taskbar changed.</summary>
    public static void Changed() => s_all = null;

    /// <summary>The monitor that shows most of the rectangle, or the nearest one.</summary>
    public static MonitorDesc Of(RectI r) => All.MaxBy(m => (Overlap(m.Bounds, r), -Distance(m.Bounds, r)))!;

    private static long Overlap(RectI a, RectI b) =>
        (long)Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X)) * Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y));

    private static long Distance(RectI a, RectI b)
    {
        long dx = Math.Max(0, Math.Max(a.X - b.Right, b.X - a.Right)), dy = Math.Max(0, Math.Max(a.Y - b.Bottom, b.Y - a.Bottom));
        return dx * dx + dy * dy;
    }

    private static List<MonitorDesc> Enumerate()
    {
        s_found = [];
        Native.EnumDisplayMonitors(0, 0, &Found, 0);
        if (s_found.Count == 0)
        {
            var vs = Native.VirtualScreen();
            var r = RectI.FromLTRB(vs.Left, vs.Top, vs.Right, vs.Bottom);
            s_found.Add(new MonitorDesc("", r, r, 96, true));
        }
        return s_found;
    }

    [UnmanagedCallersOnly]
    private static int Found(nint mon, nint hdc, RECT* rc, nint data)
    {
        MONITORINFOEXW mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (Native.GetMonitorInfoW(mon, &mi))
            s_found!.Add(new MonitorDesc(new string(mi.szDevice), ToRect(mi.rcMonitor), ToRect(mi.rcWork),
                Native.GetDpiForMonitor(mon, Native.MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 ? dpi : 96, (mi.dwFlags & 1) != 0));
        return 1;
    }

    private static RectI ToRect(RECT r) => RectI.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
}
