namespace OpenFences.Core;

/// <summary>Mirrors DESKTOP_WALLPAPER_POSITION.</summary>
public enum WallpaperPosition { Center = 0, Tile = 1, Stretch = 2, Fit = 3, Fill = 4, Span = 5 }

public static class WallpaperMath
{
    /// <summary>
    /// Destination rect of the wallpaper image for a monitor (may extend beyond the monitor
    /// for Fill/Span, in which case it is cropped). Tile is handled by the caller.
    /// </summary>
    public static RectF Place(WallpaperPosition pos, float imgW, float imgH, RectF target)
    {
        switch (pos)
        {
            case WallpaperPosition.Stretch:
                return target;
            case WallpaperPosition.Center:
            case WallpaperPosition.Tile:
                return new RectF(target.X + (target.W - imgW) / 2f, target.Y + (target.H - imgH) / 2f, imgW, imgH);
            case WallpaperPosition.Fit:
            {
                float s = MathF.Min(target.W / imgW, target.H / imgH);
                float w = imgW * s, h = imgH * s;
                return new RectF(target.X + (target.W - w) / 2f, target.Y + (target.H - h) / 2f, w, h);
            }
            default: // Fill, Span (span is Fill over the virtual-screen bounds)
            {
                float s = MathF.Max(target.W / imgW, target.H / imgH);
                float w = imgW * s, h = imgH * s;
                return new RectF(target.X + (target.W - w) / 2f, target.Y + (target.H - h) / 2f, w, h);
            }
        }
    }
}

/// <summary>
/// Separable box blur on premultiplied BGRA (3 passes ≈ Gaussian). Runs once per wallpaper
/// change on a 1/4-scale image, so the result is effectively free at render time.
/// </summary>
public static class BoxBlur
{
    public static void Blur(Span<uint> px, int w, int h, int radius, int passes = 3)
    {
        if (radius <= 0 || w <= 0 || h <= 0) return;
        var tmp = new uint[Math.Max(w, h)];
        for (int p = 0; p < passes; p++)
        {
            for (int y = 0; y < h; y++) PassRow(px.Slice(y * w, w), radius, tmp);
            for (int x = 0; x < w; x++) PassColumn(px, x, w, h, radius);
        }
    }

    private static void PassRow(Span<uint> line, int r, uint[] tmp)
    {
        line.CopyTo(tmp);
        Run(tmp.AsSpan(0, line.Length), line, line.Length, r);
    }

    private static void PassColumn(Span<uint> px, int x, int w, int h, int r)
    {
        Span<uint> col = h <= 4096 ? stackalloc uint[h] : new uint[h];
        for (int y = 0; y < h; y++) col[y] = px[y * w + x];
        Span<uint> outCol = h <= 4096 ? stackalloc uint[h] : new uint[h];
        Run(col, outCol, h, r);
        for (int y = 0; y < h; y++) px[y * w + x] = outCol[y];
    }

    private static void Run(ReadOnlySpan<uint> src, Span<uint> dst, int n, int r)
    {
        int win = 2 * r + 1;
        int sb = 0, sg = 0, sr = 0, sa = 0;
        for (int i = -r; i <= r; i++) Add(src[Math.Clamp(i, 0, n - 1)], ref sb, ref sg, ref sr, ref sa, 1);
        for (int i = 0; i < n; i++)
        {
            dst[i] = (uint)(sb / win) | (uint)(sg / win) << 8 | (uint)(sr / win) << 16 | (uint)(sa / win) << 24;
            Add(src[Math.Min(i + r + 1, n - 1)], ref sb, ref sg, ref sr, ref sa, 1);
            Add(src[Math.Max(i - r, 0)], ref sb, ref sg, ref sr, ref sa, -1);
        }
    }

    private static void Add(uint c, ref int b, ref int g, ref int r, ref int a, int sign)
    {
        b += sign * (int)(c & 0xFF);
        g += sign * (int)((c >> 8) & 0xFF);
        r += sign * (int)((c >> 16) & 0xFF);
        a += sign * (int)(c >> 24);
    }
}
