using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>
/// Forwards a drag of items from outside the desktop to a folder's own shell drop target, so the
/// shell performs the copy/move exactly as Explorer would. The target is the storage folder (items
/// dropped into a fence never appear on the desktop), or the desktop when storage is unavailable.
/// The fence then adopts the items once they appear. No owner window: Explorer's Replace/Skip question would
/// belong to an invisible one and could stay behind other windows.
/// </summary>
internal sealed class DesktopDropForwarder : IDisposable
{
    private IDropTarget? _target;

    /// <summary>File-system folder the drop lands in; null = the desktop.</summary>
    public string? TargetDir { get; set; } = App.AppPaths.SandboxDesktop;

    /// <summary>Already resolved <see cref="TargetDir"/>: parsing the path of an unreachable server would block the UI thread.</summary>
    public Pidl? TargetPidl { get; set; }

    private int CreateTarget(out nint p)
    {
        p = 0;
        if (TargetDir is null) return ShellOps.Desktop.CreateViewObject(0, typeof(IDropTarget).GUID, out p);
        var pidl = TargetPidl ?? Pidl.FromPath(TargetDir);
        if (pidl is null) return unchecked((int)0x80004005);
        nint pf;
        int hr;
        using (var pin = pidl.Pin()) hr = ShellOps.Desktop.BindToObject(pin.Ptr, 0, typeof(IShellFolder).GUID, out pf);
        if (hr < 0 || pf == 0) return hr < 0 ? hr : unchecked((int)0x80004005);
        var folder = ComHelper.Wrap<IShellFolder>(pf);
        try { return folder.CreateViewObject(0, typeof(IDropTarget).GUID, out p); }
        finally { ComHelper.Dispose(folder); }
    }

    public uint DragEnter(nint data, uint keys, POINT pt, uint allowed)
    {
        Release();
        if (CreateTarget(out nint p) < 0 || p == 0) return DropEffect.None;
        _target = ComHelper.Wrap<IDropTarget>(p);
        uint eff = allowed;
        _target.DragEnter(data, keys, new POINTL { x = pt.X, y = pt.Y }, ref eff);
        return eff;
    }

    public uint DragOver(uint keys, POINT pt, uint allowed)
    {
        if (_target is null) return DropEffect.None;
        uint eff = allowed;
        _target.DragOver(keys, new POINTL { x = pt.X, y = pt.Y }, ref eff);
        return eff;
    }

    public void DragLeave()
    {
        _target?.DragLeave();
        Release();
    }

    public uint Drop(nint data, uint keys, POINT pt, uint allowed)
    {
        if (_target is null) return DropEffect.None;
        uint eff = allowed;
        _target.Drop(data, keys, new POINTL { x = pt.X, y = pt.Y }, ref eff);
        Release();
        return eff;
    }

    /// <summary>A drop without a mouse. False: this folder doesn't take it.</summary>
    /// <param name="move">The files were cut.</param>
    public bool Paste(nint data, bool move)
    {
        const uint any = DropEffect.Copy | DropEffect.Move | DropEffect.Link;
        uint key = (uint)(move ? Native.MK_SHIFT : Native.MK_CONTROL);
        // Without the left button the shell takes it for a drag with the right one, and asks with a menu.
        if (DragEnter(data, key | Native.MK_LBUTTON, default, any) == DropEffect.None) { DragLeave(); return false; }
        Drop(data, key, default, any);
        return true;
    }

    private void Release()
    {
        ComHelper.Dispose(_target);
        _target = null;
    }

    public void Dispose() => Release();
}
