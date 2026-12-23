using OpenFences.Core;
using OpenFences.Desktop;

namespace OpenFences.Rendering;

/// <summary>What stands in a fence that has no items to show.</summary>
/// <param name="Detail">A second, quieter line; may be long.</param>
/// <param name="Action">What a click on the underlined text does, if anything can be done here.</param>
public sealed record FenceMessage(string Glyph, string Text, string? Detail = null, string? Action = null);

/// <summary>Everything that decides how a fence looks at one moment.</summary>
public sealed class FenceView
{
    public FenceMetrics Metrics;
    /// <summary>On the screen, as if it were open.</summary>
    public RectI Body;
    public int ShownHeight, Scroll;
    public string Title = "";
    public bool IsPortal, RolledUp;
    public Theme Theme = Theme.Current();
    /// <summary>0..1: now, and while the mouse is elsewhere.</summary>
    public float Opacity = 1, RestingOpacity = 1;
    public IReadOnlyList<DesktopItem> Items = [];
    public readonly Selection Selection = new();
    public FenceMessage? Message;
    /// <summary>The mouse is in the fence, and over this.</summary>
    public bool Hovered;
    public FenceHit Hover;
    /// <summary>The fence has the keyboard; the focus ring is shown once keys are used.</summary>
    public bool Focused, ShowFocus;
    /// <summary>Files are dragged over it, and would go before this item; null = that isn't shown.</summary>
    public bool DropTarget;
    public int? InsertAt;
    /// <summary>The selection rectangle.</summary>
    public RectI Band;
    public bool ThumbHeld;

    public bool ShowsButtons => Hovered || Focused;
}

/// <summary>Puts the picture of a fence together. Works on any canvas, so tests can look at the result.</summary>
public sealed class FencePainter(Renderer renderer)
{
    private const string GlyphMenu = "\uE712", GlyphRollUp = "\uE70E", GlyphExpand = "\uE70D", GlyphFolder = "\uE8B7";

    private readonly record struct Piece(TileKey? Tile, Picture? Picture, int X, int Y, RectI Clip);

    private readonly List<Piece> _pieces = [];
    private int _margin;

    public static (int W, int H) SizeOf(FenceView v) => (v.Metrics.Width + 2 * v.Metrics.Shadow, v.ShownHeight + 2 * v.Metrics.Shadow);

    /// <param name="icon">The icon of an item in the size of <see cref="FenceMetrics.Icon"/>, if it is there yet.</param>
    public void Paint(Canvas canvas, FenceView v, Func<DesktopItem, int, Picture?> icon)
    {
        var m = v.Metrics;
        var (w, h) = SizeOf(v);
        canvas.Resize(w, h);
        _margin = m.Shadow;
        bool open = v.ShownHeight > m.Title + 1;
        var content = m.View with { H = Math.Min(m.View.H, v.ShownHeight - 1 - m.View.Y) };

        var back = renderer.Backdrop(v.Body, v.ShownHeight, m, v.Theme, v.Opacity, v.RestingOpacity, v.DropTarget);
        _pieces.Clear();
        AddTitle(v, back.Ink);
        if (open) AddContent(v, back.Ink, icon, content);
        renderer.Make(_pieces.Where(p => p.Tile is not null).Select(p => p.Tile!.Value));

        canvas.Copy(back.Picture);
        foreach (var p in _pieces)
        {
            if (p.Tile is { } key) { var tile = renderer[key]; canvas.Blend(tile.Picture, p.X + tile.X, p.Y + tile.Y, p.Clip); }
            else canvas.Blend(p.Picture!, p.X, p.Y, p.Clip);
        }
        if (open) PaintLines(canvas, v, back.Ink, Shift(content));
    }

    // ---- title ------------------------------------------------------------------------------

    private void AddTitle(FenceView v, Theme.Ink ink)
    {
        var m = v.Metrics;
        var bar = new RectI(0, 0, m.Width, Math.Min(m.Title, v.ShownHeight));
        int left = m.Inset, right = m.Width - m.Inset;
        if (v.IsPortal)
        {
            Text(TileKind.Glyph, GlyphFolder, m.Glyph, ink, new RectI(left, 0, m.Px(16), m.Title), bar);
            left += m.Px(24);
        }
        if (v.ShowsButtons)
        {
            Button(v, FencePart.RollButton, m.RollButton, v.RolledUp ? GlyphExpand : GlyphRollUp, ink, bar);
            Button(v, FencePart.MenuButton, m.MenuButton, GlyphMenu, ink, bar);
            right = m.RollButton.X - m.Gap;
        }
        else if (v.RolledUp && v.Items.Count > 0) // what is in it can't be seen
        {
            string count = v.Items.Count.ToString();
            int w = renderer.Measure(TileKind.Note, m.LabelText, count, m.Width) + 1;
            Text(TileKind.Note, count, m.LabelText, ink, new RectI(right - w, (m.Title - m.LabelLine) / 2, w, m.LabelLine), bar);
            right -= w + m.Inset;
        }
        if (right > left) Text(TileKind.Title, v.Title, m.TitleText, ink, new RectI(left, 0, right - left, m.Title), bar);
    }

    private void Button(FenceView v, FencePart part, RectI at, string glyph, Theme.Ink ink, RectI clip)
    {
        if (v.Hover.Part == part) Shape(TileKind.Fill, at, v.Metrics.SmallRadius, v.Theme.Hover, clip);
        Text(TileKind.Glyph, glyph, v.Metrics.Glyph, v.Hover.Part == part ? ink : ink.Muted, at, clip);
    }

    // ---- content ----------------------------------------------------------------------------

    private void AddContent(FenceView v, Theme.Ink ink, Func<DesktopItem, int, Picture?> icon, RectI clip)
    {
        var m = v.Metrics;
        if (v.Message is not null) AddMessage(v, ink, clip);
        var (from, to) = m.Visible(v.Scroll, v.ShownHeight);
        for (int i = from; i < to; i++)
        {
            var cell = m.Cell(i, v.Scroll);
            var item = v.Items[i];
            var around = cell.Inflate(-m.Px(2));
            bool selected = v.Selection.Contains(item.ParsingName);
            if (selected) Shape(TileKind.Fill, around, m.SmallRadius, v.Focused ? v.Theme.Selected : v.Theme.SelectedInactive, clip);
            if (v.Hover.Item == i) Shape(TileKind.Fill, around, m.SmallRadius, v.Theme.Hover, clip);
            if (v.Focused && v.ShowFocus && v.Selection.Focus == i) Shape(TileKind.Ring, around, m.SmallRadius, ink.Text, clip);
            if (icon(item, m.Icon) is { } picture)
            {
                var at = m.IconIn(cell);
                _pieces.Add(new Piece(null, picture, _margin + at.X + (at.W - picture.Width) / 2, _margin + at.Bottom - picture.Height, Shift(clip)));
            }
            Text(TileKind.Label, item.DisplayName, m.LabelText, ink, m.LabelIn(cell), clip);
        }
    }

    /// <summary>The text that can be clicked in an empty fence; default if there is none.</summary>
    public RectI ActionOf(FenceView v) => v.Message is { } msg ? Arrange(v, msg).Action : default;

    private (RectI Glyph, RectI Text, RectI Detail, RectI Action) Arrange(FenceView v, FenceMessage msg)
    {
        var m = v.Metrics;
        int w = Math.Max(1, m.Width - 2 * m.Inset), line = m.LabelLine;
        int Lines(string? s) => s is null ? 0 : Math.Clamp((renderer.Measure(TileKind.Label, m.LabelText, s, 100_000) + w - 1) / w, 1, 3);
        int text = Lines(msg.Text) * line, detail = Lines(msg.Detail) * line, action = msg.Action is null ? 0 : line + 2 * m.Gap;
        int glyph = m.Px(28), free = m.View.H - text - detail - action;
        if (free < glyph + 2 * m.Gap) glyph = 0;
        if (free < 0) { free += detail; detail = 0; } // the least important goes first
        if (free < 0) { int fits = Math.Max(0, (text + free) / line) * line; free += text - fits; text = fits; }
        int y = m.View.Y + Math.Max(0, (free - glyph) / 2);
        var g = new RectI(m.Inset, y, w, glyph);
        var t = new RectI(m.Inset, g.Bottom, w, text);
        var d = new RectI(m.Inset, t.Bottom, w, detail);
        if (msg.Action is null) return (g, t, d, default);
        int aw = Math.Min(w, renderer.Measure(TileKind.Label, m.LabelText, msg.Action, w) + 2 * m.Inset);
        return (g, t, d, new RectI((m.Width - aw) / 2, d.Bottom + m.Gap, aw, line + m.Gap));
    }

    private void AddMessage(FenceView v, Theme.Ink ink, RectI clip)
    {
        var (m, msg) = (v.Metrics, v.Message!);
        var at = Arrange(v, msg);
        if (at.Glyph.H > 0) Text(TileKind.Glyph, msg.Glyph, 20 * m.Dpi / 96f, ink.Muted, at.Glyph, clip);
        Text(TileKind.Note, msg.Text, m.LabelText, ink, at.Text, clip);
        if (at.Detail.H > 0) Text(TileKind.Note, msg.Detail!, m.LabelText, ink, at.Detail, clip);
        if (msg.Action is null) return;
        Shape(TileKind.Fill, at.Action, m.SmallRadius, v.Theme.Hover, clip);
        if (v.Hover.Part == FencePart.Action || (v.Focused && v.ShowFocus)) Shape(TileKind.Ring, at.Action, m.SmallRadius, ink.Text, clip);
        Text(TileKind.Button, msg.Action, m.LabelText, ink, at.Action, clip);
    }

    private void PaintLines(Canvas canvas, FenceView v, Theme.Ink ink, RectI view)
    {
        var m = v.Metrics;
        var line = Shift(new RectI(m.Inset, m.Title - 1, m.Width - 2 * m.Inset, 1));
        canvas.Fill(line, v.Theme.Stroke.Pixel(), line);
        bool near = v.ThumbHeld || v.Hover.Part == FencePart.Scrollbar;
        canvas.Fill(Shift(m.Thumb(v.Scroll, near)), ink.Text.WithAlpha(v.ThumbHeld ? 0.75f : near ? 0.6f : v.Hovered ? 0.45f : 0.3f).Pixel(), view);
        if (v.InsertAt is { } at && m.Items > 0) canvas.Fill(Shift(m.InsertionMark(at, v.Scroll)), v.Theme.Accent.Pixel(), view);
        if (v.Band.IsEmpty) return;
        canvas.Fill(Shift(v.Band), v.Theme.Accent.WithAlpha(0.2f).Pixel(), view);
        foreach (var edge in new[] { v.Band with { W = 1 }, v.Band with { H = 1 }, v.Band with { X = v.Band.Right - 1, W = 1 }, v.Band with { Y = v.Band.Bottom - 1, H = 1 } })
            canvas.Fill(Shift(edge), v.Theme.Accent.Pixel(), view);
    }

    // ---- pieces -----------------------------------------------------------------------------

    private RectI Shift(RectI r) => r.Offset(_margin, _margin);

    private void Shape(TileKind kind, RectI at, float radius, Vortice.Mathematics.Color4 color, RectI clip)
    {
        if (!at.IsEmpty) _pieces.Add(new Piece(new TileKey(kind, at.W, at.H, radius, color), null, _margin + at.X, _margin + at.Y, Shift(clip)));
    }

    private void Text(TileKind kind, string text, float size, Theme.Ink ink, RectI at, RectI clip)
    {
        if (at.IsEmpty || text.Length == 0) return;
        const int room = Renderer.HaloRoom;
        _pieces.Add(new Piece(new TileKey(kind, at.W + 2 * room, at.H + 2 * room, size, ink.Text, ink.Halo, text), null,
            _margin + at.X - room, _margin + at.Y - room, Shift(clip)));
    }
}
