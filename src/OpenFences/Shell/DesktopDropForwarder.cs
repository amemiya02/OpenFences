using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>
/// Forwards a drag of items from outside the desktop to the desktop folder's own drop target, so the
/// shell performs the copy/move exactly as if the user had dropped onto the desktop. The fence then
/// adopts the items once they appear.
/// </summary>
internal sealed class DesktopDropForwarder(nint hwnd) : IDisposable
{
    private IDropTarget? _target;

    /// <summary>HRESULT of acquiring the desktop drop target (diagnostics).</summary>
    public int LastHr { get; private set; }

    public uint DragEnter(nint data, uint keys, POINT pt, uint allowed)
    {
        Release();
        LastHr = ShellOps.Desktop.CreateViewObject(hwnd, typeof(IDropTarget).GUID, out nint p);
        if (LastHr < 0 || p == 0) return DropEffect.None;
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

    /// <summary>Where the shell will put each dropped item on the user's desktop.</summary>
    public IEnumerable<string> ExpectedDesktopNames(IEnumerable<string> sourceNames)
    {
        string? desk = ShellOps.DesktopDirectory();
        if (desk is null) yield break;
        foreach (var n in sourceNames)
        {
            string fileName = Path.GetFileName(n.TrimEnd('\\'));
            if (fileName.Length > 0) yield return Path.Combine(desk, fileName);
        }
    }

    private void Release()
    {
        ComHelper.Dispose(_target);
        _target = null;
    }

    public void Dispose() => Release();
}
