using System.Runtime.InteropServices;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Shell;

namespace OpenFences.Fences;

internal sealed partial class FenceWindow : IDropHandler
{
    /// <summary>Where the dragged items come from, which decides who moves them.</summary>
    private enum DropKind
    {
        None,
        /// <summary>This or another fence: only the layout changes.</summary>
        Fence,
        /// <summary>Icons on the desktop: OpenFences stores them.</summary>
        Desktop,
        /// <summary>Anything else: the shell copies, moves or links it into the storage folder.</summary>
        Outside,
        /// <summary>This fence is a portal: the shell puts it into the portal's folder.</summary>
        Portal,
    }

    private DropKind _dropKind;
    private List<string> _dropNames = [];
    private DesktopDropForwarder? _portalDrop;

    // ---- dragging items out ---------------------------------------------------------------------

    private void StartItemDrag()
    {
        var items = SelectedItems();
        if (items.Count == 0) return;
        nint data = ShellOps.GetDataObject(items.ConvertAll(i => i.Pidl), Hwnd);
        if (data == 0) return;
        try
        {
            if (Model.IsPortal) DragFromPortal(data);
            else DragFromFence(data, items.ConvertAll(i => i.ParsingName));
        }
        finally { Marshal.Release(data); }
    }

    private void DragFromFence(nint data, List<string> names)
    {
        var source = new FenceDropSource(effect => IsOverBareDesktop(data, effect));
        var drag = _mgr.Drag = new FenceManager.OwnDrag();
        int hr;
        try { hr = Drag(data, source); }
        finally { _mgr.Drag = null; }
        if (source.ReleasedOnDesktop)
        {
            Native.GetCursorPos(out var at);
            _mgr.ReleaseToDesktop(names, at, this);
        }
        else if (hr == Native.DRAGDROP_S_DROP && !drag.Taken) _mgr.OnShellWork(Model, names);
    }

    /// <summary>
    /// A plain shell drag, as from a folder window: Explorer moves or copies the files wherever they are
    /// dropped, the desktop included. The returned effect is ignored: this side never deletes anything.
    /// </summary>
    private void DragFromPortal(nint data)
    {
        // A sandbox must not put files on the real desktop, so there (only) the release is cancelled.
        int hr = Drag(data, AppPaths.Sandbox ? new FenceDropSource(effect => IsOverBareDesktop(data, effect)) : null);
        if (hr == Native.DRAGDROP_S_DROP) _mgr.OnShellWork(Model, []);
    }

    private int Drag(nint data, FenceDropSource? source)
    {
        nint src = source?.AsPointer() ?? 0;
        try { return Native.SHDoDragDrop(Hwnd, data, src, DropEffect.Copy | DropEffect.Move | DropEffect.Link, out _); }
        finally { if (src != 0) Marshal.Release(src); }
    }

    private bool IsOverBareDesktop(nint data, uint lastEffect)
    {
        Native.GetCursorPos(out var at);
        if (!DesktopWindows.IsDesktopSurface(Native.WindowFromPoint(at), _mgr.Explorer)) return false;
        if (AppPaths.Sandbox) return true; // never let Explorer drop a sandbox file on the real desktop
        bool described = ShellOps.TryReadDropDescription(data, out int image, out string insert);
        return DropTargetClassifier.IsBareDesktopRelease(true, DesktopWindows.HasDropHighlightedItem(_mgr.Explorer.ListView), lastEffect,
            image, described ? insert : null, ShellOps.DesktopDisplayName());
    }

    // ---- dropping items here --------------------------------------------------------------------

    private int InsertionIndex(POINT at) => Metrics.InsertionIndex(at.X - Body.X, at.Y - Body.Y, (int)MathF.Round(_scroll));

    uint IDropHandler.DragEnter(nint data, uint keys, POINT at, uint allowed)
    {
        _dropNames = ShellOps.NamesFromDataObject(data);
        if (Model.RolledUp) Peek(true);
        uint effect;
        if (Model.IsPortal)
        {
            _dropKind = DropKind.Portal;
            _portalDrop = PortalTarget(); // null: don't make the shell look for a missing folder
            effect = _portalDrop?.DragEnter(data, keys, at, allowed) ?? DropEffect.None;
        }
        else
        {
            _dropKind = _mgr.Drag is not null ? DropKind.Fence
                : _dropNames.Count > 0 && _dropNames.TrueForAll(_mgr.IsDesktopItem) ? DropKind.Desktop : DropKind.Outside;
            effect = _dropKind == DropKind.Outside ? _mgr.Outside.DragEnter(data, keys, at, allowed) : DropEffects.ForAdoption(allowed);
        }
        return ShowDrop(keys, at, effect);
    }

    uint IDropHandler.DragOver(uint keys, POINT at, uint allowed) => ShowDrop(keys, at, _dropKind switch
    {
        DropKind.Portal => _portalDrop?.DragOver(keys, at, allowed) ?? DropEffect.None,
        DropKind.Outside => _mgr.Outside.DragOver(keys, at, allowed),
        _ => DropEffects.ForAdoption(allowed),
    });

    /// <summary>Marks the fence and the place, and scrolls near the edges.</summary>
    private uint ShowDrop(uint keys, POINT at, uint effect)
    {
        if (_dropKind == DropKind.Portal && IsOwnDrop(keys)) effect = DropEffect.None;
        int y = at.Y - Body.Y, near = Metrics.Px(20);
        if (y > Metrics.Title && y < Metrics.Title + near) ScrollBy(-Metrics.Px(12));
        else if (y > Math.Max(Metrics.Title, ShownHeight - near)) ScrollBy(Metrics.Px(12)); // not while it opens under the mouse
        var before = (_view.DropTarget, _view.InsertAt);
        _view.DropTarget = effect != DropEffect.None;
        _view.InsertAt = _view.DropTarget && !Model.IsPortal ? InsertionIndex(at) : null; // a portal is always sorted
        if (before != (_view.DropTarget, _view.InsertAt)) Render();
        return effect;
    }

    private DesktopDropForwarder? PortalTarget() =>
        Portal is { IsReachable: true } p ? new DesktopDropForwarder { TargetDir = p.Folder, TargetPidl = p.FolderPidl } : null;

    /// <summary>Items dropped onto the folder they are in already: only Ctrl (make copies) means something.</summary>
    private bool IsOwnDrop(uint keys) =>
        (keys & Native.MK_CONTROL) == 0 && Portal is { } portal && _dropNames.Count > 0 && _dropNames.TrueForAll(portal.Contains);

    void IDropHandler.DragLeave()
    {
        if (_dropKind == DropKind.Outside) _mgr.Outside.DragLeave();
        _portalDrop?.DragLeave();
        EndDrop();
    }

    private void EndDrop()
    {
        (_portalDrop, _dropKind, _view.DropTarget, _view.InsertAt) = (null, DropKind.None, false, null);
        if (!_view.Hovered) ClosePeekSoon();
        Render();
    }

    uint IDropHandler.Drop(nint data, uint keys, POINT at, uint allowed)
    {
        var (kind, target, index) = (_dropKind, _portalDrop, InsertionIndex(at));
        EndDrop();
        switch (kind)
        {
            case DropKind.Fence:
                // SAFETY: report DROPEFFECT_NONE. Returning MOVE to Explorer as the drag source would
                // let it perform an "unoptimized move" cleanup and delete the originals.
                if (_mgr.Drag is { } drag) drag.Taken = true;
                _mgr.Move(_dropNames, this, index);
                break;
            case DropKind.Desktop:
                _mgr.AdoptFromDesktop(_dropNames, this, index);
                break;
            case DropKind.Outside:
                return _mgr.TakeFromOutside(data, this, index, () => _mgr.Outside.Drop(data, keys, at, allowed));
            case DropKind.Portal when target is not null:
                // The shell does the whole job, also for items from another fence: that one then notices by
                // itself which of its files are gone.
                uint effect = DropEffect.None;
                if (IsOwnDrop(keys)) target.DragLeave();
                else effect = target.Drop(data, keys, at, allowed);
                _mgr.OnShellWork(Model, []);
                return effect;
        }
        return DropEffect.None;
    }

    // ---- clipboard --------------------------------------------------------------------------------

    private void Paste()
    {
        if (Unreachable || !ShellOps.CanPaste() || Native.OleGetClipboard(out nint data) < 0 || data == 0) return;
        try { if (PasteFrom(data)) Native.OleSetClipboard(0); }
        finally { Marshal.Release(data); }
    }

    /// <summary>Puts copied or cut files after the item with the focus. True: they were cut, and can't be pasted again.</summary>
    internal bool PasteFrom(nint data)
    {
        bool cut = ShellOps.IsCut(data);
        int index = Selection.Count > 0 && Selection.Focus >= 0 ? Selection.Focus + 1 : Items.Count;
        var names = ShellOps.NamesFromDataObject(data);
        if (!Model.IsPortal && cut && names.Count > 0 && names.TrueForAll(_mgr.IsDesktopItem))
        {
            _mgr.AdoptFromDesktop(names, this, index);
            return true;
        }
        bool taken = false;
        if (Model.IsPortal)
        {
            taken = PortalTarget()?.Paste(data, cut) == true;
            _mgr.OnShellWork(Model, []);
        }
        else _mgr.TakeFromOutside(data, this, index, () => { taken = _mgr.Outside.Paste(data, cut); return DropEffect.None; });
        return taken && cut;
    }
}
