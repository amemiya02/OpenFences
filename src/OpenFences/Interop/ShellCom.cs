using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace OpenFences.Interop;

// Source-generated COM interop (AOT safe). Only the vtable slots we call are typed;
// the remaining slots are declared as placeholders purely to keep the vtable order right.
// Every slot that can legitimately fail is [PreserveSig] so failures never throw on hot paths.

[GeneratedComInterface, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85")]
internal unsafe partial interface IShellWindows
{
    // IDispatch
    void _GetTypeInfoCount(); void _GetTypeInfo(); void _GetIDsOfNames(); void _Invoke();
    // IShellWindows
    void _get_Count(); void _Item(); void _NewEnum(); void _Register(); void _RegisterPending();
    void _Revoke(); void _OnNavigate(); void _OnActivated();
    [PreserveSig] int FindWindowSW(VARIANT* loc, VARIANT* locRoot, int swClass, out int hwnd, int options, out nint dispatch);
}

[GeneratedComInterface, Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
internal partial interface IShellServiceProvider
{
    [PreserveSig] int QueryService(in Guid service, in Guid riid, out nint ppv);
}

[GeneratedComInterface, Guid("000214E2-0000-0000-C000-000000000046")]
internal partial interface IShellBrowser
{
    void _GetWindow(); void _ContextSensitiveHelp();
    void _InsertMenusSB(); void _SetMenuSB(); void _RemoveMenusSB(); void _SetStatusTextSB(); void _EnableModelessSB();
    void _TranslateAcceleratorSB(); void _BrowseObject(); void _GetViewStateStream(); void _GetControlWindow();
    void _SendControlMsg();
    [PreserveSig] int QueryActiveShellView(out nint shellView);
}

[GeneratedComInterface, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE")]
internal unsafe partial interface IFolderView
{
    [PreserveSig] int GetCurrentViewMode(out uint mode);
    void _SetCurrentViewMode();
    void _GetFolder();
    [PreserveSig] int Item(int index, out nint pidl);
    [PreserveSig] int ItemCount(uint flags, out int count);
    void _Items();
    void _GetSelectionMarkedItem();
    void _GetFocusedItem();
    [PreserveSig] int GetItemPosition(nint pidl, out POINT pt);
    [PreserveSig] int GetSpacing(POINT* pt);
    [PreserveSig] int GetDefaultSpacing(out POINT pt);
    [PreserveSig] int GetAutoArrange();
    [PreserveSig] int SelectItem(int index, uint flags);
    [PreserveSig] int SelectAndPositionItems(uint cidl, nint* apidl, POINT* apt, uint flags);
}

[GeneratedComInterface, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9")]
internal unsafe partial interface IFolderView2 : IFolderView
{
    void _SetGroupBy(); void _GetGroupBy(); void _SetViewProperty(); void _GetViewProperty();
    void _SetTileViewProperties(); void _SetExtendedTileViewProperties(); void _SetText();
    [PreserveSig] int SetCurrentFolderFlags(uint mask, uint flags);
    [PreserveSig] int GetCurrentFolderFlags(out uint flags);
    void _GetSortColumnCount(); void _SetSortColumns(); void _GetSortColumns(); void _GetItem();
    void _GetVisibleItem(); void _GetSelectedItem(); void _GetSelection(); void _GetSelectionState();
    void _InvokeVerbOnSelection();
    void _SetViewModeAndIconSize();
    [PreserveSig] int GetViewModeAndIconSize(out uint mode, out int iconSize);
}

[GeneratedComInterface, Guid("000214E6-0000-0000-C000-000000000046")]
internal unsafe partial interface IShellFolder
{
    [PreserveSig] int ParseDisplayName(nint hwnd, nint pbc, char* name, out uint eaten, out nint pidl, uint* attrs);
    [PreserveSig] int EnumObjects(nint hwnd, uint flags, out nint enumIdList);
    [PreserveSig] int BindToObject(nint pidl, nint pbc, in Guid riid, out nint ppv);
    void _BindToStorage();
    [PreserveSig] int CompareIDs(nint lParam, nint pidl1, nint pidl2);
    [PreserveSig] int CreateViewObject(nint hwnd, in Guid riid, out nint ppv);
    [PreserveSig] int GetAttributesOf(uint cidl, nint* apidl, ref uint attrs);
    [PreserveSig] int GetUIObjectOf(nint hwnd, uint cidl, nint* apidl, in Guid riid, nint reserved, out nint ppv);
    void _GetDisplayNameOf();
    [PreserveSig] int SetNameOf(nint hwnd, nint pidl, char* name, uint flags, out nint newPidl);
}

[GeneratedComInterface, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
internal partial interface IShellItem
{
    void _BindToHandler();
    void _GetParent();
    [PreserveSig] int GetDisplayName(uint sigdn, out nint name);
    [PreserveSig] int GetAttributes(uint mask, out uint attrs);
    void _Compare();
}

[GeneratedComInterface, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
internal partial interface IShellItemArray
{
    void _BindToHandler(); void _GetPropertyStore(); void _GetPropertyDescriptionList(); void _GetAttributes();
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetItemAt(uint index, out nint item);
}

[GeneratedComInterface, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
internal partial interface IShellItemImageFactory
{
    [PreserveSig] int GetImage(SIZE size, uint flags, out nint hbitmap);
}

[GeneratedComInterface, Guid("000214E4-0000-0000-C000-000000000046")]
internal unsafe partial interface IContextMenu
{
    [PreserveSig] int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint flags);
    [PreserveSig] int InvokeCommand(CMINVOKECOMMANDINFOEX* info);
    [PreserveSig] int GetCommandString(nuint idCmd, uint type, nint reserved, char* name, uint cchMax);
}

[GeneratedComInterface, Guid("000214F4-0000-0000-C000-000000000046")]
internal unsafe partial interface IContextMenu2 : IContextMenu
{
    [PreserveSig] int HandleMenuMsg(uint msg, nint wParam, nint lParam);
}

[GeneratedComInterface, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719")]
internal unsafe partial interface IContextMenu3 : IContextMenu2
{
    [PreserveSig] int HandleMenuMsg2(uint msg, nint wParam, nint lParam, nint* result);
}

[StructLayout(LayoutKind.Sequential)]
public struct POINTL { public int x, y; }

[GeneratedComInterface, Guid("00000122-0000-0000-C000-000000000046")]
internal partial interface IDropTarget
{
    [PreserveSig] int DragEnter(nint dataObject, uint keyState, POINTL pt, ref uint effect);
    [PreserveSig] int DragOver(uint keyState, POINTL pt, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(nint dataObject, uint keyState, POINTL pt, ref uint effect);
}

[GeneratedComInterface, Guid("4657278B-411B-11D2-839A-00C04FD918D0")]
internal unsafe partial interface IDropTargetHelper
{
    [PreserveSig] int DragEnter(nint hwndTarget, nint dataObject, POINT* pt, uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int DragOver(POINT* pt, uint effect);
    [PreserveSig] int Drop(nint dataObject, POINT* pt, uint effect);
    [PreserveSig] int Show(int show);
}

[GeneratedComInterface, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
internal unsafe partial interface IDesktopWallpaper
{
    void _SetWallpaper();
    [PreserveSig] int GetWallpaper(char* monitorId, out nint wallpaper);
    [PreserveSig] int GetMonitorDevicePathAt(uint index, out nint monitorId);
    [PreserveSig] int GetMonitorDevicePathCount(out uint count);
    [PreserveSig] int GetMonitorRECT(char* monitorId, out RECT rect);
    void _SetBackgroundColor();
    [PreserveSig] int GetBackgroundColor(out uint color);
    void _SetPosition();
    [PreserveSig] int GetPosition(out int position);
}

[GeneratedComInterface, Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4")]
internal partial interface IDataObjectAsyncCapability
{
    [PreserveSig] int SetAsyncMode(int fDoOpAsync);
    [PreserveSig] int GetAsyncMode(out int pfIsOpAsync);
}

[GeneratedComInterface, Guid("0000010E-0000-0000-C000-000000000046")]
internal unsafe partial interface IDataObjectCom
{
    [PreserveSig] int GetData(FORMATETC* pformatetcIn, STGMEDIUM* pmedium);
    void _GetDataHere();
    [PreserveSig] int QueryGetData(FORMATETC* pformatetc);
    void _GetCanonicalFormatEtc();
    void _SetData();
    void _EnumFormatEtc();
    void _DAdvise();
    void _DUnadvise();
    void _EnumDAdvise();
}

[GeneratedComInterface, Guid("0000010C-0000-0000-C000-000000000046")]
internal partial interface IPersist
{
    void _GetClassID();
}

[GeneratedComInterface, Guid("0000010B-0000-0000-C000-000000000046")]
internal unsafe partial interface IPersistFile : IPersist
{
    void _IsDirty();
    [PreserveSig] int Load(char* pszFileName, uint dwMode);
    [PreserveSig] int Save(char* pszFileName, int fRemember);
    void _SaveCompleted();
    void _GetCurFile();
}

[GeneratedComInterface, Guid("00000109-0000-0000-C000-000000000046")]
internal partial interface IPersistStream : IPersist
{
    void _IsDirty();
    [PreserveSig] int Load(nint pStm);
    void _Save();
    void _GetSizeMax();
}

[GeneratedComInterface, Guid("000214F9-0000-0000-C000-000000000046")]
internal unsafe partial interface IShellLinkW
{
    [PreserveSig] int GetPath(char* pszFile, int cch, void* pfd, uint fFlags);
    void _GetIDList();
    void _SetIDList();
    void _GetDescription();
    void _SetDescription();
    void _GetWorkingDirectory();
    void _SetWorkingDirectory();
    [PreserveSig] int GetArguments(char* pszArgs, int cch);
    [PreserveSig] int SetArguments(char* pszArgs);
    void _GetHotkey();
    void _SetHotkey();
    void _GetShowCmd();
    void _SetShowCmd();
    [PreserveSig] int GetIconLocation(char* pszIconPath, int cch, out int piIcon);
    [PreserveSig] int SetIconLocation(char* pszIconPath, int iIcon);
    void _SetRelativePath();
    void _Resolve();
    [PreserveSig] int SetPath(char* pszFile);
}

[GeneratedComInterface, Guid("D57C7288-D4AD-4768-BE02-9D969532D960")]
internal unsafe partial interface IFileOpenDialog
{
    // IModalWindow
    [PreserveSig] int Show(nint owner);
    // IFileDialog
    void _SetFileTypes(); void _SetFileTypeIndex(); void _GetFileTypeIndex(); void _Advise(); void _Unadvise();
    [PreserveSig] int SetOptions(uint options);
    [PreserveSig] int GetOptions(out uint options);
    void _SetDefaultFolder(); void _SetFolder(); void _GetFolder(); void _GetCurrentSelection();
    void _SetFileName(); void _GetFileName();
    [PreserveSig] int SetTitle(char* title);
    void _SetOkButtonLabel(); void _SetFileNameLabel();
    [PreserveSig] int GetResult(out nint item);
}

internal static class ShellGuids
{
    public static readonly Guid CLSID_FileOpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    public static readonly Guid CLSID_ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    public static readonly Guid CLSID_DesktopWallpaper = new("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");
    public static readonly Guid CLSID_DragDropHelper = new("4657278A-411B-11D2-839A-00C04FD918D0");
    public static readonly Guid CLSID_ShellLink = new("00021401-0000-0000-C000-000000000046");
    public static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    public static readonly Guid FOLDERID_Desktop = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    public static readonly Guid FOLDERID_PublicDesktop = new("C4AA340D-F20F-4863-AFEF-F87EF2E6BA25");

    public static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    public static Guid IID<T>() => typeof(T).GUID;
}

/// <summary>Bridges raw COM pointers to source-generated RCWs.</summary>
internal static class ComHelper
{
    public static readonly StrategyBasedComWrappers Wrappers = new();

    /// <summary>Wraps (and takes ownership of one reference of) a raw interface pointer.</summary>
    public static T Wrap<T>(nint p) where T : class
    {
        try { return (T)Wrappers.GetOrCreateObjectForComInstance(p, CreateObjectFlags.UniqueInstance); }
        finally { Marshal.Release(p); }
    }

    public static T? TryWrap<T>(int hr, nint p) where T : class => hr >= 0 && p != 0 ? Wrap<T>(p) : null;

    /// <summary>Returns an AddRef'd interface pointer for a managed [GeneratedComClass] object or an RCW.</summary>
    public static unsafe nint GetPointer<T>(T o) => (nint)ComInterfaceMarshaller<T>.ConvertToUnmanaged(o);

    public static T Create<T>(in Guid clsid, uint ctx = Native.CLSCTX_ALL) where T : class
    {
        Native.ThrowIfFailed(Native.CoCreateInstance(clsid, 0, ctx, typeof(T).GUID, out nint p));
        return Wrap<T>(p);
    }

    public static void Dispose(object? o)
    {
        if (o is ComObject co) co.FinalRelease();
    }
}
