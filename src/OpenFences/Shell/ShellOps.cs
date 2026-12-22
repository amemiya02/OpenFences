using System.Runtime.InteropServices;
using OpenFences.App;
using OpenFences.Core;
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

    /// <summary>The user's Desktop folder (the stand-in folder in <see cref="AppPaths.Sandbox"/> mode).</summary>
    public static string? DesktopDirectory() => AppPaths.SandboxDesktop ?? RealDesktopDirectory();

    /// <summary>The desktop folder shared by all users; a sandbox has none.</summary>
    public static string? PublicDesktopDirectory() => AppPaths.Sandbox ? null : RealPublicDesktopDirectory();

    internal static string? RealDesktopDirectory() => KnownFolder(ShellGuids.FOLDERID_Desktop);
    internal static string? RealPublicDesktopDirectory() => KnownFolder(ShellGuids.FOLDERID_PublicDesktop);

    private static string? KnownFolder(Guid id) =>
        Native.SHGetKnownFolderPath(id, 0, 0, out nint p) >= 0 ? Native.TakeCoTaskString(p) : null;

    private static string? s_desktopDisplayName;

    /// <summary>Localized shell display name of the Desktop root (e.g. "Desktop", "桌面").</summary>
    public static string? DesktopDisplayName()
    {
        if (s_desktopDisplayName is not null) return s_desktopDisplayName;
        ushort empty = 0;
        if (Native.SHGetNameFromIDList((nint)(&empty), 0 /*SIGDN_NORMALDISPLAY*/, out nint s) >= 0)
            s_desktopDisplayName = Native.TakeCoTaskString(s);
        return s_desktopDisplayName;
    }

    private static ushort s_cfDropDescription;

    /// <summary>
    /// Reads the shell's CFSTR_DROPDESCRIPTION ("DropDescription") format from an IDataObject,
    /// populated by Explorer's IDropTarget::DragOver to describe the hovered target.
    /// </summary>
    public static bool TryReadDropDescription(nint dataObject, out int imageType, out string insert)
    {
        imageType = -1;
        insert = "";
        if (dataObject == 0) return false;
        if (s_cfDropDescription == 0) s_cfDropDescription = (ushort)Native.RegisterClipboardFormatW("DropDescription");
        if (s_cfDropDescription == 0) return false;

        if (Marshal.QueryInterface(dataObject, typeof(IDataObjectCom).GUID, out nint pObj) < 0 || pObj == 0)
            return false;
        var obj = ComHelper.Wrap<IDataObjectCom>(pObj);
        try
        {
            var fmt = new FORMATETC { cfFormat = s_cfDropDescription, dwAspect = 1 /*DVASPECT_CONTENT*/, lindex = -1, tymed = 1 /*TYMED_HGLOBAL*/ };
            STGMEDIUM med = default;
            if (obj.GetData(&fmt, &med) < 0 || med.tymed != 1 || med.data == 0) return false;
            try
            {
                nint ptr = Native.GlobalLock(med.data);
                if (ptr == 0) return false;
                try
                {
                    var desc = (DROPDESCRIPTION*)ptr;
                    imageType = desc->type;
                    int len = 0;
                    while (len < 260 && desc->szInsert[len] != '\0') len++;
                    insert = new string(desc->szInsert, 0, len);
                    return true;
                }
                finally { Native.GlobalUnlock(med.data); }
            }
            finally { Native.ReleaseStgMedium(&med); }
        }
        finally { ComHelper.Dispose(obj); }
    }

    /// <summary>Obtains the shell IDropTarget for a desktop child item (e.g. Recycle Bin).</summary>
    public static IDropTarget? GetDesktopItemDropTarget(Pidl pidl, nint hwnd = 0)
    {
        using var pin = pidl.Pin();
        nint child = pin.Ptr;
        int hr = Desktop.GetUIObjectOf(hwnd, 1, &child, typeof(IDropTarget).GUID, 0, out nint p);
        return ComHelper.TryWrap<IDropTarget>(hr, p);
    }

    /// <summary>
    /// Reads the target path and arguments of a .lnk shortcut (via IShellLinkW, without triggering
    /// MSI repair or network resolution) or the URL of a .url shortcut.
    /// </summary>
    public static ShortcutTarget? ReadShortcutTarget(string path) => ReadShortcutTarget(path, out _);

    public static ShortcutTarget? ReadShortcutTarget(string path, out bool locked)
    {
        locked = false;
        string ext = Path.GetExtension(path);
        if (ext.Equals(".url", StringComparison.OrdinalIgnoreCase)) return ReadUrlShortcut(path, out locked);
        if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var file = ReadMovable(path);
            var link = ComHelper.Create<IShellLinkW>(ShellGuids.CLSID_ShellLink, Native.CLSCTX_INPROC_SERVER);
            try
            {
                nint stream;
                fixed (byte* p = file) stream = Native.SHCreateMemStream(p, (uint)file.Length);
                if (stream == 0) return null;
                int hr = ((IPersistStream)link).Load(stream);
                Marshal.Release(stream);
                if (hr < 0) return null;

                char* targetBuf = stackalloc char[1024];
                targetBuf[0] = '\0';
                // SLGP_RAWPATH (4) avoids resolving broken targets or triggering Windows Installer.
                if (link.GetPath(targetBuf, 1024, null, 4) < 0 || targetBuf[0] == '\0')
                    link.GetPath(targetBuf, 1024, null, 0);
                string raw = new string(targetBuf).Trim();
                string expanded = raw.Length > 0 ? Environment.ExpandEnvironmentVariables(raw) : "";
                if (expanded.Length > 0)
                    try { if (Path.IsPathRooted(expanded)) expanded = Path.GetFullPath(expanded); } catch (ArgumentException) { }

                char* argsBuf = stackalloc char[2048];
                argsBuf[0] = '\0';
                link.GetArguments(argsBuf, 2048);
                string args = new string(argsBuf).Trim();

                char* iconBuf = stackalloc char[1024];
                iconBuf[0] = '\0';
                string iconPath = "";
                int iconIndex = 0;
                if (link.GetIconLocation(iconBuf, 1024, out int idx) >= 0)
                {
                    iconIndex = idx;
                    if (iconBuf[0] != '\0')
                    {
                        iconPath = Environment.ExpandEnvironmentVariables(new string(iconBuf).Trim());
                        try { if (Path.IsPathRooted(iconPath)) iconPath = Path.GetFullPath(iconPath); } catch (ArgumentException) { }
                    }
                }

                if (expanded.Length == 0 && iconPath.Length == 0) return null;
                return new ShortcutTarget(expanded, args, iconPath, iconIndex);
            }
            finally { ComHelper.Dispose(link); }
        }
        catch (COMException) { return null; }
        catch (IOException ex) { locked = IsInUse(ex); return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Reads a file without keeping anyone from moving or deleting it meanwhile. IPersistFile::Load does
    /// (measured), and shortcuts are read on worker threads while the UI thread moves them into storage.
    /// </summary>
    private static byte[] ReadMovable(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var bytes = new byte[f.Length];
        f.ReadExactly(bytes);
        return bytes;
    }

    private static bool IsInUse(IOException ex) =>
        ex.HResult is unchecked((int)0x80070020) /*ERROR_SHARING_VIOLATION*/ or unchecked((int)0x80070021) /*ERROR_LOCK_VIOLATION*/;

    private static ShortcutTarget? ReadUrlShortcut(string path, out bool locked)
    {
        locked = false;
        try
        {
            string url = "", icon = "";
            int iconIndex = 0;
            using var text = new StreamReader(new MemoryStream(ReadMovable(path)));
            while (text.ReadLine() is { } line)
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                    url = trimmed[4..].Trim();
                else if (trimmed.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                {
                    icon = Environment.ExpandEnvironmentVariables(trimmed[9..].Trim().Trim('"'));
                    try { if (Path.IsPathRooted(icon)) icon = Path.GetFullPath(icon); } catch (ArgumentException) { }
                }
                else if (trimmed.StartsWith("IconIndex=", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(trimmed[10..].Trim(), out iconIndex);
            }
            return url.Length > 0 || icon.Length > 0 ? new ShortcutTarget(url, "", icon, iconIndex) : null;
        }
        catch (IOException ex) { locked = IsInUse(ex); return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Creates a real Windows .lnk file (used by tests).</summary>
    internal static void CreateShortcutForTest(string lnkPath, string targetPath, string arguments = "", string iconPath = "", int iconIndex = 0)
    {
        var link = ComHelper.Create<IShellLinkW>(ShellGuids.CLSID_ShellLink, Native.CLSCTX_INPROC_SERVER);
        try
        {
            fixed (char* pt = targetPath) Native.ThrowIfFailed(link.SetPath(pt));
            if (arguments.Length > 0)
                fixed (char* pa = arguments) Native.ThrowIfFailed(link.SetArguments(pa));
            if (iconPath.Length > 0)
                fixed (char* pi = iconPath) Native.ThrowIfFailed(link.SetIconLocation(pi, iconIndex));
            var pf = (IPersistFile)link;
            fixed (char* pp = lnkPath) Native.ThrowIfFailed(pf.Save(pp, 1));
        }
        finally { ComHelper.Dispose(link); }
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
