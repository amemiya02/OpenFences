using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;

namespace OpenFences.Fences;

/// <summary>
/// One fence: a per-pixel-alpha layered child window of Explorer's desktop view. Here is what the mouse and
/// the keyboard do; menus and drag and drop have their own files. It is painted only when something changes;
/// animations run on the manager's frame timer and stop as soon as they settle.
/// </summary>
internal sealed unsafe partial class FenceWindow : Win32Window
{
    /// <summary>What the pressed mouse button does. Title and Item: nothing yet, until the mouse has moved a bit.</summary>
    private enum Dragging { None, Title, Item, Moving, Resizing, Band, Thumb }

    private const nuint TimerPeekOpen = 10, TimerPeekClose = 11;
    private const int PeekOpenMs = 300, PeekCloseMs = 350;
    /// <summary>More than this many items are only opened after a question.</summary>
    private const int ManyItems = 15;

    private readonly FenceManager _mgr;
    private readonly FenceView _view = new();
    private float _scroll, _scrollTarget;
    private float _roll, _rollTarget; // 0 = open, 1 = rolled up
    private bool _peeking, _menuOpen;

    private Dragging _drag;
    private POINT _dragFrom;
    private RectI _dragBody;
    private Edge _dragEdges;
    private int _dragScroll, _pressedItem = -1;
    /// <summary>Of the selection rectangle: the corner under the mouse.</summary>
    private POINT _bandTo;

    private readonly TypeAhead _typeAhead = new();
    private WheelSteps _transparencyWheel;
    private string? _selectWhenShown;
    private (Theme Base, string? Color, Theme Mixed)? _theme;

    public FenceModel Model { get; }
    /// <summary>In screen pixels, without the shadow, as if it were open.</summary>
    public RectI Body { get; private set; }
    /// <summary>Of the monitor it is on.</summary>
    public uint Dpi { get; private set; }
    public FenceMetrics Metrics => _view.Metrics;
    public RectI VisibleRect => Body with { H = ShownHeight };

    private int ShownHeight => Metrics.Title + (int)MathF.Round((Body.H - Metrics.Title) * (1 - _roll));
    private bool IsRolledUp => _rollTarget >= 1;
    private FolderPortal? Portal => _mgr.Portals.Of(Model);
    private Selection Selection => _view.Selection;
    private IReadOnlyList<DesktopItem> Items => _view.Items;

    public FenceWindow(FenceManager mgr, FenceModel model, RectI body, uint dpi)
    {
        (_mgr, Model, Body, Dpi) = (mgr, model, body, dpi);
        _roll = _rollTarget = model.RolledUp ? 1 : 0;
        TakeItems();
        Measure();
        CreateWindow();
    }

    // ---- window -----------------------------------------------------------------------------

    private void CreateWindow()
    {
        var parent = _mgr.Explorer.DefView;
        uint style = parent != 0 ? Native.WS_CHILD | Native.WS_CLIPSIBLINGS : Native.WS_POPUP;
        // NOPARENTNOTIFY: creating/destroying a child must never SendMessage into Explorer
        // (a hung Explorer would otherwise hang us, including during shutdown).
        uint ex = Native.WS_EX_LAYERED | 0x4 /*WS_EX_NOPARENTNOTIFY*/ | (parent != 0 ? 0 : Native.WS_EX_TOOLWINDOW);
        var pos = _mgr.ToParent(new POINT(Body.X - Metrics.Shadow, Body.Y - Metrics.Shadow));
        Create(ex, style, pos.X, pos.Y, Body.W + 2 * Metrics.Shadow, ShownHeight + 2 * Metrics.Shadow, parent, "OpenFences fence");
        DropTarget.Register(Hwnd, this, _mgr.DropHelper);
        Render();
        Raise(Native.SWP_SHOWWINDOW);
    }

    /// <summary>In front of the other fences: it is being opened or moved over them.</summary>
    private void Raise(uint more = 0) =>
        Native.SetWindowPos(Hwnd, Native.HWND_TOP, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | more);

    /// <summary>Recreates the HWND (Explorer restarted, so our parent vanished).</summary>
    public void Reattach()
    {
        if (Hwnd != 0) { Native.RevokeDragDrop(Hwnd); Native.DestroyWindow(Hwnd); }
        CreateWindow();
    }

    protected override void OnWindowDestroyed() => _mgr.OnFenceWindowLost(this);

    public override void Dispose()
    {
        if (Hwnd != 0) Native.RevokeDragDrop(Hwnd);
        base.Dispose();
    }

    public void SetPlace(RectI body, uint dpi)
    {
        (Body, Dpi) = (body, dpi);
        Measure();
        MoveWindow();
    }

    /// <summary>To where <see cref="Body"/> is, as high as it is shown.</summary>
    private void MoveWindow()
    {
        if (Hwnd == 0) return;
        var pos = _mgr.ToParent(new POINT(Body.X - Metrics.Shadow, Body.Y - Metrics.Shadow));
        Native.SetWindowPos(Hwnd, 0, pos.X, pos.Y, Body.W + 2 * Metrics.Shadow, ShownHeight + 2 * Metrics.Shadow,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOREDRAW);
        Render();
    }

    // ---- content ----------------------------------------------------------------------------

    private void Measure()
    {
        int icon = Model.IconSize > 0 ? Model.IconSize : _mgr.DesktopIconSize;
        _view.Metrics = new FenceMetrics(Dpi, (int)MathF.Round(icon * Dpi / 96f), Body.W, Body.H, Items.Count);
        _scrollTarget = Math.Clamp(_scrollTarget, 0, Metrics.MaxScroll);
        _scroll = Math.Clamp(_scroll, 0, Metrics.MaxScroll);
    }

    private void TakeItems()
    {
        var items = _mgr.ItemsOf(Model);
        if (ReferenceEquals(items, Items)) return;
        string? pressed = _pressedItem >= 0 && _pressedItem < Items.Count ? Items[_pressedItem].ParsingName : null;
        var names = items.Select(i => i.ParsingName).ToList();
        _view.Items = items;
        Selection.Show(names);
        _pressedItem = pressed is null ? -1 : Selection.IndexOf(names, pressed);
        if (_view.Hover.Item >= items.Count) _view.Hover = default;
        if (_selectWhenShown is { } name && Selection.IndexOf(names, name) is >= 0 and var at) { Selection.Only(at); _selectWhenShown = null; }
    }

    /// <summary>It may have other items now, or in another order.</summary>
    public void OnItemsChanged()
    {
        TakeItems();
        Measure(); // Explorer's icon size counts too
        Render();
    }

    /// <summary>Its transparency, colour or icon size changed.</summary>
    public void OnLookChanged()
    {
        Measure();
        Render();
    }

    /// <summary>What stands where no items are.</summary>
    private FenceMessage? Message()
    {
        if (Items.Count > 0) return null;
        const string folder = "\uE8B7", plus = "\uE710", collect = "\uE8F1", missing = "\uE783";
        if (!Model.IsPortal)
            return _view.DropTarget ? new FenceMessage(plus, L.T("Drop to add"))
                : Model.Items.Count > 0 && !_mgr.ItemsKnown ? null
                : Model.Rule.IsActive ? new FenceMessage(collect, L.T("New desktop items that match are collected here"))
                : new FenceMessage(plus, L.T("Drag desktop icons here"));
        return Portal?.State switch
        {
            PortalState.Ready => new FenceMessage(folder, _view.DropTarget ? L.T("Drop to add") : L.T("This folder is empty")),
            PortalState.Unavailable => new FenceMessage(missing, L.T("Folder not available"), Model.FolderPath, L.T("Change folder…")),
            PortalState.NotAllowed => new FenceMessage(missing, L.T("This folder can't be shown"), Model.FolderPath, L.T("Change folder…")),
            _ => new FenceMessage(folder, L.T("Loading…")),
        };
    }

    public void Render()
    {
        if (Hwnd == 0) return;
        var theme = _mgr.Renderer.Theme;
        if (_theme is not { } t || t.Base != theme || t.Color != Model.Tint) _theme = t = (theme, Model.Tint, theme.WithTint(Model.Tint));
        float resting = 1 - FenceModel.ClampTransparency(Model.Transparency) / 100f;
        // A very transparent fence shows itself a little under the mouse, so that its edges can be found.
        bool reveal = _view.Hovered || _view.DropTarget || _drag is Dragging.Moving or Dragging.Resizing;
        (_view.Body, _view.ShownHeight, _view.Scroll) = (Body, ShownHeight, (int)MathF.Round(_scroll));
        (_view.Title, _view.IsPortal, _view.RolledUp) = (Model.Title, Model.IsPortal, Model.RolledUp);
        (_view.Theme, _view.Opacity, _view.RestingOpacity) = (t.Mixed, reveal ? MathF.Max(resting, 0.35f) : resting, resting);
        _view.Message = Message();
        _mgr.Paint(_view, this);
    }

    // ---- animation ----------------------------------------------------------------------------

    /// <summary>Advances animations; returns true while still animating.</summary>
    public bool Tick(float seconds)
    {
        float k = 1 - MathF.Exp(-seconds * 18f), rolled = _roll;
        static float Approach(float from, float to, float k, float near) => MathF.Abs(to - from) > near ? from + (to - from) * k : to;
        if (_drag == Dragging.Band) _scrollTarget = Math.Clamp(_scrollTarget + BandBeyond * seconds * 10, 0, Metrics.MaxScroll);
        _scroll = Approach(_scroll, _scrollTarget, k, 0.5f);
        _roll = Approach(_roll, _rollTarget, k, 0.002f);
        if (_drag == Dragging.Band) SelectInBand();
        if (_roll != rolled) MoveWindow(); else Render();
        bool goesOn = _drag == Dragging.Band && (BandBeyond < 0 ? _scroll > 0 : BandBeyond > 0 && _scroll < Metrics.MaxScroll);
        return goesOn || _scroll != _scrollTarget || _roll != _rollTarget;
    }

    private void ToggleRollUp()
    {
        _peeking = false;
        Model.RolledUp = !Model.RolledUp;
        if (!Model.RolledUp) Raise();
        _rollTarget = Model.RolledUp ? 1 : 0;
        _mgr.ScheduleSave();
        _mgr.Animate(this);
    }

    /// <summary>Opens a rolled-up fence while the mouse is there.</summary>
    private void Peek(bool open)
    {
        if (!Model.RolledUp) return;
        _peeking = open;
        if (open) Raise();
        _rollTarget = open ? 0 : 1;
        _mgr.Animate(this);
    }

    private void ClosePeekSoon()
    {
        if (_peeking) Native.SetTimer(Hwnd, TimerPeekClose, PeekCloseMs, 0);
    }

    private void ScrollBy(float pixels)
    {
        if (IsRolledUp) return;
        _scrollTarget = Math.Clamp(_scrollTarget + pixels, 0, Metrics.MaxScroll);
        _mgr.Animate(this);
    }

    private void SetTransparency(int percent)
    {
        if (FenceModel.ClampTransparency(percent) is var v && v == Model.Transparency) return;
        Model.Transparency = v;
        _mgr.ScheduleSave();
        Render();
    }

    // ---- messages -----------------------------------------------------------------------------

    protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
    {
        handled = true;
        switch (msg)
        {
            case Native.WM_MOUSEACTIVATE: return 3; // MA_NOACTIVATE: never pull Explorer's desktop window forward
            case Native.WM_SETCURSOR:
                Native.GetCursorPos(out var at);
                Native.SetCursor(CursorFor(_drag == Dragging.Resizing ? _dragEdges : HitScreen(at).Edges));
                return 1;
            case Native.WM_MOUSEMOVE: OnMouseMove((int)w, l); return 0;
            case Native.WM_LBUTTONDOWN: OnLeftDown((int)w, l); return 0;
            case Native.WM_LBUTTONUP: OnLeftUp(l); return 0;
            case Native.WM_LBUTTONDBLCLK: OnDoubleClick(l); return 0;
            case Native.WM_RBUTTONUP: OnRightUp(l); return 0;
            case Native.WM_MOUSEWHEEL:
                if (((int)w & Native.MK_CONTROL) != 0) SetTransparency(Model.Transparency - _transparencyWheel.Add(Native.HiWord(w)) * 5); // up = more opaque
                else ScrollBy(-Native.HiWord(w) / 120f * Metrics.Grid.CellH * 0.75f);
                return 0;
            case Native.WM_MOUSELEAVE:
                (_view.Hovered, _view.Hover) = (false, default);
                Native.KillTimer(Hwnd, TimerPeekOpen);
                ClosePeekSoon();
                Render();
                return 0;
            case Native.WM_TIMER:
                Native.KillTimer(Hwnd, (nuint)w);
                if ((nuint)w == TimerPeekOpen && _view.Hovered) Peek(true);
                else if ((nuint)w != TimerPeekClose || _view.Hovered || !_peeking) return 0;
                else if (_view.DropTarget || _menuOpen || _drag != Dragging.None || InlineEditor.Active is not null) ClosePeekSoon(); // still in use
                else Peek(false);
                return 0;
            case Native.WM_CAPTURECHANGED: EndDrag(); return 0;
            case Native.WM_SETFOCUS: _view.Focused = true; Render(); return 0;
            case Native.WM_KILLFOCUS: _view.Focused = _view.ShowFocus = false; Render(); return 0;
            case Native.WM_GETDLGCODE: return 0x0004 | 0x0001; // DLGC_WANTALLKEYS | DLGC_WANTARROWS
            case Native.WM_KEYDOWN: OnKeyDown((int)w, IsRepeat(l)); return 0;
            case Native.WM_SYSKEYDOWN when (int)w == Native.VK_F10 && Native.KeyDown(Native.VK_SHIFT): ShowMenuByKey(); return 0;
            case Native.WM_SYSKEYDOWN when (int)w == Native.VK_RETURN: if (!IsRepeat(l)) InvokeOnSelection("properties"); return 0;
            case Native.WM_CHAR: OnChar((char)w); return 0;
            case Native.WM_INITMENUPOPUP or Native.WM_DRAWITEM or Native.WM_MEASUREITEM or Native.WM_MENUCHAR:
                return ShellMenuHost.Forward(msg, w, l, out handled);
        }
        handled = false;
        return 0;
    }

    // ---- mouse --------------------------------------------------------------------------------

    private FenceHit HitScreen(POINT p) => Metrics.Hit(p.X - Body.X, p.Y - Body.Y, ShownHeight, !IsRolledUp, _view.ShowsButtons,
        (int)MathF.Round(_scroll), IsRolledUp ? default : _mgr.Painter.ActionOf(_view));

    private POINT ToScreen(nint lParam)
    {
        var p = Native.PointFromLParam(lParam);
        return new POINT(p.X - Metrics.Shadow + Body.X, p.Y - Metrics.Shadow + Body.Y);
    }

    private FenceHit HitClient(nint lParam) => HitScreen(ToScreen(lParam));

    private static nint CursorFor(Edge e) => Native.LoadCursorW(0, e switch
    {
        Edge.None => Native.IDC_ARROW,
        Edge.Left or Edge.Right => Native.IDC_SIZEWE,
        Edge.Top or Edge.Bottom => Native.IDC_SIZENS,
        (Edge.Left | Edge.Top) or (Edge.Right | Edge.Bottom) => Native.IDC_SIZENWSE,
        _ => Native.IDC_SIZENESW,
    });

    private void OnMouseMove(int keys, nint l)
    {
        if ((keys & Native.MK_LBUTTON) == 0) EndDrag(); // it came up over a dialog, e.g. about the name that the click has ended
        if (!_view.Hovered)
        {
            _view.Hovered = true;
            var tme = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = Native.TME_LEAVE, hwndTrack = Hwnd };
            Native.TrackMouseEvent(ref tme);
            Native.KillTimer(Hwnd, TimerPeekClose);
            if (Model.RolledUp && !_peeking && _mgr.Document.HoverPeek) Native.SetTimer(Hwnd, TimerPeekOpen, PeekOpenMs, 0);
            Render();
        }
        var at = ToScreen(l);
        if (_drag is Dragging.Moving or Dragging.Resizing) Native.GetCursorPos(out at); // the window it was measured from is on the move itself
        if (_drag != Dragging.None && DragTo(at)) return;
        var hit = HitClient(l);
        if (hit == _view.Hover) return;
        _view.Hover = hit;
        Render();
    }

    /// <summary>False if it isn't a drag yet.</summary>
    private bool DragTo(POINT at)
    {
        int dx = at.X - _dragFrom.X, dy = at.Y - _dragFrom.Y;
        if (_drag is Dragging.Title or Dragging.Item)
        {
            if (Math.Abs(dx) <= Native.GetSystemMetrics(Native.SM_CXDRAG) && Math.Abs(dy) <= Native.GetSystemMetrics(Native.SM_CYDRAG)) return false;
            if (_drag == Dragging.Item) { EndDrag(); StartItemDrag(); return true; }
            _drag = Dragging.Moving;
            Raise();
        }
        var m = Metrics;
        bool snap = !Native.KeyDown(Native.VK_MENU);
        var (areas, fences) = snap && _drag is Dragging.Moving or Dragging.Resizing ? _mgr.SnapTargets(this) : ([], []);
        switch (_drag)
        {
            case Dragging.Moving:
                var moved = _dragBody.Offset(dx, dy);
                if (snap) moved = Snapper.SnapMove(moved with { H = ShownHeight }, areas, fences, m.Inset, m.Px(8)) with { H = Body.H };
                SetPlace(moved, Dpi);
                break;
            case Dragging.Resizing:
                int Side(Edge edge, int moved) => (_dragEdges & edge) != 0 ? moved : 0;
                var r = RectI.FromLTRB(_dragBody.X + Side(Edge.Left, dx), _dragBody.Y + Side(Edge.Top, dy), _dragBody.Right + Side(Edge.Right, dx), _dragBody.Bottom + Side(Edge.Bottom, dy));
                if (snap) r = Snapper.SnapResize(r, _dragEdges, areas, fences, m.Inset, m.Px(8));
                if (r.W < m.MinWidth) r = r with { X = (_dragEdges & Edge.Left) != 0 ? r.Right - m.MinWidth : r.X, W = m.MinWidth };
                if (r.H < m.MinHeight) r = r with { Y = (_dragEdges & Edge.Top) != 0 ? r.Bottom - m.MinHeight : r.Y, H = m.MinHeight };
                SetPlace(r, Dpi);
                break;
            case Dragging.Thumb:
                _scroll = _scrollTarget = m.ScrollByThumb(_dragScroll, dy);
                Render();
                break;
            case Dragging.Band:
                _bandTo = at;
                if (BandBeyond != 0) _mgr.Animate(this); // scrolls until the end, also while the mouse rests
                SelectInBand();
                Render();
                break;
        }
        return true;
    }

    /// <summary>How far the mouse is above (less than 0) or below the items.</summary>
    private int BandBeyond => _bandTo.Y - Body.Y is var y && y < Metrics.View.Y ? y - Metrics.View.Y : Math.Max(0, y - Metrics.View.Bottom);

    private void SelectInBand()
    {
        // The other corner stays on its item when the fence scrolls.
        int scroll = (int)MathF.Round(_scroll), x0 = _dragFrom.X - Body.X, y0 = _dragFrom.Y - Body.Y + _dragScroll - scroll, x1 = _bandTo.X - Body.X, y1 = _bandTo.Y - Body.Y;
        _view.Band = RectI.FromLTRB(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1) + 1, Math.Max(y0, y1) + 1);
        Selection.Band(Metrics.In(_view.Band, scroll));
    }

    private void OnLeftDown(int keys, nint l)
    {
        InlineEditor.Commit();
        Native.SetFocus(Hwnd);
        _dragFrom = ToScreen(l);
        (_dragBody, _dragScroll) = (Body, (int)MathF.Round(_scroll));
        var hit = HitClient(l);
        bool ctrl = (keys & Native.MK_CONTROL) != 0, shift = (keys & Native.MK_SHIFT) != 0;
        _view.ShowFocus = false;
        _selectWhenShown = null;
        switch (hit.Part)
        {
            case FencePart.Edge:
                (_drag, _dragEdges) = (Dragging.Resizing, hit.Edges);
                break;
            case FencePart.Title:
                _drag = Dragging.Title;
                break;
            case FencePart.Item:
                Selection.Press(hit.Item, ctrl, shift);
                (_drag, _pressedItem) = (Dragging.Item, hit.Item);
                break;
            case FencePart.Content when Items.Count == 0: // nothing to select
                _drag = Dragging.Title;
                break;
            case FencePart.Content:
                Selection.BeginBand(keep: ctrl || shift);
                (_drag, _bandTo) = (Dragging.Band, _dragFrom);
                break;
            case FencePart.Scrollbar:
                var thumb = Metrics.Thumb(_dragScroll, wide: true);
                int y = _dragFrom.Y - Body.Y;
                if (y >= thumb.Y && y < thumb.Bottom) { _drag = Dragging.Thumb; _view.ThumbHeld = true; }
                else ScrollBy(y < thumb.Y ? -Metrics.View.H : Metrics.View.H);
                break;
        }
        // From the start: a button released outside would otherwise leave a drag behind that begins when the mouse is back.
        if (_drag != Dragging.None) Native.SetCapture(Hwnd);
        Render();
    }

    /// <summary>The button is up, or something took the mouse away.</summary>
    private void EndDrag()
    {
        var was = _drag;
        _drag = Dragging.None;
        if (was != Dragging.None) Native.ReleaseCapture(); // comes back here through WM_CAPTURECHANGED
        if (was is Dragging.None or Dragging.Title or Dragging.Item) return;
        (_view.Band, _view.ThumbHeld) = (default, false);
        Selection.EndBand();
        if (was is Dragging.Moving or Dragging.Resizing) _mgr.CapturePlacement(this);
        Render();
    }

    private void OnLeftUp(nint l)
    {
        var (was, pressed, hit) = (_drag, _pressedItem, HitClient(l));
        EndDrag();
        if (was is Dragging.Item)
        {
            if (hit.Item < 0 || hit.Item != pressed) return;
            Selection.Click(hit.Item);
            Render();
        }
        else if (was != Dragging.None) return;
        else if (hit.Part == FencePart.RollButton) ToggleRollUp();
        else if (hit.Part == FencePart.MenuButton) ShowFenceMenu(MenuPoint);
        else if (hit.Part == FencePart.Action) _mgr.ChangePortalFolder(this);
    }

    private void OnDoubleClick(nint l)
    {
        var hit = HitClient(l);
        if (hit.Part == FencePart.Title) ToggleRollUp();
        else if (hit.Part == FencePart.Item) OpenSelection();
        else OnLeftDown(0, l); // the second of two quick clicks on a button
    }

    private void OnRightUp(nint l)
    {
        InlineEditor.Commit(); // can change what is where
        Native.SetFocus(Hwnd);
        var hit = HitClient(l);
        Native.GetCursorPos(out var at);
        if (hit.Part != FencePart.Item) { ShowFenceMenu(at); return; }
        if (!Selection.Contains(Items[hit.Item].ParsingName)) Selection.Only(hit.Item);
        Render();
        ShowItemMenu(at);
    }

    // ---- keyboard -------------------------------------------------------------------------------

    /// <summary>Reached with Tab.</summary>
    public void FocusByKey()
    {
        Native.SetFocus(Hwnd);
        _view.ShowFocus = true;
        if (Selection.Focus < 0 && Items.Count > 0) Selection.MoveTo(0, ctrl: true, shift: false);
        Render();
    }

    private static bool IsRepeat(nint l) => (l >> 30 & 1) != 0;

    /// <param name="repeat">The key is being held down: that moves the focus on, but opens, pastes and undoes once.</param>
    private void OnKeyDown(int vk, bool repeat)
    {
        bool moves = vk is Native.VK_LEFT or Native.VK_RIGHT or Native.VK_UP or Native.VK_DOWN or Native.VK_PRIOR or Native.VK_NEXT or Native.VK_TAB;
        if (repeat && !moves) return;
        // AltGr counts as Ctrl + Alt, and types letters.
        bool ctrl = Native.KeyDown(Native.VK_CONTROL) && !Native.KeyDown(Native.VK_MENU), shift = Native.KeyDown(Native.VK_SHIFT);
        int page = Math.Max(1, Metrics.View.H / Metrics.Grid.CellH);
        switch (vk)
        {
            case Native.VK_LEFT: MoveFocus(Metrics.Grid.Navigate(Selection.Focus, -1, 0), ctrl, shift); break;
            case Native.VK_RIGHT: MoveFocus(Metrics.Grid.Navigate(Selection.Focus, 1, 0), ctrl, shift); break;
            case Native.VK_UP: MoveFocus(Metrics.Grid.Navigate(Selection.Focus, 0, -1), ctrl, shift); break;
            case Native.VK_DOWN: MoveFocus(Metrics.Grid.Navigate(Selection.Focus, 0, 1), ctrl, shift); break;
            case Native.VK_PRIOR: MoveFocus(Metrics.Grid.Navigate(Selection.Focus, 0, -page), ctrl, shift); break;
            case Native.VK_NEXT: MoveFocus(Metrics.Grid.Navigate(Selection.Focus, 0, page), ctrl, shift); break;
            case Native.VK_HOME: MoveFocus(Items.Count > 0 ? 0 : -1, ctrl, shift); break;
            case Native.VK_END: MoveFocus(Items.Count - 1, ctrl, shift); break;
            case Native.VK_TAB: _mgr.FocusNext(this, back: shift); break;
            case Native.VK_SPACE when ctrl && Selection.Focus >= 0 && !IsRolledUp: Selection.Toggle(Selection.Focus); Render(); break;
            case Native.VK_RETURN when IsRolledUp: ToggleRollUp(); break;
            case Native.VK_RETURN when _view.Message?.Action is not null: _mgr.ChangePortalFolder(this); break;
            case Native.VK_RETURN: OpenSelection(); break;
            case Native.VK_ESCAPE: Selection.Clear(); Render(); break;
            case Native.VK_F2 when SelectedItems().Count > 0: BeginRenameItem(); break;
            case Native.VK_F2: BeginRenameFence(); break;
            case Native.VK_F5: _mgr.RefreshAllIcons(); break;
            case Native.VK_DELETE: InvokeOnSelection("delete", shift); break;
            case Native.VK_APPS: ShowMenuByKey(); break;
            case 'A' when ctrl && !IsRolledUp: Selection.All(); Render(); break;
            case 'C' when ctrl: InvokeOnSelection("copy"); break;
            case 'X' when ctrl: InvokeOnSelection("cut"); break;
            case 'V' when ctrl: Paste(); break;
            case 'Z' when ctrl: _mgr.UndoByKey(); break;
        }
    }

    private void MoveFocus(int to, bool ctrl, bool shift)
    {
        if (to < 0 || IsRolledUp) return;
        _selectWhenShown = null;
        _view.ShowFocus = true;
        Selection.MoveTo(to, ctrl, shift);
        _scrollTarget = Metrics.ScrollTo(to, (int)MathF.Round(_scrollTarget));
        _mgr.Animate(this); // paints it
    }

    /// <summary>Typing selects the next item whose name starts with what was typed, like in Explorer.</summary>
    private void OnChar(char c)
    {
        if (Native.KeyDown(Native.VK_CONTROL) && !Native.KeyDown(Native.VK_MENU)) return; // Ctrl+Space; AltGr types letters
        MoveFocus(_typeAhead.Next(c, Environment.TickCount64, Items.Select(i => i.DisplayName).ToList(), Selection.Focus), false, false);
    }

    // ---- what can be done with items ----------------------------------------------------------------

    /// <summary>A portal on a server that doesn't answer: any shell call about its items would freeze all fences.</summary>
    private bool Unreachable => Model.IsPortal && Portal is not { IsReachable: true };

    /// <summary>What a command applies to; nothing while <see cref="Unreachable"/>, and nothing that the user can't see.</summary>
    private List<DesktopItem> SelectedItems() => Unreachable || IsRolledUp ? [] : Items.Where(i => Selection.Contains(i.ParsingName)).ToList();

    private void InvokeOnSelection(string verb, bool shift = false)
    {
        var items = SelectedItems();
        if (items.Count == 0) return;
        ShellOps.InvokeVerb(items.ConvertAll(i => i.Pidl), verb, Hwnd, shift);
        LookAgain(items, verb);
    }

    /// <summary>The shell works in the background, and news of changes can be late or missing.</summary>
    private void LookAgain(List<DesktopItem> items, string? verb)
    {
        if (verb == "delete") _mgr.OnShellWork(Model, items.ConvertAll(i => i.ParsingName));
        else if (Model.IsPortal) Portal?.Poke();
    }

    private void OpenSelection()
    {
        var items = SelectedItems();
        if (items.Count > ManyItems && Native.MessageBoxW(Hwnd, L.T("Open all {0} selected items?", items.Count), "OpenFences",
                Native.MB_OKCANCEL | Native.MB_DEFBUTTON2 | Native.MB_ICONINFORMATION | Native.MB_SETFOREGROUND) != Native.IDOK) return;
        foreach (var i in items) ShellOps.Open(i.Pidl, Hwnd);
    }

    private void BeginRenameItem()
    {
        if (Selection.Focus < 0 || Unreachable) return;
        var item = Items[Selection.Focus];
        var label = Metrics.LabelIn(Metrics.Cell(Selection.Focus, (int)MathF.Round(_scrollTarget)));
        Edit(label.X, label.Y - Metrics.Px(2), label.W, Metrics.LabelLine + Metrics.Px(6), Metrics.LabelText, item.DisplayName, text =>
        {
            if (string.IsNullOrWhiteSpace(text) || text == item.DisplayName) return;
            string? now = _mgr.RenameItem(item, text, Hwnd);
            if (!Model.IsPortal) return;
            _selectWhenShown = now;
            Portal?.Poke();
        });
    }

    public void BeginRenameFence() => EditTitle(Model.Title, text =>
    {
        if (!string.IsNullOrWhiteSpace(text)) { Model.Title = text.Trim(); _mgr.ScheduleSave(); }
        Render();
    });

    private void BeginEditCollectPattern() => EditTitle(Model.CollectPattern ?? "", text =>
    {
        if (text is null) return; // Escape
        Model.CollectPattern = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        _mgr.ScheduleSave();
        Render();
    }, L.T("Names to collect, e.g. *.pdf; invoice"));

    private void EditTitle(string text, Action<string?> done, string? cue = null)
    {
        var m = Metrics;
        Edit(m.Px(8), m.Gap, Body.W - m.Px(16), m.Title - 2 * m.Gap, m.TitleText, text, done, cue);
    }

    /// <param name="x">In the fence's body.</param>
    private void Edit(int x, int y, int w, int h, float textSize, string text, Action<string?> done, string? cue = null) =>
        InlineEditor.Begin(_mgr.Explorer.DefView, _mgr.ToParent(new POINT(Body.X + x, Body.Y + y)), w, h, textSize, text, done, cue, _view.Theme);
}
