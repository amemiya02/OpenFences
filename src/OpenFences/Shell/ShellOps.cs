using System.Runtime.InteropServices;
using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>
/// In-process shell operations on desktop items (UI thread / STA). Everything goes through the
/// real shell namespace so behaviour is identical to Explorer: verbs, "Open with", "Send to",
/// shell extensions, recycle-bin delete with undo, rename validation, etc.
/// </summary>
internal static unsafe class ShellOps
{
    private const uint CMF_NORMAL = 0, CMF_EXPLORE = 0x4, CMF_CANRENAME = 0x10, CMF_EXTENDEDVERBS = 0x100;
    private const uint CMIC_MASK_UNICODE = 0x4000, CMIC_MASK_PTINVOKE = 0x20000000, CMIC_MASK_SHIFT_DOWN = 0x10000000,
        CMIC_MASK_CONTROL_DOWN = 0x40000000, CMIC_MASK_ASYNCOK = 0x00100000;
    private const uint GCS_VERBW = 4;
    private const uint SHGDN_INFOLDER = 0x1;
    public const uint FirstShellCmd = 1, LastShellCmd = 0x6FFF;

    private static IShellFolder? s_desktop;

    public static IShellFolder Desktop
    {
        get
        {
            if (s_desktop is null)
            {
                Native.ThrowIfFailed(Native.SHGetDesktopFolder(out nint p));
                s_desktop = ComHelper.Wrap<IShellFolder>(p);
            }
            return s_desktop;
        }
    }

    /// <summary>Invokes the default verb (same as double-clicking on the desktop).</summary>
    public static void Open(Pidl pidl, nint hwnd)
    {
        using var pin = pidl.Pin();
        var sei = new SHELLEXECUTEINFOW
        {
            cbSize = (uint)sizeof(SHELLEXECUTEINFOW),
            fMask = Native.SEE_MASK_INVOKEIDLIST | Native.SEE_MASK_FLAG_LOG_USAGE | Native.SEE_MASK_ASYNCOK,
            hwnd = hwnd,
            lpIDList = pin.Ptr,
            nShow = Native.SW_SHOWNORMAL,
        };
        Native.ShellExecuteExW(&sei);
    }

    public static IContextMenu? GetContextMenu(IReadOnlyList<Pidl> pidls, nint hwnd)
    {
        if (pidls.Count == 0) return null;
        using var arr = new PidlArray(pidls);
        int hr = Desktop.GetUIObjectOf(hwnd, arr.Count, arr.Ptr, typeof(IContextMenu).GUID, 0, out nint p);
        return ComHelper.TryWrap<IContextMenu>(hr, p);
    }

    /// <summary>The IDataObject Explorer would hand out when dragging <paramref name="path"/> (AddRef'd), or 0.</summary>
    public static nint DataObjectForPath(string path)
    {
        if (Native.SHParseDisplayName(path, 0, out nint abs, 0, out _) < 0) return 0;
        try
        {
            if (Native.SHBindToParent(abs, typeof(IShellFolder).GUID, out nint pFolder, out nint child) < 0) return 0;
            var folder = ComHelper.Wrap<IShellFolder>(pFolder);
            try
            {
                var iid = new Guid("0000010E-0000-0000-C000-000000000046");
                return folder.GetUIObjectOf(0, 1, &child, iid, 0, out nint p) >= 0 ? p : 0;
            }
            finally { ComHelper.Dispose(folder); }
        }
        finally { Native.CoTaskMemFree(abs); }
    }

    /// <summary>Returns an AddRef'd IDataObject for drag &amp; drop / clipboard.</summary>
    public static nint GetDataObject(IReadOnlyList<Pidl> pidls, nint hwnd)
    {
        using var arr = new PidlArray(pidls);
        var iid = new Guid("0000010E-0000-0000-C000-000000000046");
        return Desktop.GetUIObjectOf(hwnd, arr.Count, arr.Ptr, iid, 0, out nint p) >= 0 ? p : 0;
    }

    /// <summary>Runs a canonical verb ("delete", "properties", "cut", "copy") on items.</summary>
    public static bool InvokeVerb(IReadOnlyList<Pidl> pidls, string verb, nint hwnd, bool shift = false)
    {
        var cm = GetContextMenu(pidls, hwnd);
        if (cm is null) return false;
        nint menu = Native.CreatePopupMenu();
        try
        {
            cm.QueryContextMenu(menu, 0, FirstShellCmd, LastShellCmd, CMF_NORMAL | (shift ? CMF_EXTENDEDVERBS : 0));
            nint a = Marshal.StringToHGlobalAnsi(verb), w = Marshal.StringToHGlobalUni(verb);
            try
            {
                var ici = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = (uint)sizeof(CMINVOKECOMMANDINFOEX),
                    fMask = CMIC_MASK_UNICODE | CMIC_MASK_ASYNCOK | (shift ? CMIC_MASK_SHIFT_DOWN : 0),
                    hwnd = hwnd, lpVerb = a, lpVerbW = w, nShow = Native.SW_SHOWNORMAL,
                };
                return cm.InvokeCommand(&ici) >= 0;
            }
            finally { Marshal.FreeHGlobal(a); Marshal.FreeHGlobal(w); }
        }
        finally { Native.DestroyMenu(menu); ComHelper.Dispose(cm); }
    }

    /// <summary>Renames an item through the shell (handles extensions, validation, undo). Returns the new PIDL.</summary>
    public static Pidl? Rename(Pidl pidl, string newName, nint hwnd)
    {
        using var pin = pidl.Pin();
        fixed (char* n = newName)
        {
            int hr = Desktop.SetNameOf(hwnd, pin.Ptr, n, SHGDN_INFOLDER, out nint np);
            return hr >= 0 && np != 0 ? Pidl.FromNativeAndFree(np) : null;
        }
    }

    public static string? GetVerb(IContextMenu cm, uint cmd)
    {
        char* buf = stackalloc char[128];
        buf[0] = '\0';
        return cm.GetCommandString(cmd - FirstShellCmd, GCS_VERBW, 0, buf, 128) >= 0 ? new string(buf) : null;
    }

    public static uint ContextMenuFlags(bool shift) => CMF_NORMAL | CMF_CANRENAME | (shift ? CMF_EXTENDEDVERBS : 0);

    public static void InvokeCommand(IContextMenu cm, uint cmd, nint hwnd, POINT pt)
    {
        var ici = new CMINVOKECOMMANDINFOEX
        {
            cbSize = (uint)sizeof(CMINVOKECOMMANDINFOEX),
            fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE | CMIC_MASK_ASYNCOK
                    | (Native.KeyDown(Native.VK_SHIFT) ? CMIC_MASK_SHIFT_DOWN : 0)
                    | (Native.KeyDown(Native.VK_CONTROL) ? CMIC_MASK_CONTROL_DOWN : 0),
            hwnd = hwnd,
            lpVerb = (nint)(cmd - FirstShellCmd),
            lpVerbW = (nint)(cmd - FirstShellCmd),
            nShow = Native.SW_SHOWNORMAL,
            ptInvoke = pt,
        };
        cm.InvokeCommand(&ici);
    }

    public static string? DesktopDirectory()
    {
        return Native.SHGetKnownFolderPath(ShellGuids.FOLDERID_Desktop, 0, 0, out nint p) >= 0 ? Native.TakeCoTaskString(p) : null;
    }

    /// <summary>Parsing names (desktop-absolute) of items in a drag &amp; drop data object.</summary>
    public static List<string> NamesFromDataObject(nint dataObject)
    {
        var names = new List<string>();
        if (Native.SHCreateShellItemArrayFromDataObject(dataObject, typeof(IShellItemArray).GUID, out nint pa) < 0 || pa == 0)
            return names;
        var arr = ComHelper.Wrap<IShellItemArray>(pa);
        try
        {
            arr.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                if (arr.GetItemAt(i, out nint pi) < 0) continue;
                var item = ComHelper.Wrap<IShellItem>(pi);
                if (item.GetDisplayName(0x80028000 /*SIGDN_DESKTOPABSOLUTEPARSING*/, out nint s) >= 0)
                {
                    var name = Native.TakeCoTaskString(s);
                    if (name is not null) names.Add(name);
                }
                ComHelper.Dispose(item);
            }
        }
        finally { ComHelper.Dispose(arr); }
        return names;
    }
}
