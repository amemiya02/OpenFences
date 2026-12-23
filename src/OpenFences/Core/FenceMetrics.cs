namespace OpenFences.Core;

public enum FencePart { None, Title, RollButton, MenuButton, Content, Item, Edge, Scrollbar, Action }

/// <param name="Item">Item under the point, for <see cref="FencePart.Item"/>; otherwise -1.</param>
public readonly record struct FenceHit(FencePart Part, Edge Edges = Edge.None, int Item = -1)
{
    private readonly int _next = Item + 1; // so that an empty hit isn't one on the first item
    public int Item { get => _next - 1; init => _next = value + 1; }
}

/// <summary>
/// Where everything in a fence is: device pixels from the top left corner of its body. Sizes are multiples
/// of 4 at 100 %, and all of them come from here.
/// </summary>
/// <param name="Icon">Size of an icon in device pixels.</param>
/// <param name="Height">Of the open fence.</param>
/// <param name="Items">How many there are to show.</param>
public readonly record struct FenceMetrics(uint Dpi, int Icon, int Width, int Height, int Items)
{
    public int Px(float at100Percent) => (int)MathF.Round(at100Percent * Dpi / 96f);

    public int Shadow => Px(6);
    public int Radius => Px(8);
    public int SmallRadius => Px(4);
    public int Title => Px(32);
    public int Inset => Px(12);
    public int Gap => Px(4);
    public float TitleText => 13 * Dpi / 96f;
    public float LabelText => 12 * Dpi / 96f;
    public float Glyph => 12 * Dpi / 96f;
    public int LabelLine => Px(16);
    private int Pad => Px(8);
    private int MinCellW => Math.Max(Icon + Px(30), Px(78));
    private int CellH => Px(8) + Icon + Gap + 2 * LabelLine + Px(6);

    public int MinWidth => MinCellW + 2 * Pad;
    public int MinHeight => Title + CellH * 2 / 3;

    // ---- items ------------------------------------------------------------------------------

    public FenceGrid Grid => new(MinCellW, CellH, Math.Max(1, Width - 2 * Pad), Items);
    /// <summary>The part of the content that can be seen when the fence is open.</summary>
    public RectI View => RectI.FromLTRB(1, Title, Width - 1, Math.Max(Title, Height - 1));
    public int MaxScroll => Math.Max(0, Grid.Height + 2 * Gap - View.H);

    private (int X, int Y) GridAt(int scroll) => (Pad, Title + Gap - scroll);

    public RectI Cell(int index, int scroll)
    {
        var (x, y) = GridAt(scroll);
        return Grid.Cell(index).Offset(x, y);
    }

    public RectI IconIn(RectI cell) => new(cell.X + (cell.W - Icon) / 2, cell.Y + Px(8), Icon, Icon);
    public RectI LabelIn(RectI cell) => new(cell.X + Gap, cell.Y + Px(8) + Icon + Gap, cell.W - 2 * Gap, 2 * LabelLine);

    public (int From, int To) Visible(int scroll, int shownHeight) =>
        Grid.Between(Math.Max(0, scroll - Gap), Math.Max(0, Math.Min(shownHeight, Height) - Title - Gap + scroll));

    /// <summary>The nearest scroll position that shows the whole item.</summary>
    public int ScrollTo(int index, int scroll)
    {
        var c = Grid.Cell(index);
        if (c.Y < scroll) scroll = index < Grid.Columns ? 0 : c.Y;
        else if (c.Bottom + 2 * Gap > scroll + View.H) scroll = c.Bottom + 2 * Gap - View.H;
        return Math.Clamp(scroll, 0, MaxScroll);
    }

    public int InsertionIndex(int x, int y, int scroll)
    {
        var (left, top) = GridAt(scroll);
        return Grid.InsertionIndex(x - left, y - top);
    }

    /// <summary>A line before the item at this index, or after the last one of a row.</summary>
    public RectI InsertionMark(int index, int scroll)
    {
        bool after = index > 0 && (index >= Items || index % Grid.Columns == 0);
        var c = Cell(after ? index - 1 : index, scroll);
        int w = Math.Max(2, Px(2));
        return new RectI((after ? c.Right : c.X) - w / 2, c.Y + Px(6), w, c.H - Px(12));
    }

    /// <summary>The items a selection rectangle touches: their icon or their label, not the empty space around.</summary>
    public IEnumerable<int> In(RectI area, int scroll)
    {
        var (_, top) = GridAt(scroll);
        var (from, to) = Grid.Between(Math.Max(0, area.Y - top), Math.Max(0, area.Bottom - top));
        for (int i = from; i < to; i++)
        {
            var cell = Cell(i, scroll);
            if (!IconIn(cell).Intersect(area).IsEmpty || !LabelIn(cell).Intersect(area).IsEmpty) yield return i;
        }
    }

    // ---- scroll bar ---------------------------------------------------------------------------

    /// <summary>Empty when everything fits.</summary>
    /// <param name="wide">The mouse is near it.</param>
    public RectI Thumb(int scroll, bool wide)
    {
        if (MaxScroll == 0) return default;
        var (top, track, length) = Track;
        int w = wide ? Px(6) : Math.Max(2, Px(2));
        return new RectI(Width - Gap - w, top + (int)((long)(track - length) * scroll / MaxScroll), w, length);
    }

    /// <summary>The scroll position for a thumb that was dragged so far from where it was at <paramref name="scroll"/>.</summary>
    public int ScrollByThumb(int scroll, int dragged)
    {
        var (_, track, length) = Track;
        return track <= length ? scroll : Math.Clamp(scroll + (int)((long)dragged * MaxScroll / (track - length)), 0, MaxScroll);
    }

    private (int Top, int Track, int Length) Track
    {
        get
        {
            int track = Math.Max(1, View.H - 2 * Gap);
            return (View.Y + Gap, track, Math.Min(track, Math.Max(Px(24), (int)((long)track * View.H / (Grid.Height + 2 * Gap)))));
        }
    }

    // ---- title ----------------------------------------------------------------------------------

    private int Button => Title - 2 * Px(2);
    public RectI MenuButton => new(Width - Gap - Button, Px(2), Button, Button);
    public RectI RollButton => MenuButton.Offset(-Button, 0);

    // ---- hit testing ----------------------------------------------------------------------------

    /// <param name="shownHeight">Less than <see cref="Height"/> while it is rolled up.</param>
    /// <param name="open">Not rolled up: can be made higher.</param>
    /// <param name="buttons">The buttons are there.</param>
    /// <param name="action">Of the message in an empty fence; default = there is none.</param>
    public FenceHit Hit(int x, int y, int shownHeight, bool open, bool buttons, int scroll, RectI action = default)
    {
        if (x < 0 || y < 0 || x >= Width || y >= shownHeight) return new(FencePart.None);
        int band = Px(5);
        var edges = (x < band ? Edge.Left : 0) | (x >= Width - band ? Edge.Right : 0);
        if (open) edges |= (y < Px(3) ? Edge.Top : 0) | (y >= shownHeight - band ? Edge.Bottom : 0);
        if (edges != Edge.None) return new(FencePart.Edge, edges);
        if (y < Title)
            return new(buttons && MenuButton.Contains(x, y) ? FencePart.MenuButton : buttons && RollButton.Contains(x, y) ? FencePart.RollButton : FencePart.Title);
        if (MaxScroll > 0 && x >= Width - Px(14)) return new(FencePart.Scrollbar);
        if (action.Contains(x, y)) return new(FencePart.Action);
        var (left, top) = GridAt(scroll);
        int item = Grid.HitTest(x - left, y - top);
        return item < 0 ? new(FencePart.Content) : new(FencePart.Item, Item: item);
    }
}
