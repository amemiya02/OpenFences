using System.Text.Json.Serialization;

namespace OpenFences.Core;

/// <summary>Integer rectangle in physical (device) pixels. Pure value type, no interop.</summary>
public readonly record struct RectI(int X, int Y, int W, int H)
{
    [JsonIgnore] public int Right => X + W;
    [JsonIgnore] public int Bottom => Y + H;
    [JsonIgnore] public int CenterX => X + W / 2;
    [JsonIgnore] public int CenterY => Y + H / 2;
    public bool Contains(int px, int py) => px >= X && py >= Y && px < Right && py < Bottom;
    public bool Intersects(in RectI o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
    public RectI Offset(int dx, int dy) => this with { X = X + dx, Y = Y + dy };
    public static RectI FromLTRB(int l, int t, int r, int b) => new(l, t, r - l, b - t);
}

public readonly record struct RectF(float X, float Y, float W, float H)
{
    public float Right => X + W;
    public float Bottom => Y + H;
    public bool Contains(float px, float py) => px >= X && py >= Y && px < Right && py < Bottom;
}

[Flags]
public enum Edge { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }

/// <summary>Magnetic snapping of fences to monitor work areas and to each other.</summary>
public static class Snapper
{
    /// <summary>Snaps a rect being moved (both axes, size preserved).</summary>
    public static RectI SnapMove(RectI r, IReadOnlyList<RectI> workAreas, IReadOnlyList<RectI> others, int threshold, int gap)
    {
        int bestDx = Best(r, workAreas, others, threshold, gap, horizontal: true, Edge.Left | Edge.Right);
        int bestDy = Best(r, workAreas, others, threshold, gap, horizontal: false, Edge.Top | Edge.Bottom);
        return r.Offset(bestDx, bestDy);
    }

    /// <summary>Snaps only the edges being dragged during a resize.</summary>
    public static RectI SnapResize(RectI r, Edge edges, IReadOnlyList<RectI> workAreas, IReadOnlyList<RectI> others, int threshold, int gap)
    {
        int l = r.X, t = r.Y, rt = r.Right, b = r.Bottom;
        if ((edges & Edge.Left) != 0) l += Best(r, workAreas, others, threshold, gap, true, Edge.Left);
        if ((edges & Edge.Right) != 0) rt += Best(r, workAreas, others, threshold, gap, true, Edge.Right);
        if ((edges & Edge.Top) != 0) t += Best(r, workAreas, others, threshold, gap, false, Edge.Top);
        if ((edges & Edge.Bottom) != 0) b += Best(r, workAreas, others, threshold, gap, false, Edge.Bottom);
        return RectI.FromLTRB(l, t, rt, b);
    }

    private static int Best(RectI r, IReadOnlyList<RectI> workAreas, IReadOnlyList<RectI> others, int threshold, int gap, bool horizontal, Edge which)
    {
        int best = 0, bestAbs = threshold + 1;
        void Try(int from, int to)
        {
            int d = to - from, a = Math.Abs(d);
            if (a < bestAbs) { bestAbs = a; best = d; }
        }

        int lo = horizontal ? r.X : r.Y, hi = horizontal ? r.Right : r.Bottom;
        bool snapLo = (which & (horizontal ? Edge.Left : Edge.Top)) != 0;
        bool snapHi = (which & (horizontal ? Edge.Right : Edge.Bottom)) != 0;

        foreach (var wa in workAreas)
        {
            int waLo = horizontal ? wa.X : wa.Y, waHi = horizontal ? wa.Right : wa.Bottom;
            if (snapLo) Try(lo, waLo + gap);
            if (snapHi) Try(hi, waHi - gap);
        }

        foreach (var o in others)
        {
            // Only magnetise to fences that overlap on the perpendicular axis (plus slack).
            bool overlap = horizontal
                ? r.Y < o.Bottom + threshold && o.Y < r.Bottom + threshold
                : r.X < o.Right + threshold && o.X < r.Right + threshold;
            if (!overlap) continue;
            int oLo = horizontal ? o.X : o.Y, oHi = horizontal ? o.Right : o.Bottom;
            if (snapLo) { Try(lo, oHi + gap); Try(lo, oLo); }
            if (snapHi) { Try(hi, oLo - gap); Try(hi, oHi); }
        }
        return bestAbs <= threshold ? best : 0;
    }
}

/// <summary>Icon grid inside a fence. All values in device pixels.</summary>
public readonly record struct FenceGrid(float CellW, float CellH, float ContentW, int Count)
{
    public int Columns => Math.Max(1, (int)(ContentW / CellW));
    public int Rows => (Count + Columns - 1) / Columns;
    /// <summary>Horizontal inset that centres the grid in the content area.</summary>
    public float OffsetX => MathF.Max(0, (ContentW - Columns * CellW) / 2f);
    public float ContentHeight => Rows * CellH;

    public RectF Cell(int index) =>
        new(OffsetX + index % Columns * CellW, index / Columns * CellH, CellW, CellH);

    /// <summary>Item index under a content-space point, or -1.</summary>
    public int HitTest(float x, float y)
    {
        if (x < OffsetX || y < 0) return -1;
        int col = (int)((x - OffsetX) / CellW), row = (int)(y / CellH);
        if (col >= Columns) return -1;
        int i = row * Columns + col;
        return i < Count ? i : -1;
    }

    /// <summary>Insertion slot (0..Count) for a drop at a content-space point.</summary>
    public int InsertionIndex(float x, float y)
    {
        int row = Math.Max(0, (int)(y / CellH));
        float fx = (x - OffsetX) / CellW;
        int col = Math.Clamp((int)MathF.Round(fx), 0, Columns);
        int i = row * Columns + col;
        return Math.Clamp(i, 0, Count);
    }

    /// <summary>Index reached by arrow-key navigation from <paramref name="from"/>.</summary>
    public int Navigate(int from, int dx, int dy)
    {
        if (Count == 0) return -1;
        if (from < 0) return 0;
        int to = from + dx + dy * Columns;
        return Math.Clamp(to, 0, Count - 1);
    }
}

/// <summary>
/// Lays out desktop icon slots row by row from an origin. When a block reaches the bottom of the
/// work area it continues in a new block to the right, and every slot is clamped inside the work
/// area — so icons restored to the desktop can never end up off-screen (and thus invisible).
/// </summary>
public static class IconSlots
{
    /// <param name="isFree">
    /// Optional occupancy test for a candidate slot (top-left, screen pixels). Occupied slots are
    /// skipped so restored icons never land on top of existing ones; if the work area runs out of
    /// free slots the remaining icons take the clamped positions anyway.
    /// </param>
    public static List<(int X, int Y)> Layout(int originX, int originY, int count, int cols, int spX, int spY, RectI work,
        Func<int, int, bool>? isFree = null)
    {
        cols = Math.Max(1, cols);
        spX = Math.Max(1, spX); spY = Math.Max(1, spY);
        int ox = Math.Clamp(originX, work.X, Math.Max(work.X, work.Right - spX));
        int oy = Math.Clamp(originY, work.Y, Math.Max(work.Y, work.Bottom - spY));
        int rowsPerBlock = Math.Max(1, (work.Bottom - oy) / spY);
        int maxX = Math.Max(work.X, work.Right - spX), maxY = Math.Max(work.Y, work.Bottom - spY);
        // Enough candidates to cover the whole work area once, plus the requested count.
        int budget = count + (work.W / spX + 2) * (work.H / spY + 2);
        var result = new List<(int, int)>(count);
        var taken = new HashSet<(int, int)>();
        var overflow = new List<(int, int)>();
        for (int i = 0; result.Count < count && i < budget; i++)
        {
            int block = i / (cols * rowsPerBlock), inBlock = i % (cols * rowsPerBlock);
            int x = ox + (block * cols + inBlock % cols) * spX;
            int y = oy + inBlock / cols * spY;
            bool offRight = x > maxX;
            var slot = (Math.Clamp(x, work.X, maxX), Math.Clamp(y, work.Y, maxY));
            if (isFree is null) { result.Add(slot); continue; }
            if (offRight) { overflow.Add(slot); continue; }  // past the right edge: only if nothing else fits
            if (taken.Contains(slot) || !isFree(slot.Item1, slot.Item2)) continue;
            taken.Add(slot);
            result.Add(slot);
        }
        for (int i = 0; result.Count < count; i++) result.Add(overflow.Count > 0 ? overflow[i % overflow.Count] : (ox, oy));
        return result;
    }
}

public static class Easing
{
    public static float OutCubic(float t) { t = Math.Clamp(t, 0f, 1f); float u = 1 - t; return 1 - u * u * u; }
}
