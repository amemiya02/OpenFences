using System.Runtime.InteropServices;

namespace OpenFences.Interop;

// Hand-written, blittable Win32 surface. Every signature uses [LibraryImport] so the
// whole app stays trimming / NativeAOT clean (no runtime marshalling stubs).

[StructLayout(LayoutKind.Sequential)]
public struct POINT
{
    public int X, Y;
    public POINT(int x, int y) { X = x; Y = y; }
    public override readonly string ToString() => $"({X},{Y})";
}

[StructLayout(LayoutKind.Sequential)]
public struct SIZE
{
    public int cx, cy;
    public SIZE(int x, int y) { cx = x; cy = y; }
}

[StructLayout(LayoutKind.Sequential)]
public struct RECT
{
    public int Left, Top, Right, Bottom;
    public RECT(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; }
    public readonly int Width => Right - Left;
    public readonly int Height => Bottom - Top;
    public override readonly string ToString() => $"[{Left},{Top} {Width}x{Height}]";
}

[StructLayout(LayoutKind.Sequential)]
public struct MSG
{
    public nint hwnd;
    public uint message;
    public nint wParam;
    public nint lParam;
    public uint time;
    public POINT pt;
    public uint lPrivate;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct WNDCLASSEXW
{
    public uint cbSize;
    public uint style;
    public delegate* unmanaged<nint, uint, nint, nint, nint> lpfnWndProc;
    public int cbClsExtra;
    public int cbWndExtra;
    public nint hInstance;
    public nint hIcon;
    public nint hCursor;
    public nint hbrBackground;
    public char* lpszMenuName;
    public char* lpszClassName;
    public nint hIconSm;
}

[StructLayout(LayoutKind.Sequential)]
public struct BLENDFUNCTION
{
    public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
}

[StructLayout(LayoutKind.Sequential)]
public struct BITMAPINFOHEADER
{
    public uint biSize;
    public int biWidth;
    public int biHeight;
    public ushort biPlanes;
    public ushort biBitCount;
    public uint biCompression;
    public uint biSizeImage;
    public int biXPelsPerMeter;
    public int biYPelsPerMeter;
    public uint biClrUsed;
    public uint biClrImportant;
}

[StructLayout(LayoutKind.Sequential)]
public struct BITMAP
{
    public int bmType;
    public int bmWidth;
    public int bmHeight;
    public int bmWidthBytes;
    public ushort bmPlanes;
    public ushort bmBitsPixel;
    public nint bmBits;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct MONITORINFOEXW
{
    public uint cbSize;
    public RECT rcMonitor;
    public RECT rcWork;
    public uint dwFlags;
    public fixed char szDevice[32];
}

[StructLayout(LayoutKind.Sequential)]
public struct TRACKMOUSEEVENT
{
    public uint cbSize;
    public uint dwFlags;
    public nint hwndTrack;
    public uint dwHoverTime;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NOTIFYICONDATAW
{
    public uint cbSize;
    public nint hWnd;
    public uint uID;
    public uint uFlags;
    public uint uCallbackMessage;
    public nint hIcon;
    public fixed char szTip[128];
    public uint dwState;
    public uint dwStateMask;
    public fixed char szInfo[256];
    public uint uVersion;
    public fixed char szInfoTitle[64];
    public uint dwInfoFlags;
    public Guid guidItem;
    public nint hBalloonIcon;
}

[StructLayout(LayoutKind.Sequential)]
public struct ICONINFO
{
    public int fIcon;
    public int xHotspot;
    public int yHotspot;
    public nint hbmMask;
    public nint hbmColor;
}

[StructLayout(LayoutKind.Sequential)]
public struct SHELLEXECUTEINFOW
{
    public uint cbSize;
    public uint fMask;
    public nint hwnd;
    public nint lpVerb;
    public nint lpFile;
    public nint lpParameters;
    public nint lpDirectory;
    public int nShow;
    public nint hInstApp;
    public nint lpIDList;
    public nint lpClass;
    public nint hkeyClass;
    public uint dwHotKey;
    public nint hIconOrMonitor;
    public nint hProcess;
}

[StructLayout(LayoutKind.Sequential)]
public struct CMINVOKECOMMANDINFOEX
{
    public uint cbSize;
    public uint fMask;
    public nint hwnd;
    public nint lpVerb;
    public nint lpParameters;
    public nint lpDirectory;
    public int nShow;
    public uint dwHotKey;
    public nint hIcon;
    public nint lpTitle;
    public nint lpVerbW;
    public nint lpParametersW;
    public nint lpDirectoryW;
    public nint lpTitleW;
    public POINT ptInvoke;
}

[StructLayout(LayoutKind.Sequential)]
public struct SHChangeNotifyEntry
{
    public nint pidl;
    public int fRecursive;
}

/// <summary>OLE VARIANT (24 bytes on x64). Only VT_EMPTY / VT_I4 are used.</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
public struct VARIANT
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(8)] public int intVal;
    [FieldOffset(8)] public nint ptrVal;
}

public static unsafe partial class Native
{
    // ---- Window messages ----------------------------------------------------------------
    public const uint WM_CREATE = 0x0001, WM_DESTROY = 0x0002, WM_SIZE = 0x0005, WM_SETFOCUS = 0x0007,
        WM_KILLFOCUS = 0x0008, WM_CLOSE = 0x0010, WM_QUIT = 0x0012, WM_SETTINGCHANGE = 0x001A,
        WM_CANCELMODE = 0x001F, WM_SETCURSOR = 0x0020, WM_MOUSEACTIVATE = 0x0021, WM_WINDOWPOSCHANGING = 0x0046,
        WM_NCHITTEST = 0x0084, WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_CHAR = 0x0102,
        WM_SYSKEYDOWN = 0x0104, WM_COMMAND = 0x0111, WM_TIMER = 0x0113, WM_INITMENUPOPUP = 0x0117,
        WM_MENUCHAR = 0x0120, WM_MEASUREITEM = 0x002C, WM_DRAWITEM = 0x002B, WM_MENUSELECT = 0x011F,
        WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203,
        WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_MBUTTONUP = 0x0208, WM_MOUSEWHEEL = 0x020A,
        WM_CAPTURECHANGED = 0x0215, WM_MOUSELEAVE = 0x02A3, WM_DPICHANGED = 0x02E0,
        WM_DISPLAYCHANGE = 0x007E, WM_THEMECHANGED = 0x031A, WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320,
        WM_GETDLGCODE = 0x0087, WM_APP = 0x8000, WM_USER = 0x0400, WM_CONTEXTMENU = 0x007B;

    public const int GWLP_USERDATA = -21, GWL_STYLE = -16, GWL_EXSTYLE = -20, GWLP_HWNDPARENT = -8;

    public const uint WS_CHILD = 0x40000000, WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000,
        WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000, WS_BORDER = 0x00800000;
    public const uint WS_EX_LAYERED = 0x00080000, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000,
        WS_EX_TRANSPARENT = 0x00000020, WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    public const uint ES_AUTOHSCROLL = 0x0080, ES_CENTER = 0x0001, ES_MULTILINE = 0x0004;

    public const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOREDRAW = 0x0008,
        SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040, SWP_HIDEWINDOW = 0x0080, SWP_NOOWNERZORDER = 0x0200;
    public static readonly nint HWND_TOP = 0, HWND_BOTTOM = 1, HWND_MESSAGE = -3;

    public const int SW_HIDE = 0, SW_SHOWNORMAL = 1, SW_SHOWNOACTIVATE = 4, SW_SHOW = 5;

    public const int MK_LBUTTON = 0x0001, MK_RBUTTON = 0x0002, MK_SHIFT = 0x0004, MK_CONTROL = 0x0008;
    public const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_ESCAPE = 0x1B, VK_RETURN = 0x0D,
        VK_DELETE = 0x2E, VK_F2 = 0x71, VK_F5 = 0x74, VK_LEFT = 0x25, VK_UP = 0x26, VK_RIGHT = 0x27, VK_DOWN = 0x28,
        VK_HOME = 0x24, VK_END = 0x23, VK_A = 0x41, VK_LBUTTON = 0x01, VK_RBUTTON = 0x02, VK_APPS = 0x5D;

    public const uint TME_LEAVE = 0x00000002;
    public const int IDC_ARROW = 32512, IDC_SIZEWE = 32644, IDC_SIZENS = 32645, IDC_SIZENWSE = 32642,
        IDC_SIZENESW = 32643, IDC_SIZEALL = 32646, IDC_HAND = 32649;

    public const uint MF_STRING = 0x0000, MF_SEPARATOR = 0x0800, MF_GRAYED = 0x0001, MF_CHECKED = 0x0008, MF_POPUP = 0x0010;
    public const uint TPM_RETURNCMD = 0x0100, TPM_RIGHTBUTTON = 0x0002, TPM_NONOTIFY = 0x0080;

    public const uint MONITOR_DEFAULTTONEAREST = 2, MONITOR_DEFAULTTOPRIMARY = 1;
    public const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79,
        SM_CXDRAG = 68, SM_CYDRAG = 69;

    public const uint ULW_ALPHA = 0x00000002;
    public const byte AC_SRC_OVER = 0, AC_SRC_ALPHA = 1;

    public const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    public const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_SHOWTIP = 0x80;
    public const uint NOTIFYICON_VERSION_4 = 4;
    public const uint NIN_SELECT = WM_USER, NIN_KEYSELECT = WM_USER + 1;

    public const uint SEE_MASK_INVOKEIDLIST = 0x0000000C, SEE_MASK_FLAG_LOG_USAGE = 0x04000000,
        SEE_MASK_ASYNCOK = 0x00100000;

    public const int S_OK = 0, S_FALSE = 1;
    public static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;
    public const int MDT_EFFECTIVE_DPI = 0;

    public const uint COINIT_APARTMENTTHREADED = 0x2, COINIT_DISABLE_OLE1DDE = 0x4;
    public const uint CLSCTX_ALL = 0x17, CLSCTX_LOCAL_SERVER = 0x4, CLSCTX_INPROC_SERVER = 0x1;

    // ---- user32 ------------------------------------------------------------------------
    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial ushort RegisterClassExW(WNDCLASSEXW* wc);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateWindowExW(uint exStyle, string className, string? windowName, uint style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll")] public static partial nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyWindow(nint hwnd);
    [LibraryImport("user32.dll")] public static partial int GetMessageW(MSG* msg, nint hwnd, uint min, uint max);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool TranslateMessage(MSG* msg);
    [LibraryImport("user32.dll")] public static partial nint DispatchMessageW(MSG* msg);
    [LibraryImport("user32.dll")] public static partial void PostQuitMessage(int code);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool PeekMessageW(MSG* msg, nint hwnd, uint min, uint max, uint remove);

    /// <summary>Waits while still pumping messages, so cross-apartment COM callbacks into this STA can run.</summary>
    public static void PumpFor(int milliseconds)
    {
        long end = Environment.TickCount64 + milliseconds;
        MSG m;
        while (Environment.TickCount64 < end)
        {
            while (PeekMessageW(&m, 0, 0, 0, 1 /*PM_REMOVE*/)) { TranslateMessage(&m); DispatchMessageW(&m); }
            Thread.Sleep(10);
        }
    }

    [LibraryImport("user32.dll")] private static partial uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint ms, uint wakeMask, uint flags);

    /// <summary>Waits for the event, a message for this thread or the timeout (-1 = none), then dispatches what has arrived.</summary>
    public static void WaitAndPump(AutoResetEvent wake, int milliseconds)
    {
        nint h = wake.SafeWaitHandle.DangerousGetHandle();
        MsgWaitForMultipleObjectsEx(1, &h, (uint)milliseconds, 0x04FF /*QS_ALLINPUT*/, 0x4 /*MWMO_INPUTAVAILABLE*/);
        MSG m;
        while (PeekMessageW(&m, 0, 0, 0, 1 /*PM_REMOVE*/)) { TranslateMessage(&m); DispatchMessageW(&m); }
    }
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [LibraryImport("user32.dll")] public static partial nint SendMessageW(nint hwnd, uint msg, nint w, nint l);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ShowWindow(nint hwnd, int cmd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetWindowRect(nint hwnd, out RECT rc);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetClientRect(nint hwnd, out RECT rc);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ScreenToClient(nint hwnd, ref POINT pt);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ClientToScreen(nint hwnd, ref POINT pt);
    [LibraryImport("user32.dll")] public static partial nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [LibraryImport("user32.dll")] public static partial nint GetWindowLongPtrW(nint hwnd, int index);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial nint FindWindowW(string? cls, string? name);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial nint FindWindowExW(nint parent, nint after, string? cls, string? name);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool EnumWindows(delegate* unmanaged<nint, nint, int> cb, nint lParam);
    [LibraryImport("user32.dll")] public static partial int GetClassNameW(nint hwnd, char* buf, int max);
    [LibraryImport("user32.dll")] public static partial nint GetParent(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsWindow(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsWindowVisible(nint hwnd);
    [LibraryImport("user32.dll")] public static partial nint WindowFromPoint(POINT pt);
    [LibraryImport("user32.dll")] public static partial nint GetAncestor(nint hwnd, uint flags);
    [LibraryImport("user32.dll")] public static partial nint SetCapture(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ReleaseCapture();
    [LibraryImport("user32.dll")] public static partial nint GetCapture();
    [LibraryImport("user32.dll")] public static partial nint SetFocus(nint hwnd);
    [LibraryImport("user32.dll")] public static partial nint GetFocus();
    [LibraryImport("user32.dll")] public static partial nint SetCursor(nint cursor);
    [LibraryImport("user32.dll")] public static partial nint LoadCursorW(nint inst, nint name);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetCursorPos(out POINT pt);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);
    [LibraryImport("user32.dll")] public static partial nuint SetTimer(nint hwnd, nuint id, uint ms, nint proc);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool KillTimer(nint hwnd, nuint id);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UpdateLayeredWindow(nint hwnd, nint hdcDst, POINT* pptDst, SIZE* psize, nint hdcSrc, POINT* pptSrc, uint crKey, BLENDFUNCTION* pblend, uint flags);
    [LibraryImport("user32.dll")] public static partial nint GetDC(nint hwnd);
    [LibraryImport("user32.dll")] public static partial int ReleaseDC(nint hwnd, nint hdc);
    [LibraryImport("user32.dll")] public static partial nint MonitorFromRect(in RECT rc, uint flags);
    [LibraryImport("user32.dll")] public static partial nint MonitorFromPoint(POINT pt, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetMonitorInfoW(nint mon, MONITORINFOEXW* info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumDisplayMonitors(nint hdc, nint clip, delegate* unmanaged<nint, nint, RECT*, nint, int> cb, nint data);
    [LibraryImport("user32.dll")] public static partial nint SetProcessDpiAwarenessContext(nint ctx);
    [LibraryImport("user32.dll")] public static partial int GetSystemMetrics(int index);
    [LibraryImport("user32.dll")] public static partial uint GetDoubleClickTime();
    [LibraryImport("user32.dll")] public static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [LibraryImport("user32.dll")] public static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint tpm);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyMenu(nint menu);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial uint RegisterWindowMessageW(string name);
    [LibraryImport("user32.dll")] public static partial nint CreateIconIndirect(ICONINFO* info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetIconInfo(nint icon, out ICONINFO info);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint PrivateExtractIconsW(string file, int index, int cx, int cy, out nint icon, out uint iconId, uint count, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyIcon(nint icon);
    [LibraryImport("user32.dll")] public static partial short GetKeyState(int vk);
    [LibraryImport("user32.dll")] public static partial short GetAsyncKeyState(int vk);
    [LibraryImport("user32.dll")] public static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [LibraryImport("user32.dll")] public static partial uint GetDpiForWindow(nint hwnd);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowTextW(nint hwnd, string text);
    [LibraryImport("user32.dll")] public static partial int GetWindowTextW(nint hwnd, char* buf, int max);
    [LibraryImport("user32.dll")] public static partial int GetWindowTextLengthW(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool AllowSetForegroundWindow(uint pid);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsChild(nint parent, nint child);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MessageBoxW(nint hwnd, string text, string caption, uint type);
    public const uint MB_OK = 0x0, MB_YESNOCANCEL = 0x3, MB_ICONINFORMATION = 0x40, MB_ICONWARNING = 0x30, MB_SETFOREGROUND = 0x10000;
    public const int IDCANCEL = 2, IDYES = 6, IDNO = 7;
    public const uint NIF_INFO = 0x10, NIIF_INFO = 0x1, NIIF_RESPECT_QUIET_TIME = 0x80, NIN_BALLOONUSERCLICK = WM_USER + 5;

    public const uint LVM_GETNEXTITEM = 0x100C, LVM_GETEDITCONTROL = 0x1018;
    public const nint LVNI_DROPHILITED = 0x0008;
    public const uint SMTO_ABORTIFHUNG = 0x0002;
    public const int DRAGDROP_S_DROP = 0x00040100, DRAGDROP_S_CANCEL = 0x00040101, DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;

    public const int TDF_ALLOW_DIALOG_CANCELLATION = 0x0008, TDF_USE_COMMAND_LINKS = 0x0010, TDF_SIZE_TO_CONTENT = 0x01000000;
    public const int TDCBF_CANCEL_BUTTON = 0x0008;
    public static readonly nint TD_WARNING_ICON = unchecked((nint)(ushort)0xFFFF), TD_INFORMATION_ICON = unchecked((nint)(ushort)0xFFFD);

    [LibraryImport("user32.dll")]
    public static partial nint SendMessageTimeoutW(nint hwnd, uint msg, nint w, nint l, uint flags, uint timeoutMs, out nint result);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterClipboardFormatW(string name);

    [LibraryImport("comctl32.dll")]
    public static partial int TaskDialogIndirect(TASKDIALOGCONFIG* config, out int button, out int radioButton, out int verificationChecked);

    // WinEvents (out-of-context: delivered to our message loop, nothing injected into Explorer)
    public const uint EVENT_OBJECT_CREATE = 0x8000, EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_REORDER = 0x8004,
        EVENT_OBJECT_LOCATIONCHANGE = 0x800B, WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    [LibraryImport("user32.dll")]
    public static partial nint SetWinEventHook(uint eventMin, uint eventMax, nint hmod,
        delegate* unmanaged<nint, uint, nint, int, int, uint, uint, void> proc, uint pid, uint tid, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool UnhookWinEvent(nint hook);

    [LibraryImport("user32.dll")] public static partial nint LoadImageW(nint inst, nint name, uint type, int cx, int cy, uint flags);

    // ---- gdi32 -------------------------------------------------------------------------
    [LibraryImport("gdi32.dll")] public static partial nint CreateCompatibleDC(nint hdc);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteDC(nint hdc);
    [LibraryImport("gdi32.dll")] public static partial nint SelectObject(nint hdc, nint obj);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteObject(nint obj);
    [LibraryImport("gdi32.dll")] public static partial nint CreateDIBSection(nint hdc, BITMAPINFOHEADER* bmi, uint usage, out nint bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")] public static partial int GetDIBits(nint hdc, nint hbm, uint start, uint lines, void* bits, BITMAPINFOHEADER* bmi, uint usage);
    [LibraryImport("gdi32.dll")] public static partial int GetObjectW(nint obj, int size, void* buf);
    [LibraryImport("gdi32.dll")] public static partial nint CreateBitmap(int w, int h, uint planes, uint bpp, void* bits);
    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateFontW(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike,
        uint charset, uint outPrec, uint clipPrec, uint quality, uint pitch, string face);

    // ---- shcore / dwmapi / kernel32 ----------------------------------------------------
    [LibraryImport("shcore.dll")] public static partial int GetDpiForMonitor(nint mon, int type, out uint dpiX, out uint dpiY);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial nint GetModuleHandleW(string? name);
    [LibraryImport("kernel32.dll")] public static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32.dll")] public static partial nint GlobalLock(nint hMem);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GlobalUnlock(nint hMem);

    // ---- ole32 -------------------------------------------------------------------------
    [LibraryImport("ole32.dll")] public static partial int OleInitialize(nint reserved);
    [LibraryImport("ole32.dll")] public static partial void OleUninitialize();
    [LibraryImport("ole32.dll")] public static partial int CoInitializeEx(nint reserved, uint coinit);
    [LibraryImport("ole32.dll")] public static partial void CoUninitialize();
    [LibraryImport("ole32.dll")] public static partial int RegisterDragDrop(nint hwnd, nint dropTarget);
    [LibraryImport("ole32.dll")] public static partial int RevokeDragDrop(nint hwnd);
    [LibraryImport("ole32.dll")] public static partial int CoCreateInstance(in Guid clsid, nint outer, uint ctx, in Guid iid, out nint ppv);
    [LibraryImport("ole32.dll")] public static partial void CoTaskMemFree(nint p);
    [LibraryImport("ole32.dll")] public static partial void ReleaseStgMedium(STGMEDIUM* medium);

    // ---- shell32 -----------------------------------------------------------------------
    [LibraryImport("shell32.dll")] public static partial int SHGetDesktopFolder(out nint ppshf);
    [LibraryImport("shell32.dll")] public static partial int SHCreateItemFromIDList(nint pidl, in Guid riid, out nint ppv);
    [LibraryImport("shell32.dll")] public static partial int SHGetNameFromIDList(nint pidl, uint sigdn, out nint name);
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHParseDisplayName(string name, nint pbc, out nint pidl, uint sfgaoIn, out uint sfgaoOut);
    [LibraryImport("shlwapi.dll")] public static unsafe partial nint SHCreateMemStream(byte* pInit, uint cbInit);
    [LibraryImport("shell32.dll")] public static partial int SHBindToObject(nint folder, nint pidl, nint pbc, in Guid riid, out nint ppv);
    [LibraryImport("shell32.dll")] public static partial int SHBindToParent(nint pidl, in Guid riid, out nint ppv, out nint pidlLast);
    [LibraryImport("shell32.dll")] public static partial uint ILGetSize(nint pidl);
    [LibraryImport("shell32.dll")] public static partial void ILFree(nint pidl);
    [LibraryImport("shell32.dll")] public static partial nint ILClone(nint pidl);
    [LibraryImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ILIsEqual(nint a, nint b);
    [LibraryImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ShellExecuteExW(SHELLEXECUTEINFOW* info);
    [LibraryImport("shell32.dll")] public static partial int SHDoDragDrop(nint hwnd, nint dataObject, nint dropSource, uint okEffects, out uint effect);
    [LibraryImport("shell32.dll")] public static partial int SHCreateShellItemArrayFromDataObject(nint pdo, in Guid riid, out nint ppv);
    [LibraryImport("shell32.dll")] public static partial int SHGetIDListFromObject(nint punk, out nint pidl);
    [LibraryImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool Shell_NotifyIconW(uint msg, NOTIFYICONDATAW* data);
    [LibraryImport("shell32.dll")]
    public static partial uint SHChangeNotifyRegister(nint hwnd, int sources, int events, uint msg, int entries, SHChangeNotifyEntry* items);
    [LibraryImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SHChangeNotifyDeregister(uint id);
    [LibraryImport("shell32.dll")] public static partial nint SHChangeNotification_Lock(nint hChange, uint procId, out nint* pppidl, out int lEvent);
    [LibraryImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SHChangeNotification_Unlock(nint hLock);
    [LibraryImport("shell32.dll", EntryPoint = "SHChangeNotify", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void SHChangeNotifyW(int eventId, uint flags, string item1, nint item2);
    /// <summary>SHChangeNotify with SHCNF_PATHW | SHCNF_FLUSH.</summary>
    public static void SHChangeNotifyPath(int eventId, string path) => SHChangeNotifyW(eventId, 0x0005 | 0x1000, path, 0);
    /// <summary>SHChangeNotify with SHCNF_PATHW | SHCNF_FLUSHNOWAIT: delivered promptly without blocking on listeners.</summary>
    public static void SHChangeNotifyPathNoWait(int eventId, string path) => SHChangeNotifyW(eventId, 0x0005 | 0x3000, path, 0);
    [LibraryImport("shell32.dll")] public static partial int SHGetKnownFolderPath(in Guid rfid, uint flags, nint token, out nint path);
    [LibraryImport("shell32.dll")] public static partial int SHFileOperationW(SHFILEOPSTRUCTW* op);
    public const uint FO_DELETE = 3;
    // FOF_WANTNUKEWARNING: if the file cannot be recycled (bin disabled or full), ask instead of silently deleting it for good.
    public const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400, FOF_WANTNUKEWARNING = 0x4000;

    // ---- kernel32 file system -------------------------------------------------------------
    /// <summary>MoveFileExW. Without MOVEFILE_COPY_ALLOWED a move across volumes fails instead of copying.</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool MoveFileEx(string from, string to, uint flags);
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CreateHardLinkW(string link, string existing, nint security);

    public const nint INVALID_HANDLE = -1;
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseHandle(nint h);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandle(nint h, BY_HANDLE_FILE_INFORMATION* info);
    [LibraryImport("kernel32.dll")] private static partial uint GetFinalPathNameByHandleW(nint h, char* path, uint cch, uint flags);

    /// <summary>
    /// Opens a file or folder without any data access, sharing everything: it neither disturbs other
    /// programs nor makes a cloud-only file download. Returns <see cref="INVALID_HANDLE"/> on failure.
    /// </summary>
    public static nint OpenForMetadata(string path) =>
        CreateFileW(Extended(path), 0x80 /*FILE_READ_ATTRIBUTES*/, 7 /*read|write|delete*/, 0, 3 /*OPEN_EXISTING*/, 0x02000000 /*FILE_FLAG_BACKUP_SEMANTICS: folders*/, 0);

    /// <summary>False while another program has the file open. A file that is gone isn't in use.</summary>
    public static bool CanOpenExclusively(string file)
    {
        // OPEN_REPARSE_POINT: looks at a link or cloud placeholder itself, without downloading anything.
        nint h = CreateFileW(Extended(file), 0x80000000 /*GENERIC_READ*/, 0, 0, 3 /*OPEN_EXISTING*/, 0x00200000 /*FILE_FLAG_OPEN_REPARSE_POINT*/, 0);
        if (h == INVALID_HANDLE) return Marshal.GetLastPInvokeError() is 2 or 3; // file / path not found
        CloseHandle(h);
        return true;
    }

    /// <summary>Paths beyond MAX_PATH need the \\?\ prefix unless the user enabled long paths.</summary>
    private static string Extended(string path) =>
        path.Length < 240 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    /// <summary>The path of an existing file or folder with links resolved ("C:\…", "\\server\share\…"), or null.</summary>
    public static string? FinalPath(string path)
    {
        nint h = OpenForMetadata(path);
        if (h == INVALID_HANDLE) return null;
        try
        {
            var buf = new char[1024];
            for (int attempt = 0; attempt < 2; attempt++)
                fixed (char* p = buf)
                {
                    uint n = GetFinalPathNameByHandleW(h, p, (uint)buf.Length, 0);
                    if (n == 0) return null;
                    if (n >= buf.Length) { buf = new char[n + 1]; continue; }
                    string s = new(p, 0, (int)n);
                    return s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + s[8..]
                        : s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
                }
            return null;
        }
        finally { CloseHandle(h); }
    }

    // ---- helpers -----------------------------------------------------------------------
    public static int LoWord(nint v) => (short)((long)v & 0xFFFF);
    public static int HiWord(nint v) => (short)(((long)v >> 16) & 0xFFFF);
    public static POINT PointFromLParam(nint l) => new(LoWord(l), HiWord(l));
    public static bool KeyDown(int vk) => (GetKeyState(vk) & 0x8000) != 0;

    public static string GetClassName(nint hwnd)
    {
        char* buf = stackalloc char[256];
        int n = GetClassNameW(hwnd, buf, 256);
        return new string(buf, 0, n);
    }

    public static string GetWindowText(nint hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0) return string.Empty;
        var buf = new char[len + 1];
        fixed (char* p = buf) { int n = GetWindowTextW(hwnd, p, buf.Length); return new string(p, 0, n); }
    }

    public static string? TakeCoTaskString(nint p)
    {
        if (p == 0) return null;
        try { return Marshal.PtrToStringUni(p); } finally { CoTaskMemFree(p); }
    }

    public static void ThrowIfFailed(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    public static uint DpiForRect(in RECT rc)
    {
        var mon = MonitorFromRect(rc, MONITOR_DEFAULTTONEAREST);
        return GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out uint x, out _) == 0 ? x : 96u;
    }

    public static RECT VirtualScreen() => new(
        GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_XVIRTUALSCREEN) + GetSystemMetrics(SM_CXVIRTUALSCREEN),
        GetSystemMetrics(SM_YVIRTUALSCREEN) + GetSystemMetrics(SM_CYVIRTUALSCREEN));
}

[StructLayout(LayoutKind.Sequential)]
public struct BY_HANDLE_FILE_INFORMATION
{
    public uint dwFileAttributes;
    public uint ftCreationLow, ftCreationHigh, ftAccessLow, ftAccessHigh, ftWriteLow, ftWriteHigh;
    public uint dwVolumeSerialNumber;
    public uint nFileSizeHigh, nFileSizeLow;
    public uint nNumberOfLinks;
    public uint nFileIndexHigh, nFileIndexLow;
}

// Natural alignment: correct for the x64 / ARM64 builds OpenFences ships (x86 Windows packs this struct to 1 byte).
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SHFILEOPSTRUCTW
{
    public nint hwnd;
    public uint wFunc;
    public char* pFrom;
    public char* pTo;
    public ushort fFlags;
    public int fAnyOperationsAborted;
    public nint hNameMappings;
    public char* lpszProgressTitle;
}

[StructLayout(LayoutKind.Sequential)]
public struct FORMATETC
{
    public ushort cfFormat;
    public nint ptd;
    public uint dwAspect;
    public int lindex;
    public uint tymed;
}

[StructLayout(LayoutKind.Sequential)]
public struct STGMEDIUM
{
    public uint tymed;
    public nint data;
    public nint pUnkForRelease;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct DROPDESCRIPTION
{
    public int type;
    public fixed char szMessage[260];
    public fixed char szInsert[260];
}

// CommCtrl.h wraps TASKDIALOG_BUTTON and TASKDIALOGCONFIG in <pshpack1.h> on both x86 and x64.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct TASKDIALOG_BUTTON
{
    public int nButtonID;
    public char* pszButtonText;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct TASKDIALOGCONFIG
{
    public uint cbSize;
    public nint hwndParent;
    public nint hInstance;
    public int dwFlags;
    public int dwCommonButtons;
    public char* pszWindowTitle;
    public nint pszMainIcon;
    public char* pszMainInstruction;
    public char* pszContent;
    public uint cButtons;
    public TASKDIALOG_BUTTON* pButtons;
    public int nDefaultButton;
    public uint cRadioButtons;
    public TASKDIALOG_BUTTON* pRadioButtons;
    public int nDefaultRadioButton;
    public char* pszVerificationText;
    public char* pszExpandedInformation;
    public char* pszExpandedControlText;
    public char* pszCollapsedControlText;
    public nint pszFooterIcon;
    public char* pszFooter;
    public nint pfCallback;
    public nint lpCallbackData;
    public uint cxWidth;
}
