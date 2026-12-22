using System.Numerics;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using RectI = OpenFences.Core.RectI;
using Rect = Vortice.Mathematics.Rect;

namespace OpenFences.Fences;

/// <summary>
/// One fence: a per-pixel-alpha layered child window of Explorer's desktop view, rendered with
/// Direct2D into a DIB and presented with UpdateLayeredWindow. Only redraws on change; animations
/// (scroll, roll-up) run on the manager's frame timer and stop as soon as they settle.
/// </summary>
internal sealed unsafe class FenceWindow : Win32Window, IDropHandler
{
    private enum Zone { None, Title, RollButton, MenuButton, Content, Edge }
    private enum DragMode { None, PendingTitle, PendingItem, Moving, Resizing }

    private const nuint TimerPeekOpen = 10, TimerPeekClose = 11;

    private readonly FenceManager _mgr;
    private readonly LayeredSurface _surface = new();
    public FenceModel Model { get; }

    /// <summary>Fence body in screen pixels (excludes the shadow margin).</summary>
    public RectI Body { get; private set; }
    private float _scroll, _scrollTarget;
    private float _roll, _rollTarget; // 0 = expanded, 1 = rolled up
    private bool _peeking, _hoverInside, _focused;
    private int _hoverItem = -1, _focusItem = -1, _anchorItem = -1;
    private Zone _hoverZone;
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);

    private DragMode _drag;
    private POINT _dragStartScreen;
    private RectI _dragStartBody;
    private Edge _resizeEdges;
    private int _pressedItem = -1;

    // OLE drop state
    private int _dropIndex = -1;
    private DropKind _dropKind;
    private List<string> _dropNames = [];
    private DesktopDropForwarder? _portalDrop;
    private enum DropKind { None, Internal, Desktop, External, Portal }

    private readonly TypeAhead _typeAhead = new();
    private IReadOnlyList<DesktopItem> _shown = []; // what the item indices above refer to
    private string? _selectWhenShown;
    private (Theme Base, string? Color, Theme Mixed)? _theme;

    public FenceWindow(FenceManager mgr, FenceModel model, RectI body)
    {
        _mgr = mgr;
        Model = model;
        Body = body;
        _roll = _rollTarget = model.RolledUp ? 1 : 0;
        CreateWindow();
    }

    // ---- metrics (device pixels) --------------------------------------------------------

    private float S => Model.Dpi / 96f;
    private int Margin => (int)MathF.Round(6 * S);
    private float TitleH => MathF.Round(32 * S);
    private float Radius => 8 * S;
    private float Pad => 6 * S;
    public int IconPx => (int)MathF.Round((Model.IconSize > 0 ? Model.IconSize : _mgr.DesktopIconSize) * S);
    private float LabelPx => 12 * S;
    private float CellW => MathF.Max(IconPx + 30 * S, 78 * S);
    private float CellH => IconPx + 10 * S + LabelPx * 2.7f + 6 * S;
    private float ContentTop => TitleH;
    private float ViewH => MathF.Max(0, Body.H - TitleH - Pad);
    private float CurrentH => TitleH + (Body.H - TitleH) * (1 - _roll);

    private IReadOnlyList<DesktopItem> Items => _mgr.ItemsOf(Model);
    private FolderPortal? Portal => _mgr.PortalOf(Model);
    private FenceGrid Grid => new(CellW, CellH, Body.W - 2 * Pad, Items.Count);
    private float MaxScroll => MathF.Max(0, Grid.ContentHeight - ViewH);

    public RectI VisibleRect => Body with { H = (int)CurrentH };

    /// <summary>Items actually drawn in the last frame (after culling) — for --bench.</summary>
    public int LastDrawnItems { get; private set; }
    public bool IsRolledUp => _rollTarget >= 1;

    // ---- window lifetime ----------------------------------------------------------------

    private void CreateWindow()
    {
        var parent = _mgr.Desktop.DefView;
        uint style = parent != 0 ? Native.WS_CHILD | Native.WS_CLIPSIBLINGS : Native.WS_POPUP;
        // NOPARENTNOTIFY: creating/destroying a child must never SendMessage into Explorer
        // (a hung Explorer would otherwise hang us, including during shutdown).
        uint ex = Native.WS_EX_LAYERED | 0x4 /*WS_EX_NOPARENTNOTIFY*/ | (parent != 0 ? 0 : Native.WS_EX_TOOLWINDOW);
        var pos = _mgr.ToParent(new POINT(Body.X - Margin, Body.Y - Margin));
        Create(ex, style, pos.X, pos.Y, Body.W + 2 * Margin, (int)CurrentH + 2 * Margin, parent, "OpenFences fence");
        DropTarget.Register(Hwnd, this, _mgr.DropHelper);
        Render();
        Native.SetWindowPos(Hwnd, Native.HWND_TOP, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    /// <summary>Recreates the HWND (Explorer restarted, so our parent vanished).</summary>
    public void Reattach()
    {
        if (Hwnd != 0) { Native.RevokeDragDrop(Hwnd); Native.DestroyWindow(Hwnd); }
        CreateWindow();
    }

    public override void Dispose()
    {
        if (Hwnd != 0) Native.RevokeDragDrop(Hwnd);
        base.Dispose();
        _surface.Dispose();
    }

    public void SetBody(RectI body, bool persist)
    {
        Body = body;
        UpdatePlacement();
        if (persist)
        {
            _mgr.CapturePlacement(this);
            _mgr.ScheduleSave();
        }
    }

    private void UpdatePlacement()
    {
        if (Hwnd == 0) return;
        var pos = _mgr.ToParent(new POINT(Body.X - Margin, Body.Y - Margin));
        Native.SetWindowPos(Hwnd, 0, pos.X, pos.Y, Body.W + 2 * Margin, (int)CurrentH + 2 * Margin,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOREDRAW);
        Render();
    }

    // ---- animation ----------------------------------------------------------------------

    /// <summary>Advances animations; returns true while still animating.</summary>
    public bool Tick(float dt)
    {
        bool anim = false;
        float k = 1 - MathF.Exp(-dt * 18f); // critically-damped-ish exponential approach
        if (MathF.Abs(_scrollTarget - _scroll) > 0.5f) { _scroll += (_scrollTarget - _scroll) * k; anim = true; }
        else _scroll = _scrollTarget;

        float prevRoll = _roll;
        if (MathF.Abs(_rollTarget - _roll) > 0.002f) { _roll += (_rollTarget - _roll) * k; anim = true; }
        else _roll = _rollTarget;

        if (_roll != prevRoll) UpdatePlacement();
        else Render();
        return anim;
    }

    private void Animate() => _mgr.StartAnimating(this);

    public void ToggleRollUp()
    {
        _peeking = false;
        Model.RolledUp = !Model.RolledUp;
        _rollTarget = Model.RolledUp ? 1 : 0;
        _mgr.ScheduleSave();
        Animate();
    }

    private void Peek(bool open)
    {
        if (!Model.RolledUp) return;
        _peeking = open;
        _rollTarget = open ? 0 : 1;
        Animate();
    }

    // ---- rendering ----------------------------------------------------------------------

    public void Render()
    {
        if (Hwnd == 0) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), alloc0 = GC.GetAllocatedBytesForCurrentThread();
        var r = _mgr.Renderer;
        if (_theme is not { } t || t.Base != r.Theme || t.Color != Model.Tint) _theme = t = (r.Theme, Model.Tint, r.Theme.WithTint(Model.Tint));
        var theme = t.Mixed;
        int m = Margin;
        int w = Body.W + 2 * m, h = (int)MathF.Ceiling(CurrentH) + 2 * m;
        _surface.EnsureSize(w, h);

        var rt = r.Target;
        rt.BindDC(_surface.Dc, new RawRect(0, 0, w, h));
        rt.BeginDraw();
        rt.Transform = Matrix3x2.Identity;
        rt.Clear(new Color4(0, 0, 0, 0));

        var body = new RawRectF(m, m, m + Body.W, m + CurrentH);
        float rad = Radius;

        float a = BackgroundOpacity;

        // Soft shadow: a few concentric strokes (cheap, no effects pipeline needed).
        for (int i = 1; i <= m; i++)
        {
            float fade = 1 - (i - 1) / (float)m;
            var c = theme.Shadow.WithAlpha(theme.Shadow.A * fade * fade * 0.5f * a);
            rt.DrawRoundedRectangle(Rounded(Inflate(body, i - 0.5f), rad + i), r.Brush(c), 1f);
        }

        // Acrylic: blurred wallpaper (screen-aligned) + tint + noise + hairline stroke, all scaled by
        // the fence's transparency. Even at 100 % a faint residue (alpha ≥ 2 %) remains so the
        // layered window keeps receiving clicks over its whole body.
        var bodyRR = Rounded(body, rad);
        var wall = r.WallpaperBrush(Body.X - m, Body.Y - m);
        if (wall is not null) { wall.Opacity = a; rt.FillRoundedRectangle(ref bodyRR, wall); }
        else rt.FillRoundedRectangle(ref bodyRR, r.Brush(theme.Tint.WithAlpha(a)));
        rt.FillRoundedRectangle(ref bodyRR, r.Brush(theme.Tint.WithAlpha(theme.TintOpacity * a)));
        var noise = r.NoiseBrush();
        noise.Opacity = a;
        rt.FillRoundedRectangle(ref bodyRR, noise);
        var focusStroke = _dropIndex >= 0 ? theme.Accent : theme.Stroke.WithAlpha(theme.Stroke.A * MathF.Max(a, 0.5f));
        rt.DrawRoundedRectangle(Rounded(Inflate(body, -0.5f), rad - 0.5f), r.Brush(focusStroke), _dropIndex >= 0 ? 2f : 1f);

        DrawTitle(rt, r, theme, body);
        if (CurrentH > TitleH + 1) DrawContent(rt, r, theme, body);

        long tDraw = System.Diagnostics.Stopwatch.GetTimestamp();
        var hr = rt.EndDraw();
        long tRaster = System.Diagnostics.Stopwatch.GetTimestamp();
        if (hr.Failure)
        {
            r.ResetDevice();
            _mgr.InvalidateAll();
            return;
        }
        _surface.Present(Hwnd);
        _mgr.Perf?.Record(t0, tDraw, tRaster, System.Diagnostics.Stopwatch.GetTimestamp(), alloc0);
        if (s_dumpDir is not null) _surface.Dump(Path.Combine(s_dumpDir, $"fence-{Model.Id:N}.bgra"));
    }

    private static readonly string? s_dumpDir = AppPaths.NonEmpty("OPENFENCES_DUMP");

    /// <summary>
    /// Background opacity from the fence's transparency. Hovering a very transparent fence reveals it
    /// a little so its edges can be found.
    /// </summary>
    private float BackgroundOpacity
    {
        get
        {
            float a = Math.Max(0.02f, 1f - FenceModel.ClampTransparency(Model.Transparency) / 100f);
            return _hoverInside || _dropIndex >= 0 || _drag is DragMode.Moving or DragMode.Resizing ? MathF.Max(a, 0.35f) : a;
        }
    }

    /// <summary>Over a mostly transparent fence, text uses the desktop's own style (white + shadow).</summary>
    private bool DesktopStyleText => BackgroundOpacity < 0.5f;

    private Color4 TextColor(Theme theme) => DesktopStyleText ? new Color4(1, 1, 1, 1) : theme.Text;

    private void DrawTextStyled(ID2D1RenderTarget rt, Renderer r, string text, Vortice.DirectWrite.IDWriteTextFormat fmt, Rect rect, Color4 color)
    {
        if (DesktopStyleText)
        {
            float o = MathF.Max(1f, S);
            rt.DrawText(text, fmt, new Rect(rect.X + o, rect.Y + o, rect.Width, rect.Height), r.Brush(new Color4(0, 0, 0, 0.7f)));
        }
        rt.DrawText(text, fmt, rect, r.Brush(color));
    }

    public void SetTransparency(int percent)
    {
        int v = FenceModel.ClampTransparency(percent);
        if (v == Model.Transparency) return;
        Model.Transparency = v;
        _mgr.ScheduleSave();
        Render();
    }

    private void DrawTitle(ID2D1RenderTarget rt, Renderer r, Theme theme, RawRectF body)
    {
        float s = S;
        bool showButtons = _hoverInside || _focused;
        float btn = 28 * s;
        float right = body.Right - 4 * s - (showButtons ? 2 * btn : 0);
        float left = body.Left + 12 * s;
        if (Model.IsPortal)
        {
            DrawTextStyled(rt, r, "\uE8B7" /*folder*/, r.Format(TextKind.Glyph, 12 * s), new Rect(left - 1 * s, body.Top, 15 * s, TitleH), TextColor(theme));
            left += 20 * s;
        }
        var titleRect = new Rect(left, body.Top, MathF.Max(0, right - left), TitleH);
        DrawTextStyled(rt, r, Model.Title, r.Format(TextKind.Title, 13 * s), titleRect, TextColor(theme));

        if (showButtons)
        {
            DrawGlyphButton(rt, r, theme, new RawRectF(body.Right - 4 * s - 2 * btn, body.Top + 2 * s, body.Right - 4 * s - btn, body.Top + TitleH - 2 * s),
                IsRolledUp ? "" : "", _hoverZone == Zone.RollButton);
            DrawGlyphButton(rt, r, theme, new RawRectF(body.Right - 4 * s - btn, body.Top + 2 * s, body.Right - 4 * s, body.Top + TitleH - 2 * s),
                "", _hoverZone == Zone.MenuButton);
        }

        if (CurrentH > TitleH + 1)
            rt.DrawLine(new Vector2(body.Left + 10 * s, body.Top + TitleH - 0.5f), new Vector2(body.Right - 10 * s, body.Top + TitleH - 0.5f),
                r.Brush(theme.Stroke), 1f);
    }

    private void DrawGlyphButton(ID2D1RenderTarget rt, Renderer r, Theme theme, RawRectF rc, string glyph, bool hover)
    {
        if (hover)
        {
            var rr = Rounded(rc, 4 * S);
            rt.FillRoundedRectangle(ref rr, r.Brush(theme.Hover));
        }
        rt.DrawText(glyph, r.Format(TextKind.Glyph, 11 * S), new Rect(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top), r.Brush(theme.TextSecondary));
    }

    private void DrawContent(ID2D1RenderTarget rt, Renderer r, Theme theme, RawRectF body)
    {
        float s = S;
        var clip = new RawRectF(body.Left + 1, body.Top + TitleH, body.Right - 1, body.Bottom - 1);
        rt.PushAxisAlignedClip(clip, AntialiasMode.PerPrimitive);

        var items = Items;
        var portal = Portal;
        var grid = Grid;
        float ox = body.Left + Pad, oy = body.Top + ContentTop + Pad * 0.5f - _scroll;
        int icon = IconPx, drawn = 0;

        if (items.Count == 0 && (Model.IsPortal || Model.Items.Count == 0 || _mgr.ItemsKnown))
        {
            float th = 18 * s, ty = clip.Top + MathF.Max(8 * s, (clip.Bottom - clip.Top - th) / 2);
            DrawTextStyled(rt, r, _dropIndex >= 0 ? L.T("Drop to add") : Model.IsPortal ? EmptyPortalText(portal) : L.T("Drag desktop icons here"),
                r.Format(TextKind.Label, 12 * s), new Rect(clip.Left, ty, clip.Right - clip.Left, th),
                DesktopStyleText ? new Color4(1, 1, 1, 0.85f) : theme.TextSecondary);
        }

        portal?.IconUse.NextFrame();
        for (int i = 0; i < items.Count; i++)
        {
            var cell = grid.Cell(i);
            float cx = ox + cell.X, cy = oy + cell.Y;
            if (cy + cell.H < clip.Top || cy > clip.Bottom) continue; // culled

            var item = items[i];
            drawn++;
            bool sel = _selected.Contains(item.ParsingName);
            if (sel || i == _hoverItem)
            {
                var hl = Rounded(new RawRectF(cx + 2 * s, cy + 2 * s, cx + cell.W - 2 * s, cy + cell.H - 2 * s), 4 * s);
                rt.FillRoundedRectangle(ref hl, r.Brush(sel ? (_focused ? theme.Selected : theme.Selected.WithAlpha(theme.Selected.A * 0.6f)) : theme.Hover));
                if (i == _focusItem && _focused)
                    rt.DrawRoundedRectangle(hl, r.Brush(theme.Accent.WithAlpha(0.8f)), 1f);
            }

            var bmp = _mgr.Icon(item, icon, portal);
            float ix = cx + (cell.W - icon) / 2f, iy = cy + 6 * s;
            if (bmp is not null)
            {
                var sz = bmp.PixelSize;
                float scale = MathF.Min(icon / (float)sz.Width, icon / (float)sz.Height);
                float dw = sz.Width * scale, dh = sz.Height * scale;
                var dst = new RawRectF(ix + (icon - dw) / 2, iy + (icon - dh), ix + (icon + dw) / 2, iy + icon);
                rt.DrawBitmap(bmp, dst, 1f, BitmapInterpolationMode.Linear, null);
            }

            var labelRect = new Rect(cx + 3 * s, iy + icon + 4 * s, cell.W - 6 * s, LabelPx * 2.7f);
            DrawTextStyled(rt, r, item.DisplayName, r.Format(TextKind.Label, LabelPx), labelRect, TextColor(theme));
        }

        LastDrawnItems = drawn;

        if (_dropIndex >= 0 && items.Count > 0 && !Model.IsPortal) // a portal is always sorted: no insertion point
        {
            var c = grid.Cell(Math.Min(_dropIndex, items.Count - 1));
            float x = ox + (_dropIndex >= items.Count ? c.Right : c.X), y = oy + c.Y;
            if (_dropIndex >= items.Count && _dropIndex % grid.Columns == 0)
            {
                var nc = grid.Cell(_dropIndex - 1);
                x = ox + nc.Right; y = oy + nc.Y;
            }
            rt.DrawLine(new Vector2(x, y + 6 * s), new Vector2(x, y + c.H - 6 * s), r.Brush(theme.Accent), 2.5f * s);
        }

        rt.PopAxisAlignedClip();

        // Overlay scrollbar (only while hovering and when needed).
        if (_hoverInside && MaxScroll > 0)
        {
            float trackH = clip.Bottom - clip.Top - 8 * s;
            float thumbH = MathF.Max(24 * s, trackH * ViewH / grid.ContentHeight);
            float thumbY = clip.Top + 4 * s + (trackH - thumbH) * (_scroll / MaxScroll);
            var sb = Rounded(new RawRectF(clip.Right - 5 * s, thumbY, clip.Right - 2 * s, thumbY + thumbH), 1.5f * s);
            rt.FillRoundedRectangle(ref sb, r.Brush(theme.TextSecondary.WithAlpha(0.45f)));
        }
    }

    private static string EmptyPortalText(FolderPortal? portal) => portal?.State switch
    {
        PortalState.Ready => L.T("This folder is empty"),
        PortalState.Unavailable => L.T("Folder not available"),
        PortalState.NotAllowed => L.T("This folder can't be shown"),
        _ => L.T("Loading…"),
    };

    private static RawRectF Inflate(RawRectF r, float d) => new(r.Left - d, r.Top - d, r.Right + d, r.Bottom + d);
    private static RoundedRectangle Rounded(RawRectF r, float rad) =>
        new(new System.Drawing.RectangleF(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top), rad, rad);

    // ---- hit testing -------------------------------------------------------------------

    /// <summary>Client point → body-relative point.</summary>
    private Vector2 BodyPoint(nint lParam)
    {
        var p = Native.PointFromLParam(lParam);
        return new Vector2(p.X - Margin, p.Y - Margin);
    }

    private (Zone zone, Edge edges, int item) Hit(Vector2 p)
    {
        float s = S, band = 5 * s;
        float h = CurrentH;
        if (p.X < 0 || p.Y < 0 || p.X >= Body.W || p.Y >= h) return (Zone.None, Edge.None, -1);

        var edges = Edge.None;
        if (p.X < band) edges |= Edge.Left;
        if (p.X >= Body.W - band) edges |= Edge.Right;
        if (!IsRolledUp)
        {
            if (p.Y < band * 0.6f) edges |= Edge.Top;
            if (p.Y >= h - band) edges |= Edge.Bottom;
        }
        if (edges != Edge.None) return (Zone.Edge, edges, -1);

        if (p.Y < TitleH)
        {
            float btn = 28 * s;
            if (_hoverInside || _focused)
            {
                if (p.X >= Body.W - 4 * s - btn) return (Zone.MenuButton, Edge.None, -1);
                if (p.X >= Body.W - 4 * s - 2 * btn) return (Zone.RollButton, Edge.None, -1);
            }
            return (Zone.Title, Edge.None, -1);
        }

        int idx = Grid.HitTest(p.X - Pad, p.Y - ContentTop - Pad * 0.5f + _scroll);
        return (Zone.Content, Edge.None, idx);
    }

    private static nint CursorFor(Zone z, Edge e) => Native.LoadCursorW(0, z switch
    {
        Zone.Edge when e is Edge.Left or Edge.Right => Native.IDC_SIZEWE,
        Zone.Edge when e is Edge.Top or Edge.Bottom => Native.IDC_SIZENS,
        Zone.Edge when e is (Edge.Left | Edge.Top) or (Edge.Right | Edge.Bottom) => Native.IDC_SIZENWSE,
        Zone.Edge => Native.IDC_SIZENESW,
        _ => Native.IDC_ARROW,
    });

    // ---- message handling ---------------------------------------------------------------

    protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
    {
        handled = true;
        switch (msg)
        {
            case Native.WM_MOUSEACTIVATE:
                return 3; // MA_NOACTIVATE: never pull Explorer's desktop window forward
            case Native.WM_SETCURSOR:
            {
                Native.GetCursorPos(out var sp);
                var (z, e, _) = Hit(new Vector2(sp.X - Body.X, sp.Y - Body.Y));
                Native.SetCursor(CursorFor(_drag == DragMode.Resizing ? Zone.Edge : z, _drag == DragMode.Resizing ? _resizeEdges : e));
                return 1;
            }
            case Native.WM_MOUSEMOVE: OnMouseMove(w, l); return 0;
            case Native.WM_LBUTTONDOWN: OnLeftDown(w, l); return 0;
            case Native.WM_LBUTTONUP: OnLeftUp(l); return 0;
            case Native.WM_LBUTTONDBLCLK: OnDoubleClick(l); return 0;
            case Native.WM_RBUTTONUP: OnRightUp(l); return 0;
            case Native.WM_MOUSEWHEEL:
                if (((int)w & Native.MK_CONTROL) != 0)
                    SetTransparency(Model.Transparency - Native.HiWord(w) / 120 * 5); // Ctrl+wheel: up = more opaque
                else
                    ScrollBy(-Native.HiWord(w) / 120f * CellH * 0.75f);
                return 0;
            case Native.WM_MOUSELEAVE:
                _hoverInside = false; _hoverItem = -1; _hoverZone = Zone.None;
                Native.KillTimer(Hwnd, TimerPeekOpen);
                if (_peeking && _drag == DragMode.None) Native.SetTimer(Hwnd, TimerPeekClose, 350, 0);
                Render();
                return 0;
            case Native.WM_TIMER:
                Native.KillTimer(Hwnd, (nuint)w);
                if ((nuint)w == TimerPeekOpen && _hoverInside) Peek(true);
                else if ((nuint)w == TimerPeekClose && !_hoverInside && _dropKind == DropKind.None) Peek(false);
                return 0;
            case Native.WM_CAPTURECHANGED:
                if (_drag is DragMode.Moving or DragMode.Resizing) EndDrag();
                _drag = DragMode.None;
                return 0;
            case Native.WM_SETFOCUS: _focused = true; Render(); return 0;
            case Native.WM_KILLFOCUS: _focused = false; Render(); return 0;
            case Native.WM_GETDLGCODE: return 0x0004 | 0x0001; // DLGC_WANTALLKEYS | DLGC_WANTARROWS
            case Native.WM_KEYDOWN: OnKeyDown((int)w); return 0;
            case Native.WM_CHAR: OnChar((char)w); return 0;
            case Native.WM_INITMENUPOPUP:
            case Native.WM_DRAWITEM:
            case Native.WM_MEASUREITEM:
            case Native.WM_MENUCHAR:
                return ShellMenuHost.Forward(msg, w, l, out handled);
        }
        handled = false;
        return 0;
    }

    protected override void OnWindowDestroyed() => _mgr.OnFenceWindowLost(this);

    private void TrackLeave()
    {
        if (_hoverInside) return;
        _hoverInside = true;
        var tme = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = Native.TME_LEAVE, hwndTrack = Hwnd };
        Native.TrackMouseEvent(ref tme);
        Native.KillTimer(Hwnd, TimerPeekClose);
        if (Model.RolledUp && !_peeking && _mgr.Document.HoverPeek) Native.SetTimer(Hwnd, TimerPeekOpen, 300, 0);
    }

    private void OnMouseMove(nint w, nint l)
    {
        TrackLeave();
        var p = BodyPoint(l);
        Native.GetCursorPos(out var sp);

        switch (_drag)
        {
            case DragMode.PendingTitle or DragMode.PendingItem when PastDragThreshold(sp):
                if (_drag == DragMode.PendingTitle) { _drag = DragMode.Moving; Native.SetCapture(Hwnd); }
                else { _drag = DragMode.None; StartItemDrag(); return; }
                break;
            case DragMode.Moving:
            {
                var moved = _dragStartBody.Offset(sp.X - _dragStartScreen.X, sp.Y - _dragStartScreen.Y);
                if (!Native.KeyDown(Native.VK_MENU)) moved = Snapper.SnapMove(moved with { H = (int)CurrentH }, _mgr.WorkAreas, _mgr.OtherRects(this), (int)(12 * S), (int)(8 * S)) with { H = Body.H };
                SetBody(moved, persist: false);
                return;
            }
            case DragMode.Resizing:
            {
                int dx = sp.X - _dragStartScreen.X, dy = sp.Y - _dragStartScreen.Y;
                var b = _dragStartBody;
                int l2 = b.X, t2 = b.Y, r2 = b.Right, b2 = b.Bottom;
                if ((_resizeEdges & Edge.Left) != 0) l2 += dx;
                if ((_resizeEdges & Edge.Right) != 0) r2 += dx;
                if ((_resizeEdges & Edge.Top) != 0) t2 += dy;
                if ((_resizeEdges & Edge.Bottom) != 0) b2 += dy;
                var nr = RectI.FromLTRB(l2, t2, r2, b2);
                if (!Native.KeyDown(Native.VK_MENU)) nr = Snapper.SnapResize(nr, _resizeEdges, _mgr.WorkAreas, _mgr.OtherRects(this), (int)(12 * S), (int)(8 * S));
                int minW = (int)(CellW + 2 * Pad), minH = (int)(TitleH + CellH * 0.6f);
                if (nr.W < minW) nr = (_resizeEdges & Edge.Left) != 0 ? nr with { X = nr.Right - minW, W = minW } : nr with { W = minW };
                if (nr.H < minH) nr = (_resizeEdges & Edge.Top) != 0 ? nr with { Y = nr.Bottom - minH, H = minH } : nr with { H = minH };
                SetBody(nr, persist: false);
                ClampScroll();
                return;
            }
        }

        var (zone, _, item) = Hit(p);
        if (zone != _hoverZone || item != _hoverItem)
        {
            _hoverZone = zone;
            _hoverItem = zone == Zone.Content ? item : -1;
            Render();
        }
    }

    private bool PastDragThreshold(POINT sp) =>
        Math.Abs(sp.X - _dragStartScreen.X) > Native.GetSystemMetrics(Native.SM_CXDRAG) ||
        Math.Abs(sp.Y - _dragStartScreen.Y) > Native.GetSystemMetrics(Native.SM_CYDRAG);

    private void OnLeftDown(nint w, nint l)
    {
        InlineEditor.Active?.Dispose();
        Native.SetFocus(Hwnd);
        var p = BodyPoint(l);
        Native.GetCursorPos(out _dragStartScreen);
        _dragStartBody = Body;
        var (zone, edges, item) = Hit(p);
        bool ctrl = ((int)w & Native.MK_CONTROL) != 0, shift = ((int)w & Native.MK_SHIFT) != 0;

        switch (zone)
        {
            case Zone.Edge:
                _drag = DragMode.Resizing; _resizeEdges = edges;
                Native.SetCapture(Hwnd);
                break;
            case Zone.Title:
                _drag = DragMode.PendingTitle;
                break;
            case Zone.Content when item >= 0:
                SelectByClick(item, ctrl, shift);
                _pressedItem = item;
                _drag = DragMode.PendingItem;
                break;
            case Zone.Content:
                if (!ctrl) _selected.Clear();
                _focusItem = -1;
                _drag = DragMode.PendingTitle; // dragging empty space moves the fence too
                break;
        }
        Render();
    }

    private void OnLeftUp(nint l)
    {
        var (zone, _, item) = Hit(BodyPoint(l));
        var was = _drag;
        _drag = DragMode.None;
        if (was is DragMode.Moving or DragMode.Resizing) { Native.ReleaseCapture(); EndDrag(); return; }

        if (zone == Zone.RollButton) ToggleRollUp();
        else if (zone == Zone.MenuButton) ShowFenceMenu();
        else if (was == DragMode.PendingItem && item >= 0 && item == _pressedItem && !Native.KeyDown(Native.VK_CONTROL) && !Native.KeyDown(Native.VK_SHIFT))
        {
            _selected.Clear();
            _selected.Add(Items[item].ParsingName);
            Render();
        }
    }

    private void EndDrag()
    {
        _mgr.CapturePlacement(this);
        _mgr.ScheduleSave();
    }

    private void OnDoubleClick(nint l)
    {
        var (zone, _, item) = Hit(BodyPoint(l));
        if (zone == Zone.Title) ToggleRollUp();
        else if (zone == Zone.Content && item >= 0) OpenSelection();
    }

    private void OnRightUp(nint l)
    {
        var (zone, _, item) = Hit(BodyPoint(l));
        Native.GetCursorPos(out var sp);
        if (zone == Zone.Content && item >= 0)
        {
            if (!_selected.Contains(Items[item].ParsingName)) { _selected.Clear(); _selected.Add(Items[item].ParsingName); _focusItem = item; }
            Render();
            ShowItemMenu(sp);
        }
        else ShowFenceMenu(sp);
    }

    private void SelectByClick(int item, bool ctrl, bool shift)
    {
        var items = Items;
        string name = items[item].ParsingName;
        _selectWhenShown = null;
        if (shift && _anchorItem >= 0)
        {
            if (!ctrl) _selected.Clear();
            int a = Math.Min(_anchorItem, item), b = Math.Max(_anchorItem, item);
            for (int i = a; i <= b && i < items.Count; i++) _selected.Add(items[i].ParsingName);
        }
        else if (ctrl)
        {
            if (!_selected.Remove(name)) _selected.Add(name);
            _anchorItem = item;
        }
        else
        {
            if (!_selected.Contains(name)) { _selected.Clear(); _selected.Add(name); }
            _anchorItem = item;
        }
        _focusItem = item;
    }

    /// <summary>A portal on a server that doesn't answer: any shell call about its items would freeze all fences.</summary>
    private bool Unreachable => Model.IsPortal && Portal is not { IsReachable: true };

    /// <summary>What a command applies to; nothing while <see cref="Unreachable"/>.</summary>
    private List<DesktopItem> SelectedItems() => Unreachable ? [] : Items.Where(i => _selected.Contains(i.ParsingName)).ToList();

    private void OnKeyDown(int vk)
    {
        bool ctrl = Native.KeyDown(Native.VK_CONTROL), shift = Native.KeyDown(Native.VK_SHIFT);
        var grid = Grid;
        switch (vk)
        {
            case Native.VK_LEFT: case Native.VK_RIGHT: case Native.VK_UP: case Native.VK_DOWN:
            {
                int dx = vk == Native.VK_LEFT ? -1 : vk == Native.VK_RIGHT ? 1 : 0;
                int dy = vk == Native.VK_UP ? -1 : vk == Native.VK_DOWN ? 1 : 0;
                int to = grid.Navigate(_focusItem, dx, dy);
                if (to >= 0) { SelectByClick(to, false, shift); EnsureVisible(to); Render(); }
                break;
            }
            case Native.VK_HOME: if (Items.Count > 0) { SelectByClick(0, false, shift); EnsureVisible(0); Render(); } break;
            case Native.VK_END: if (Items.Count > 0) { SelectByClick(Items.Count - 1, false, shift); EnsureVisible(Items.Count - 1); Render(); } break;
            case Native.VK_RETURN: OpenSelection(); break;
            case Native.VK_DELETE:
                if (_selected.Count == 0) break;
                ShellOps.InvokeVerb(SelectedItems().Select(i => i.Pidl).ToList(), "delete", Hwnd, shift);
                Portal?.Poke();
                break;
            case Native.VK_F2: BeginRenameItem(); break;
            case Native.VK_F5: _mgr.RefreshAllIcons(); break;
            case Native.VK_ESCAPE: _selected.Clear(); Render(); break;
            case Native.VK_A when ctrl:
                foreach (var i in Items) _selected.Add(i.ParsingName);
                Render();
                break;
            case 0x43 when ctrl: InvokeOnSelection("copy"); break; // Ctrl+C
            case 0x58 when ctrl: InvokeOnSelection("cut"); break;  // Ctrl+X
            case Native.VK_APPS:
                if (_focusItem >= 0)
                {
                    var c = Grid.Cell(_focusItem);
                    ShowItemMenu(new POINT(Body.X + (int)(Pad + c.X + c.W / 2), Body.Y + (int)(ContentTop + c.Y + c.H / 2 - _scroll)));
                }
                break;
        }
    }

    /// <summary>Typing selects the next item whose name starts with what was typed, like in Explorer.</summary>
    private void OnChar(char c)
    {
        if (Native.KeyDown(Native.VK_CONTROL) || Native.KeyDown(Native.VK_MENU)) return;
        int to = _typeAhead.Next(c, Environment.TickCount64, Items.Select(i => i.DisplayName).ToList(), _focusItem);
        if (to < 0) return;
        _selected.Clear();
        SelectByClick(to, ctrl: false, shift: false);
        EnsureVisible(to);
        Render();
    }

    private void InvokeOnSelection(string verb)
    {
        if (_selected.Count > 0) ShellOps.InvokeVerb(SelectedItems().Select(i => i.Pidl).ToList(), verb, Hwnd);
    }

    private void OpenSelection()
    {
        foreach (var i in SelectedItems()) ShellOps.Open(i.Pidl, Hwnd);
    }

    private void ScrollBy(float dy)
    {
        _scrollTarget = Math.Clamp(_scrollTarget + dy, 0, MaxScroll);
        Animate();
    }

    private void ClampScroll()
    {
        _scrollTarget = Math.Clamp(_scrollTarget, 0, MaxScroll);
        _scroll = Math.Clamp(_scroll, 0, MaxScroll);
    }

    private void EnsureVisible(int index)
    {
        var c = Grid.Cell(index);
        if (c.Y < _scrollTarget) _scrollTarget = c.Y;
        else if (c.Bottom > _scrollTarget + ViewH) _scrollTarget = c.Bottom - ViewH;
        ClampScroll();
        Animate();
    }

    /// <summary>Called by the manager when item membership changed.</summary>
    public void OnItemsChanged()
    {
        var items = Items;
        _selected.IntersectWith(items.Select(i => i.ParsingName).ToHashSet(StringComparer.OrdinalIgnoreCase));
        if (!ReferenceEquals(items, _shown))
        {
            int IndexOf(string name)
            {
                for (int i = 0; i < items.Count; i++)
                    if (items[i].ParsingName.Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
                return -1;
            }
            // A portal re-sorts itself at any time: keep pointing at the same items, or F2 would rename another file.
            int Follow(int old) => old >= 0 && old < _shown.Count ? IndexOf(_shown[old].ParsingName) : -1;
            int focus = Follow(_focusItem);
            _focusItem = focus >= 0 ? focus : Math.Min(_focusItem, items.Count - 1);
            _anchorItem = Follow(_anchorItem);
            _pressedItem = Follow(_pressedItem);
            if (_hoverItem >= items.Count) _hoverItem = -1;
            _shown = items;
            if (_selectWhenShown is { } name && IndexOf(name) is >= 0 and var at) SelectByClick(at, ctrl: false, shift: false);
        }
        ClampScroll();
        Render();
    }

    // ---- menus ---------------------------------------------------------------------------

    private void ShowItemMenu(POINT screen)
    {
        var sel = SelectedItems();
        if (sel.Count == 0) return;
        _hoverInside = true;
        var cmd = ShellMenuHost.Show(Hwnd, sel.Select(i => i.Pidl).ToList(), screen,
            extra: Model.IsPortal ? [] : [(9001, L.T("Remove from fence"))], out string? verb);
        if (cmd == 9001) _mgr.ReleaseToDesktop(sel.Select(i => i.ParsingName).ToList(), null, this);
        else if (verb == "rename") BeginRenameItem();
        else if (cmd != 0) Portal?.Poke();
    }

    private void ShowFenceMenu(POINT? at = null)
    {
        POINT pt;
        if (at is { } a) pt = a;
        else pt = new POINT(Body.Right - (int)(8 * S), Body.Y + (int)TitleH);
        nint m = Native.CreatePopupMenu();
        nint sizes = Native.CreatePopupMenu();
        int cur = Model.IconSize;
        Native.AppendMenuW(sizes, cur == 0 ? Native.MF_CHECKED : 0, 120, L.T("Match desktop"));
        Native.AppendMenuW(sizes, cur == 32 ? Native.MF_CHECKED : 0, 121, L.T("Small"));
        Native.AppendMenuW(sizes, cur == 48 ? Native.MF_CHECKED : 0, 122, L.T("Medium"));
        Native.AppendMenuW(sizes, cur == 64 ? Native.MF_CHECKED : 0, 123, L.T("Large"));
        Native.AppendMenuW(sizes, cur == 96 ? Native.MF_CHECKED : 0, 124, L.T("Extra large"));

        nint transp = Native.CreatePopupMenu();
        int[] levels = [0, 20, 40, 60, 80, 100];
        int nearest = levels.MinBy(v => Math.Abs(v - Model.Transparency));
        for (int i = 0; i < levels.Length; i++)
            Native.AppendMenuW(transp, levels[i] == nearest ? Native.MF_CHECKED : 0, (nuint)(130 + i),
                levels[i] switch { 0 => L.T("Solid"), 100 => L.T("Fully transparent"), _ => $"{levels[i]} %" });
        Native.AppendMenuW(transp, Native.MF_SEPARATOR, 0, null);
        Native.AppendMenuW(transp, 0, 139, L.T("Apply to all fences"));
        Native.AppendMenuW(transp, Native.MF_GRAYED, 0, L.T("Ctrl + mouse wheel to fine-tune ({0} %)", Model.Transparency));

        nint colors = Native.CreatePopupMenu();
        string?[] palette = [null, .. Theme.FenceColors];
        string[] colorNames =
        [
            L.T("Default"), L.T("Blue"), L.T("Teal"), L.T("Green"), L.T("Yellow"),
            L.T("Orange"), L.T("Red"), L.T("Pink"), L.T("Purple"),
        ];
        for (int i = 0; i < palette.Length; i++)
            Native.AppendMenuW(colors, string.Equals(palette[i], Model.Tint, StringComparison.OrdinalIgnoreCase) ? Native.MF_CHECKED : 0,
                (nuint)(150 + i), colorNames[i]);

        // A normal fence is sorted once; a portal stays sorted.
        nint sort = Native.CreatePopupMenu();
        uint Sorted(SortMode mode) => Model.IsPortal && Model.Sort == mode ? Native.MF_CHECKED : 0;
        Native.AppendMenuW(sort, Sorted(SortMode.Name), 140, L.T("Name"));
        Native.AppendMenuW(sort, Sorted(SortMode.Type), 141, L.T("Type"));
        Native.AppendMenuW(sort, Sorted(SortMode.Modified), 142, L.T("Date modified"));

        var portal = Portal;
        if (Model.IsPortal)
        {
            Native.AppendMenuW(m, Unreachable ? Native.MF_GRAYED : 0, 107, L.T("Open folder"));
            Native.AppendMenuW(m, 0, 108, L.T("Change folder…"));
            if (portal?.TotalCount > FolderPortal.MaxItems)
                Native.AppendMenuW(m, Native.MF_GRAYED, 0, L.T("Showing the first {0} of {1} items", portal.Items.Count, portal.TotalCount));
            Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
        }
        Native.AppendMenuW(m, 0, 101, L.T("Rename fence"));
        Native.AppendMenuW(m, 0, 102, IsRolledUp ? L.T("Expand") : L.T("Roll up"));
        Native.AppendMenuW(m, Native.MF_POPUP, (nuint)transp, L.T("Transparency"));
        Native.AppendMenuW(m, Native.MF_POPUP, (nuint)colors, L.T("Color"));
        Native.AppendMenuW(m, Native.MF_POPUP, (nuint)sizes, L.T("Icon size"));
        Native.AppendMenuW(m, Native.MF_POPUP, (nuint)sort, L.T("Sort by"));
        if (!Model.IsPortal)
            Native.AppendMenuW(m, Native.MF_POPUP | (Model.Rule.IsActive ? Native.MF_CHECKED : 0), (nuint)CollectMenu(), L.T("Collect new desktop items"));
        Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
        Native.AppendMenuW(m, 0, 104, L.T("New fence"));
        Native.AppendMenuW(m, 0, 106, L.T("New folder portal…"));
        Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
        Native.AppendMenuW(m, 0, 105, Model.IsPortal ? L.T("Remove fence (the folder and its files stay as they are)") : L.T("Remove fence (icons return to the desktop)"));

        int cmd = Native.TrackPopupMenuEx(m, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON, pt.X, pt.Y, Hwnd, 0);
        Native.DestroyMenu(m);
        switch (cmd)
        {
            case 101: BeginRenameFence(); break;
            case 102: ToggleRollUp(); break;
            case 104: _mgr.CreateFenceNear(this); break;
            case 105: _mgr.RemoveFence(this); break;
            case 106: _mgr.CreatePortalInteractive(this); break;
            case 107 when portal?.FolderPidl is { } folder: ShellOps.Open(folder, Hwnd); break;
            case 108: _mgr.ChangePortalFolder(this); break;
            case >= 140 and <= 142: _mgr.SortBy(this, (SortMode)(cmd - 140)); break;
            case >= 150 and <= 158:
                Model.Tint = palette[cmd - 150];
                _mgr.ScheduleSave();
                Render();
                break;
            case >= 160 and <= 167:
                Model.Collect ^= CollectKinds[cmd - 160];
                _mgr.ScheduleSave();
                break;
            case 170: BeginEditCollectPattern(); break;
            case 171: _mgr.CollectNow(this); break;
            case >= 130 and <= 135:
                SetTransparency(levels[cmd - 130]);
                break;
            case 139:
                _mgr.ApplyTransparencyToAll(Model.Transparency);
                break;
            case >= 120 and <= 124:
                Model.IconSize = cmd switch { 121 => 32, 122 => 48, 123 => 64, 124 => 96, _ => 0 };
                _mgr.ScheduleSave();
                ClampScroll();
                Render();
                break;
        }
    }

    private static readonly ItemKinds[] CollectKinds =
        [ItemKinds.Apps, ItemKinds.Folders, ItemKinds.Documents, ItemKinds.Pictures, ItemKinds.Videos, ItemKinds.Music, ItemKinds.Archives, ItemKinds.Other];

    private nint CollectMenu()
    {
        nint m = Native.CreatePopupMenu();
        string[] names =
        [
            L.T("Apps and shortcuts"), L.T("Folders"), L.T("Documents"), L.T("Pictures"),
            L.T("Videos"), L.T("Music"), L.T("Archives"), L.T("Other files"),
        ];
        for (int i = 0; i < names.Length; i++)
            Native.AppendMenuW(m, (Model.Collect & CollectKinds[i]) != 0 ? Native.MF_CHECKED : 0, (nuint)(160 + i), names[i]);
        Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
        Native.AppendMenuW(m, Model.CollectPattern is null ? 0 : Native.MF_CHECKED, 170,
            Model.CollectPattern is { } p ? L.T("Name pattern: {0}", p.Replace("&", "&&")) : L.T("Name pattern…"));
        Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
        Native.AppendMenuW(m, Model.Rule.IsActive ? 0 : Native.MF_GRAYED, 171, L.T("Collect matching items now"));
        return m;
    }

    private void BeginEditCollectPattern() => EditInTitle(Model.CollectPattern ?? "", text =>
    {
        if (text is null) return; // Escape
        Model.CollectPattern = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        _mgr.ScheduleSave();
    }, cue: L.T("Names to collect, e.g. *.pdf; invoice"));

    public void BeginRenameFence() => EditInTitle(Model.Title, text =>
    {
        if (!string.IsNullOrWhiteSpace(text)) { Model.Title = text.Trim(); _mgr.ScheduleSave(); }
        Render();
    });

    private void EditInTitle(string text, Action<string?> done, string? cue = null)
    {
        var pos = _mgr.ToParent(new POINT(Body.X + (int)(8 * S), Body.Y + (int)(4 * S)));
        InlineEditor.Begin(_mgr.Desktop.DefView, pos, Body.W - (int)(16 * S), (int)(TitleH - 8 * S), 13 * S, text, done, cue);
    }

    private void BeginRenameItem()
    {
        if (_focusItem < 0 || _focusItem >= Items.Count || Unreachable) return;
        var item = Items[_focusItem];
        var c = Grid.Cell(_focusItem);
        int x = Body.X + (int)(Pad + c.X), y = Body.Y + (int)(ContentTop + Pad * 0.5f + c.Y - _scroll + IconPx + 8 * S);
        var pos = _mgr.ToParent(new POINT(x, y));
        InlineEditor.Begin(_mgr.Desktop.DefView, pos, (int)c.W, (int)(LabelPx * 1.9f), LabelPx, item.DisplayName, text =>
        {
            if (string.IsNullOrWhiteSpace(text) || text == item.DisplayName) return;
            string? now = _mgr.RenameItem(item, text, Hwnd);
            if (Portal is not { } portal) return;
            _selectWhenShown = now;
            portal.Poke();
        });
    }

    // ---- drag & drop -------------------------------------------------------------------

    private void StartItemDrag()
    {
        var sel = SelectedItems();
        if (sel.Count == 0) return;
        nint data = ShellOps.GetDataObject(sel.Select(i => i.Pidl).ToList(), Hwnd);
        if (data == 0) return;
        if (Model.IsPortal) { DragFromPortal(data); return; }
        var names = sel.Select(i => i.ParsingName).ToList();
        var source = new FenceDropSource(effect => _mgr.IsCursorOverBareDesktop(data, effect));
        nint src = source.AsPointer();
        int hr;
        try
        {
            _mgr.InternalDrag = names;
            _mgr.InternalDropHandled = false;
            hr = Native.SHDoDragDrop(Hwnd, data, src, DropEffect.Copy | DropEffect.Move | DropEffect.Link, out _);
        }
        finally
        {
            _mgr.InternalDrag = null;
            System.Runtime.InteropServices.Marshal.Release(src);
            System.Runtime.InteropServices.Marshal.Release(data);
        }
        if (source.ReleasedOnDesktop)
        {
            Native.GetCursorPos(out var at);
            _mgr.ReleaseToDesktop(names, at, this);
        }
        else if (hr == Native.DRAGDROP_S_DROP && !_mgr.InternalDropHandled)
        {
            _mgr.OnExternalDragOut(names);
        }
    }

    /// <summary>
    /// A plain shell drag, as from a folder window: Explorer moves or copies the files wherever they are
    /// dropped, the desktop included. The returned effect is ignored: this side never deletes anything.
    /// </summary>
    private void DragFromPortal(nint data)
    {
        // A sandbox must not put files on the real desktop, so there (only) the release is cancelled.
        nint src = AppPaths.Sandbox ? new FenceDropSource(effect => _mgr.IsCursorOverBareDesktop(data, effect)).AsPointer() : 0;
        try { Native.SHDoDragDrop(Hwnd, data, src, DropEffect.Copy | DropEffect.Move | DropEffect.Link, out _); }
        finally
        {
            if (src != 0) System.Runtime.InteropServices.Marshal.Release(src);
            System.Runtime.InteropServices.Marshal.Release(data);
        }
        Portal?.Poke();
    }

    private int DropIndexAt(POINT screen)
    {
        float x = screen.X - Body.X - Pad, y = screen.Y - Body.Y - ContentTop - Pad * 0.5f + _scroll;
        return Grid.InsertionIndex(x, y);
    }

    uint IDropHandler.DragEnter(nint dataObject, uint keyState, POINT pt, uint allowed)
    {
        _dropNames = ShellOps.NamesFromDataObject(dataObject);
        if (Model.IsPortal) return PortalDragEnter(dataObject, keyState, pt, allowed);
        _dropKind = _mgr.InternalDrag is not null ? DropKind.Internal
            : _dropNames.Count > 0 && _dropNames.All(_mgr.IsDesktopItem) ? DropKind.Desktop
            : DropKind.External;
        if (Model.RolledUp) Peek(true);
        _dropIndex = DropIndexAt(pt);
        Render();
        return _dropKind == DropKind.External ? _mgr.ExternalDragEnter(dataObject, keyState, pt, allowed) : DropEffects.ForAdoption(allowed);
    }

    private uint PortalDragEnter(nint dataObject, uint keyState, POINT pt, uint allowed)
    {
        _dropKind = DropKind.Portal;
        if (Model.RolledUp) Peek(true);
        if (Portal is not { IsReachable: true } portal) return DropEffect.None; // don't make the shell look for a missing folder
        _portalDrop = new DesktopDropForwarder(0) { TargetDir = portal.Folder, TargetPidl = portal.FolderPidl };
        return ShowPortalDrop(keyState, _portalDrop.DragEnter(dataObject, keyState, pt, allowed));
    }

    private uint ShowPortalDrop(uint keyState, uint effect)
    {
        if (IsOwnDrop(keyState)) effect = DropEffect.None;
        int highlight = effect != DropEffect.None ? 0 : -1;
        if (highlight != _dropIndex) { _dropIndex = highlight; Render(); }
        return effect;
    }

    /// <summary>Items dropped onto the folder they are in already: only Ctrl (make copies) means something.</summary>
    private bool IsOwnDrop(uint keyState) =>
        (keyState & Native.MK_CONTROL) == 0 && Portal is { } portal && _dropNames.Count > 0 && _dropNames.All(portal.Contains);

    uint IDropHandler.DragOver(uint keyState, POINT pt, uint allowed)
    {
        if (_dropKind == DropKind.Portal) return ShowPortalDrop(keyState, _portalDrop?.DragOver(keyState, pt, allowed) ?? DropEffect.None);
        int idx = DropIndexAt(pt);
        if (idx != _dropIndex) { _dropIndex = idx; Render(); }
        return _dropKind == DropKind.External ? _mgr.ExternalDragOver(keyState, pt, allowed) : DropEffects.ForAdoption(allowed);
    }

    void IDropHandler.DragLeave()
    {
        if (_dropKind == DropKind.External) _mgr.ExternalDragLeave();
        _portalDrop?.DragLeave();
        _portalDrop = null;
        _dropIndex = -1; _dropKind = DropKind.None;
        if (_peeking) Native.SetTimer(Hwnd, TimerPeekClose, 350, 0);
        Render();
    }

    uint IDropHandler.Drop(nint dataObject, uint keyState, POINT pt, uint allowed)
    {
        int index = _dropIndex < 0 ? Items.Count : _dropIndex;
        var kind = _dropKind;
        _dropIndex = -1; _dropKind = DropKind.None;
        uint result = DropEffect.None;
        switch (kind)
        {
            case DropKind.Internal:
                // SAFETY: report DROPEFFECT_NONE. Returning MOVE to Explorer as the drag source would
                // let it perform an "unoptimized move" cleanup and delete the originals.
                _mgr.InternalDropHandled = true;
                _mgr.Adopt(_dropNames, this, index);
                break;
            case DropKind.Desktop:
                _mgr.AdoptFromDesktop(_dropNames, this, index);
                break;
            case DropKind.External:
                result = _mgr.ExternalDrop(dataObject, keyState, pt, allowed, this, index);
                break;
            case DropKind.Portal when _portalDrop is { } target:
                // The shell does the whole job, also for items from another fence: InternalDropHandled stays
                // false, so that fence then notices by itself which of its files are gone.
                _portalDrop = null;
                if (IsOwnDrop(keyState)) target.DragLeave();
                else result = target.Drop(dataObject, keyState, pt, allowed);
                Portal?.Poke();
                break;
        }
        Render();
        return result;
    }
}
