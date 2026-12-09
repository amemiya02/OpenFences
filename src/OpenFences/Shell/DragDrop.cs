using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using OpenFences.Interop;

namespace OpenFences.Shell;

public static class DropEffect
{
    public const uint None = 0, Copy = 1, Move = 2, Link = 4;
}

public interface IDropHandler
{
    uint DragEnter(nint dataObject, uint keyState, POINT pt, uint allowed);
    uint DragOver(uint keyState, POINT pt, uint allowed);
    void DragLeave();
    uint Drop(nint dataObject, uint keyState, POINT pt, uint allowed);
}

/// <summary>OLE drop target that forwards to a fence and drives the shell's drag-image helper.</summary>
[GeneratedComClass]
internal sealed partial class DropTarget(IDropHandler handler, nint hwnd, IDropTargetHelper? helper) : IDropTarget
{
    public unsafe int DragEnter(nint dataObject, uint keyState, POINTL pt, ref uint effect)
    {
        var p = new POINT(pt.x, pt.y);
        effect = handler.DragEnter(dataObject, keyState, p, effect);
        helper?.DragEnter(hwnd, dataObject, &p, effect);
        return 0;
    }

    public unsafe int DragOver(uint keyState, POINTL pt, ref uint effect)
    {
        var p = new POINT(pt.x, pt.y);
        effect = handler.DragOver(keyState, p, effect);
        helper?.DragOver(&p, effect);
        return 0;
    }

    public int DragLeave()
    {
        handler.DragLeave();
        helper?.DragLeave();
        return 0;
    }

    public unsafe int Drop(nint dataObject, uint keyState, POINTL pt, ref uint effect)
    {
        var p = new POINT(pt.x, pt.y);
        helper?.Drop(dataObject, &p, effect);
        effect = handler.Drop(dataObject, keyState, p, effect);
        return 0;
    }

    public static void Register(nint hwnd, IDropHandler handler, IDropTargetHelper? helper)
    {
        var target = new DropTarget(handler, hwnd, helper);
        nint p = ComHelper.GetPointer<IDropTarget>(target);
        Native.RegisterDragDrop(hwnd, p); // OLE holds its own reference
        Marshal.Release(p);
    }
}

[GeneratedComInterface, Guid("00000121-0000-0000-C000-000000000046")]
internal partial interface IDropSource
{
    [PreserveSig] int QueryContinueDrag(int escapePressed, uint keyState);
    [PreserveSig] int GiveFeedback(uint effect);
}

/// <summary>
/// Drop source for drags that start in a fence. If the user releases over the bare desktop we
/// *cancel* the OLE drop and reposition the icon ourselves. Letting Explorer's desktop drop target
/// handle it could move a Public Desktop shortcut into the user's Desktop (UAC prompt) or create
/// "- Copy" duplicates; cancelling makes "drag out of a fence" a pure, safe layout operation.
/// Releases over a desktop drop target (Recycle Bin, a folder, or an app shortcut) are NOT
/// cancelled so Explorer performs the drop in one gesture.
/// </summary>
[GeneratedComClass]
internal sealed partial class FenceDropSource(Func<uint, bool> isOverBareDesktop) : IDropSource
{
    public bool ReleasedOnDesktop { get; private set; }
    public uint LastEffect { get; private set; }

    public int QueryContinueDrag(int escapePressed, uint keyState)
    {
        if (escapePressed != 0) return Native.DRAGDROP_S_CANCEL;
        if ((keyState & (Native.MK_LBUTTON | Native.MK_RBUTTON)) != 0) return 0;
        if (isOverBareDesktop(LastEffect)) { ReleasedOnDesktop = true; return Native.DRAGDROP_S_CANCEL; }
        return Native.DRAGDROP_S_DROP;
    }

    public int GiveFeedback(uint effect)
    {
        LastEffect = effect;
        return Native.DRAGDROP_S_USEDEFAULTCURSORS;
    }

    public nint AsPointer() => ComHelper.GetPointer<IDropSource>(this);
}
