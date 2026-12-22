using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenFences.Interop;
using OpenFences.Shell;

namespace OpenFences.Desktop;

/// <summary>A desktop icon, or (<see cref="Stored"/>) a fenced file kept in the storage folder.</summary>
public sealed record DesktopItem(Pidl Pidl, string ParsingName, string DisplayName, POINT Position)
{
    public bool Stored { get; init; }
}

public sealed record DesktopSnapshot(IReadOnlyList<DesktopItem> Items, POINT Spacing, int IconSize, uint FolderFlags);

/// <summary>
/// Talks to Explorer's live desktop view (IFolderView2) on a dedicated STA thread.
///
/// Every call here is a cross-process COM round-trip into Explorer. Keeping them off the UI thread
/// means a busy or hung Explorer can never stall fence rendering or input. The view is re-acquired
/// transparently after Explorer restarts (RPC_E_DISCONNECTED and friends).
///
/// In <see cref="App.AppPaths.Sandbox"/> mode the snapshot is a plain listing of the stand-in folder,
/// and every call that would reach Explorer throws.
///
/// This is the documented, injection-free way to read and move desktop icons
/// (IShellWindows::FindWindowSW(SWC_DESKTOP) → IShellBrowser → IShellView → IFolderView2).
/// </summary>
public sealed class DesktopBridge : IDisposable
{
    private const int SWC_DESKTOP = 8, SWFO_NEEDDISPATCH = 1, CSIDL_DESKTOP = 0, VT_I4 = 3;
    private const uint SVGIO_ALLVIEW = 2;
    public const uint SVSI_POSITIONITEM = 0x80, SVSI_NOTAKEFOCUS = 0x40000000;
    public const uint FWF_AUTOARRANGE = 0x1, FWF_SNAPTOGRID = 0x4;
    private const uint SIGDN_NORMALDISPLAY = 0, SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000;

    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private IFolderView2? _view;

    public DesktopBridge()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "OpenFences.DesktopBridge" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void Run()
    {
        foreach (var work in _queue.GetConsumingEnumerable()) work();
        ComHelper.Dispose(_view);
    }

    public Task<T> InvokeAsync<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { tcs.SetResult(f()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    /// <summary>Runs <paramref name="f"/> against the view, re-acquiring once if Explorer went away.</summary>
    private T WithView<T>(Func<IFolderView2, T> f)
    {
        if (App.AppPaths.Sandbox) throw new InvalidOperationException("A sandbox must not touch Explorer's desktop.");
        for (int attempt = 0; ; attempt++)
        {
            try { return f(_view ??= Acquire()); }
            catch (Exception ex) when (attempt == 0 && ex is COMException or InvalidCastException or InvalidOperationException)
            {
                ComHelper.Dispose(_view);
                _view = null;
            }
        }
    }

    private static unsafe IFolderView2 Acquire()
    {
        var windows = ComHelper.Create<IShellWindows>(ShellGuids.CLSID_ShellWindows, Native.CLSCTX_ALL);
        try
        {
            VARIANT loc = default; loc.vt = VT_I4; loc.intVal = CSIDL_DESKTOP;
            VARIANT root = default;
            int hr = windows.FindWindowSW(&loc, &root, SWC_DESKTOP, out _, SWFO_NEEDDISPATCH, out nint disp);
            if (hr != 0 || disp == 0) throw new InvalidOperationException($"Desktop shell window not found (0x{hr:X8}).");

            var sp = ComHelper.Wrap<IShellServiceProvider>(disp);
            IShellBrowser? browser = null;
            try
            {
                Native.ThrowIfFailed(sp.QueryService(ShellGuids.SID_STopLevelBrowser, typeof(IShellBrowser).GUID, out nint pBrowser));
                browser = ComHelper.Wrap<IShellBrowser>(pBrowser);
                Native.ThrowIfFailed(browser.QueryActiveShellView(out nint pView));
                return ComHelper.Wrap<IFolderView2>(pView); // QI IShellView → IFolderView2 happens on cast
            }
            finally
            {
                ComHelper.Dispose(browser);
                ComHelper.Dispose(sp);
            }
        }
        finally { ComHelper.Dispose(windows); }
    }

    public Task<DesktopSnapshot> SnapshotAsync() => InvokeAsync(() =>
        App.AppPaths.SandboxDesktop is { } dir ? ListFolder(dir) : WithView(Snapshot));

    /// <summary>Sandbox: what Explorer's desktop would show if <paramref name="dir"/> were the Desktop folder.</summary>
    private static DesktopSnapshot ListFolder(string dir)
    {
        var items = new List<DesktopItem>();
        using var folder = FolderParser.Open(dir);
        foreach (var path in Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions())) // skips hidden and system entries
            if (DesktopStorage.Resolve(path, folder) is { } it) items.Add(it with { Stored = false });
        return new DesktopSnapshot(items, default, 48, 0);
    }

    private static unsafe DesktopSnapshot Snapshot(IFolderView2 view)
    {
        Native.ThrowIfFailed(view.ItemCount(SVGIO_ALLVIEW, out int count));
        var items = new List<DesktopItem>(count);
        for (int i = 0; i < count; i++)
        {
            if (view.Item(i, out nint p) < 0 || p == 0) continue;
            try
            {
                view.GetItemPosition(p, out POINT pos);
                string parsing = Native.SHGetNameFromIDList(p, SIGDN_DESKTOPABSOLUTEPARSING, out nint pn) >= 0 ? Native.TakeCoTaskString(pn) ?? "" : "";
                string display = Native.SHGetNameFromIDList(p, SIGDN_NORMALDISPLAY, out nint dn) >= 0 ? Native.TakeCoTaskString(dn) ?? parsing : parsing;
                if (parsing.Length > 0) items.Add(new DesktopItem(Pidl.FromNative(p), parsing, display, pos));
            }
            finally { Native.CoTaskMemFree(p); }
        }

        POINT spacing = default;
        view.GetSpacing(&spacing);
        int iconSize = view.GetViewModeAndIconSize(out _, out int sz) >= 0 ? sz : 48;
        view.GetCurrentFolderFlags(out uint flags);
        return new DesktopSnapshot(items, spacing, iconSize, flags);
    }

    /// <summary>
    /// Moves desktop icons. Returns the positions Explorer actually applied (read back);
    /// null where the read-back itself failed (e.g. the item was deleted meanwhile).
    /// </summary>
    public Task<POINT?[]> PositionAsync(IReadOnlyList<(Pidl Pidl, POINT Pt)> moves) => InvokeAsync(() => WithView(view =>
    {
        if (moves.Count == 0) return Array.Empty<POINT?>();
        var pidls = moves.Select(m => m.Pidl).ToArray();
        var pts = moves.Select(m => m.Pt).ToArray();
        unsafe
        {
            using var arr = new PidlArray(pidls);
            fixed (POINT* pp = pts)
                Native.ThrowIfFailed(view.SelectAndPositionItems(arr.Count, arr.Ptr, pp, SVSI_POSITIONITEM | SVSI_NOTAKEFOCUS));

            var actual = new POINT?[pidls.Length];
            for (int i = 0; i < pidls.Length; i++)
            {
                using var pin = pidls[i].Pin();
                actual[i] = view.GetItemPosition(pin.Ptr, out POINT p) >= 0 ? p : null;
            }
            return actual;
        }
    }));

    /// <summary>
    /// Cheap health check for parked icons: Explorer's folder flags plus the current position of
    /// each given item (null where the item no longer exists). One cross-process call per item.
    /// </summary>
    public Task<(uint Flags, POINT?[] Positions)> AuditAsync(IReadOnlyList<Pidl> pidls) => InvokeAsync(() => WithView(view =>
    {
        Native.ThrowIfFailed(view.GetCurrentFolderFlags(out uint flags));
        var pos = new POINT?[pidls.Count];
        for (int i = 0; i < pidls.Count; i++)
        {
            using var pin = pidls[i].Pin();
            pos[i] = view.GetItemPosition(pin.Ptr, out POINT p) >= 0 ? p : null;
        }
        return (flags, pos);
    }));

    /// <summary>Sets folder flags (masked) and returns the previous flags. Throws unless the change is verified.</summary>
    public Task<uint> SetFolderFlagsAsync(uint mask, uint flags) => InvokeAsync(() => WithView(view =>
    {
        Native.ThrowIfFailed(view.GetCurrentFolderFlags(out uint old));
        if ((old & mask) != (flags & mask))
        {
            Native.ThrowIfFailed(view.SetCurrentFolderFlags(mask, flags));
            Native.ThrowIfFailed(view.GetCurrentFolderFlags(out uint now));
            if ((now & mask) != (flags & mask)) throw new InvalidOperationException($"Folder flags not applied (0x{now:X}).");
        }
        return old;
    }));

    public void Dispose() => _queue.CompleteAdding();
}
