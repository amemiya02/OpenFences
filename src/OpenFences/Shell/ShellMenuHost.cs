using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>
/// Shows the real Explorer context menu for items and forwards owner-draw / submenu messages
/// to IContextMenu2/3 so "Open with", "Send to", "Share" and third-party extensions all work.
/// </summary>
internal static class ShellMenuHost
{
    private static IContextMenu? s_active;

    public static int Show(nint hwnd, IReadOnlyList<Pidl> pidls, POINT screen, (uint Id, string Text)[] extra, out string? verb)
    {
        verb = null;
        var cm = ShellOps.GetContextMenu(pidls, hwnd);
        if (cm is null) return 0;
        nint menu = Native.CreatePopupMenu();
        try
        {
            cm.QueryContextMenu(menu, 0, ShellOps.FirstShellCmd, ShellOps.LastShellCmd, ShellOps.ContextMenuFlags(Native.KeyDown(Native.VK_SHIFT)));
            if (extra.Length > 0)
            {
                Native.AppendMenuW(menu, Native.MF_SEPARATOR, 0, null);
                foreach (var (id, text) in extra) Native.AppendMenuW(menu, Native.MF_STRING, id, text);
            }

            s_active = cm;
            int cmd = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON, screen.X, screen.Y, hwnd, 0);
            s_active = null;

            if (cmd >= ShellOps.FirstShellCmd && cmd <= ShellOps.LastShellCmd)
            {
                verb = ShellOps.GetVerb(cm, (uint)cmd);
                // Rename is handled in place by the fence, like Explorer's own in-view editing.
                if (verb != "rename") ShellOps.InvokeCommand(cm, (uint)cmd, hwnd, screen);
            }
            return cmd;
        }
        finally
        {
            Native.DestroyMenu(menu);
            ComHelper.Dispose(cm);
        }
    }

    public static unsafe nint Forward(uint msg, nint w, nint l, out bool handled)
    {
        handled = false;
        if (s_active is IContextMenu3 cm3)
        {
            nint result = 0;
            if (cm3.HandleMenuMsg2(msg, w, l, &result) >= 0) { handled = true; return result; }
        }
        else if (s_active is IContextMenu2 cm2)
        {
            if (cm2.HandleMenuMsg(msg, w, l) >= 0) { handled = true; return 0; }
        }
        return 0;
    }
}
