using OpenFences.Interop;

namespace OpenFences.Shell;

public readonly record struct ShellChange(int Event, string? Name1, string? Name2);

/// <summary>
/// SHChangeNotifyRegister on the desktop namespace root (covers the user's and the public
/// desktop plus virtual items). Notifications arrive on the owner window's message loop.
/// </summary>
public sealed unsafe class ChangeWatcher : IDisposable
{
    public const int SHCNE_RENAMEITEM = 0x1, SHCNE_CREATE = 0x2, SHCNE_DELETE = 0x4, SHCNE_MKDIR = 0x8,
        SHCNE_RMDIR = 0x10, SHCNE_UPDATEDIR = 0x1000, SHCNE_UPDATEITEM = 0x2000, SHCNE_RENAMEFOLDER = 0x20000,
        SHCNE_ASSOCCHANGED = 0x08000000, SHCNE_UPDATEIMAGE = 0x8000;
    private const int SHCNRF_InterruptLevel = 0x1, SHCNRF_ShellLevel = 0x2, SHCNRF_NewDelivery = 0x8000;
    private const uint SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000;

    private readonly uint _id;
    public uint Message { get; }

    public const int AllEvents = SHCNE_RENAMEITEM | SHCNE_CREATE | SHCNE_DELETE | SHCNE_MKDIR | SHCNE_RMDIR | SHCNE_UPDATEDIR
                                 | SHCNE_UPDATEITEM | SHCNE_RENAMEFOLDER | SHCNE_ASSOCCHANGED | SHCNE_UPDATEIMAGE;

    public ChangeWatcher(nint hwnd, uint message) : this(hwnd, message, null) { }

    /// <param name="path">File-system folder to watch, or null for the desktop namespace root.</param>
    public ChangeWatcher(nint hwnd, uint message, string? path)
    {
        Message = message;
        nint pidl;
        if (path is null)
        {
            // An empty PIDL (just the 2-byte terminator) is the desktop root.
            pidl = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(2);
            *(ushort*)pidl = 0;
        }
        else if (Native.SHParseDisplayName(path, 0, out pidl, 0, out _) < 0) return;
        var entry = new SHChangeNotifyEntry { pidl = pidl, fRecursive = 0 };
        _id = Native.SHChangeNotifyRegister(hwnd, SHCNRF_InterruptLevel | SHCNRF_ShellLevel | SHCNRF_NewDelivery,
            AllEvents, message, 1, &entry);
        Native.CoTaskMemFree(pidl);
    }

    public bool IsRegistered => _id != 0;

    /// <summary>Decodes a notification message (NewDelivery format).</summary>
    public static ShellChange Decode(nint wParam, nint lParam)
    {
        nint lk = Native.SHChangeNotification_Lock(wParam, (uint)lParam, out nint* pidls, out int ev);
        if (lk == 0) return default;
        try
        {
            string? Name(nint p) => p != 0 && Native.SHGetNameFromIDList(p, SIGDN_DESKTOPABSOLUTEPARSING, out nint s) >= 0
                ? Native.TakeCoTaskString(s) : null;
            return new ShellChange(ev, Name(pidls[0]), Name(pidls[1]));
        }
        finally { Native.SHChangeNotification_Unlock(lk); }
    }

    public void Dispose()
    {
        if (_id != 0) Native.SHChangeNotifyDeregister(_id);
    }
}
