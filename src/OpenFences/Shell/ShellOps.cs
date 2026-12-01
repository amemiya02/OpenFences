using System.Runtime.InteropServices;
using OpenFences.App;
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

    /// <summary>
    /// Runs <paramref name="f"/> with the folder that contains the first item and the child ids of
    /// every item in that same folder. Desktop items are children of the desktop root; items kept in
    /// the storage folder live in a normal file-system folder. A selection spanning both (rare: only
    /// items that could not be moved) acts on the first item's folder.
    /// </summary>
    private static T WithFolder<T>(IReadOnlyList<Pidl> pidls, T failed, Func<IShellFolder, IReadOnlyList<Pidl>, T> f)
    {
        if (pidls.Count == 0) return failed;
        var parent = pidls[0].Parent;
        // Compare folders through the shell, not byte-wise: a file-system item id embeds the folder's
        // timestamp, which changes whenever something is added to or removed from it.
        var group = pidls.Where(p => SameFolder(p.Parent, parent)).ToList();
        if (group.Count < pidls.Count) Log.Info($"Shell command limited to {group.Count} of {pidls.Count} items (they are in different folders).");
        if (parent.IsEmpty) return f(Desktop, group);
        nint pf;
        using (var pin = parent.Pin())
            if (Desktop.BindToObject(pin.Ptr, 0, typeof(IShellFolder).GUID, out pf) < 0 || pf == 0) return failed;
        var folder = ComHelper.Wrap<IShellFolder>(pf);
        try { return f(folder, group.Select(p => p.Last).ToList()); }
        finally { ComHelper.Dispose(folder); }
    }

    private static bool SameFolder(Pidl a, Pidl b)
    {
        if (a.Equals(b)) return true;
        if (a.IsEmpty || b.IsEmpty) return false;
        using var pa = a.Pin();
        using var pb = b.Pin();
        return Native.ILIsEqual(pa.Ptr, pb.Ptr);
    }

    public static IContextMenu? GetContextMenu(IReadOnlyList<Pidl> pidls, nint hwnd) =>
        WithFolder<IContextMenu?>(pidls, null, (folder, children) =>
        {
            using var arr = new PidlArray(children);
            int hr = folder.GetUIObjectOf(hwnd, arr.Count, arr.Ptr, typeof(IContextMenu).GUID, 0, out nint p);
            return ComHelper.TryWrap<IContextMenu>(hr, p);
        });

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
    public static nint GetDataObject(IReadOnlyList<Pidl> pidls, nint hwnd) =>
        WithFolder<nint>(pidls, 0, (folder, children) =>
        {
            using var arr = new PidlArray(children);
            var iid = new Guid("0000010E-0000-0000-C000-000000000046");
            return folder.GetUIObjectOf(hwnd, arr.Count, arr.Ptr, iid, 0, out nint p) >= 0 ? p : 0;
        });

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
    public static Pidl? Rename(Pidl pidl, string newName, nint hwnd) =>
        WithFolder<Pidl?>([pidl], null, (folder, children) =>
        {
            using var pin = children[0].Pin();
            fixed (char* n = newName)
            {
                int hr = folder.SetNameOf(hwnd, pin.Ptr, n, SHGDN_INFOLDER, out nint np);
                return hr >= 0 && np != 0 ? Pidl.Combine(pidl.Parent, Pidl.FromNativeAndFree(np)) : null;
            }
        });

    /// <summary>Desktop-absolute parsing name of an absolute PIDL (a file-system path for files).</summary>
    public static string? ParsingName(Pidl pidl)
    {
        using var pin = pidl.Pin();
        return Native.SHGetNameFromIDList(pin.Ptr, 0x80028000, out nint s) >= 0 ? Native.TakeCoTaskString(s) : null;
    }

    public static string? DisplayName(Pidl pidl)
    {
        using var pin = pidl.Pin();
        return Native.SHGetNameFromIDList(pin.Ptr, 0 /*SIGDN_NORMALDISPLAY*/, out nint s) >= 0 ? Native.TakeCoTaskString(s) : null;
    }

    /// <summary>Sends files/folders to the Recycle Bin silently (undoable). Returns true on success.</summary>
    public static bool Recycle(string path)
    {
        fixed (char* from = path + "\0\0")
        {
            var op = new SHFILEOPSTRUCTW
            {
                wFunc = Native.FO_DELETE, pFrom = from,
                fFlags = (ushort)(Native.FOF_ALLOWUNDO | Native.FOF_NOCONFIRMATION | Native.FOF_SILENT | Native.FOF_NOERRORUI | Native.FOF_WANTNUKEWARNING),
            };
            return Native.SHFileOperationW(&op) == 0 && op.fAnyOperationsAborted == 0;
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
