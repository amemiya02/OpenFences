using OpenFences.Interop;
using OpenFences.Rendering;

namespace OpenFences.App;

/// <summary>
/// In-place text editor (fence titles, item rename). Layered fences can't host child controls,
/// so a normal EDIT control lives in a tiny non-layered container parented next to the fence.
/// Enter commits, Escape cancels, focus loss commits — like Explorer.
/// </summary>
public sealed unsafe class InlineEditor : Win32Window
{
    private const uint EN_KILLFOCUS = 0x0200, EM_SETSEL = 0x00B1, EM_SETCUEBANNER = 0x1501, WM_SETFONT = 0x0030;
    private nint _edit, _font, _background;
    private Theme _theme = null!;
    private Action<string?>? _done;

    public static InlineEditor? Active { get; private set; }

    /// <param name="cue">Example shown while the field is empty; such a field isn't a file name, so all of it is selected.</param>
    public static void Begin(nint parent, POINT parentPos, int w, int h, float fontPx, string text, Action<string?> done, string? cue, Theme theme)
    {
        Commit();
        var ed = new InlineEditor();
        (ed._done, ed._theme, ed._background) = (done, theme, Native.CreateSolidBrush(theme.Surface.ColorRef()));
        ed.Create(0, Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_CLIPSIBLINGS, parentPos.X, parentPos.Y, w, h, parent);
        ed._edit = Native.CreateWindowExW(0, "EDIT", text,
            Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_BORDER | Native.ES_AUTOHSCROLL, 0, 0, w, h, ed.Hwnd, 1,
            Native.GetModuleHandleW(null), 0);
        ed._font = Native.CreateFontW(-(int)MathF.Round(fontPx), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5 /*CLEARTYPE*/, 0, "Segoe UI");
        Native.SendMessageW(ed._edit, WM_SETFONT, ed._font, 1);
        Native.SetWindowPos(ed.Hwnd, Native.HWND_TOP, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE);
        Native.SetFocus(ed._edit);
        // Select the name without the extension, like Explorer.
        int dot = cue is null ? text.LastIndexOf('.') : -1;
        if (cue is not null) fixed (char* c = cue) Native.SendMessageW(ed._edit, EM_SETCUEBANNER, 1 /*even while focused*/, (nint)c);
        Native.SendMessageW(ed._edit, EM_SETSEL, 0, dot > 0 ? dot : -1);
        Active = ed;
    }

    /// <summary>Takes over what was typed so far, if a name is being edited.</summary>
    public static void Commit() => Active?.Finish(commit: true);

    /// <summary>Called from the message loop before dispatch. Returns true if the message was consumed.</summary>
    public static bool PreTranslate(MSG* m)
    {
        var a = Active;
        if (a is null || m->hwnd != a._edit || m->message != Native.WM_KEYDOWN) return false;
        if (m->wParam == Native.VK_RETURN) { a.Finish(true); return true; }
        if (m->wParam == Native.VK_ESCAPE) { a.Finish(false); return true; }
        return false;
    }

    private void Finish(bool commit)
    {
        if (Active != this) return;
        Active = null;
        string? text = commit ? Native.GetWindowText(_edit) : null;
        var done = _done;
        _done = null;
        Dispose();
        done?.Invoke(text);
    }

    protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
    {
        if (msg == Native.WM_CTLCOLOREDIT)
        {
            handled = true;
            Native.SetTextColor(w, _theme.Text.ColorRef());
            Native.SetBkColor(w, _theme.Surface.ColorRef());
            return _background;
        }
        handled = false;
        if (msg == Native.WM_COMMAND && (uint)Native.HiWord(w) == EN_KILLFOCUS)
        {
            handled = true;
            Finish(true);
        }
        return 0;
    }

    protected override void OnWindowDestroyed()
    {
        if (_font != 0) { Native.DeleteObject(_font); _font = 0; }
        if (_background != 0) { Native.DeleteObject(_background); _background = 0; }
        if (Active == this) { Active = null; _done?.Invoke(null); }
    }
}
