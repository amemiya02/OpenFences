using OpenFences.Interop;
using OpenFences.Shell;

namespace OpenFences.Tests;

/// <summary>Real shell objects that only tests need.</summary>
internal static unsafe class TestShell
{
    /// <summary>Creates a real Windows .lnk file.</summary>
    public static void CreateShortcut(string lnkPath, string targetPath, string arguments = "", string iconPath = "", int iconIndex = 0)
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

    /// <summary>The shell's own drop target of a desktop item (e.g. the Recycle Bin).</summary>
    public static IDropTarget? DropTargetOf(Pidl desktopItem)
    {
        using var pin = desktopItem.Pin();
        nint child = pin.Ptr;
        int hr = ShellOps.Desktop.GetUIObjectOf(0, 1, &child, typeof(IDropTarget).GUID, 0, out nint p);
        return ComHelper.TryWrap<IDropTarget>(hr, p);
    }
}
