using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>The native "Select folder" dialog.</summary>
internal static unsafe class FolderPicker
{
    private const uint FOS_NOCHANGEDIR = 0x8 /* the current directory of a process can't be moved or ejected */, FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40;
    private const uint SIGDN_NORMALDISPLAY = 0, SIGDN_FILESYSPATH = 0x80058000;

    /// <summary>The chosen folder's path and display name, or null when cancelled. Pumps messages while open.</summary>
    public static (string Path, string Name)? Show(string title)
    {
        var dialog = ComHelper.Create<IFileOpenDialog>(ShellGuids.CLSID_FileOpenDialog, Native.CLSCTX_INPROC_SERVER);
        try
        {
            Native.ThrowIfFailed(dialog.GetOptions(out uint options));
            Native.ThrowIfFailed(dialog.SetOptions(options | FOS_NOCHANGEDIR | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM));
            fixed (char* t = title) dialog.SetTitle(t);
            // No owner: a fence is a child of Explorer's desktop, which a modal dialog would disable.
            if (dialog.Show(0) < 0 || dialog.GetResult(out nint p) < 0 || p == 0) return null;
            var item = ComHelper.Wrap<IShellItem>(p);
            try
            {
                if (item.GetDisplayName(SIGDN_FILESYSPATH, out nint s) < 0 || Native.TakeCoTaskString(s) is not { Length: > 0 } path) return null;
                string? name = item.GetDisplayName(SIGDN_NORMALDISPLAY, out nint n) >= 0 ? Native.TakeCoTaskString(n) : null;
                return (path, string.IsNullOrWhiteSpace(name) ? path : name);
            }
            finally { ComHelper.Dispose(item); }
        }
        finally { ComHelper.Dispose(dialog); }
    }
}
