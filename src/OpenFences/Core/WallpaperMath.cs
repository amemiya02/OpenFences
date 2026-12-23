using System.Runtime.Intrinsics;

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
/// Box blur of premultiplied BGRA in both directions; three passes look like a Gaussian blur. Keeps the sums
/// of a sliding window, so the radius doesn't matter for the time it takes. All four channels at once.
/// </summary>
public static class BoxBlur
{
    /// <param name="radius">At most 90.</param>
    public static void Blur(Span<uint> px, int w, int h, int radius, int passes = 3)
    {
        if (radius <= 0 || w <= 0 || h <= 0) return;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(radius, 90);
        var half = new uint[w * h];
        var sums = new Vector128<int>[w];
        for (int p = 0; p < passes; p++)
        {
            for (int y = 0; y < h; y++) Across(px.Slice(y * w, w), half.AsSpan(y * w, w), radius);
            Down(half, px, w, h, radius, sums);
        }
    }

    private static void Across(ReadOnlySpan<uint> from, Span<uint> to, int r)
    {
        int last = from.Length - 1, share = Share(r);
        var sum = Vector128<int>.Zero;
        for (int i = -r; i <= r; i++) sum += Channels(from[Math.Clamp(i, 0, last)]);
        for (int i = 0; i <= last; i++)
        {
            to[i] = Pixel(sum * share);
            sum += Channels(from[Math.Min(i + r + 1, last)]) - Channels(from[Math.Max(i - r, 0)]);
        }
    }

    /// <summary>Row by row, which is how the memory is laid out, with a sum for every column.</summary>
    private static void Down(ReadOnlySpan<uint> from, Span<uint> to, int w, int h, int r, Vector128<int>[] sums)
    {
        int share = Share(r);
        Array.Clear(sums);
        for (int i = -r; i <= r; i++)
        {
            var row = from.Slice(Math.Clamp(i, 0, h - 1) * w, w);
            for (int x = 0; x < row.Length; x++) sums[x] += Channels(row[x]);
        }
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<uint> enters = from.Slice(Math.Min(y + r + 1, h - 1) * w, sums.Length), leaves = from.Slice(Math.Max(y - r, 0) * w, sums.Length);
            var row = to.Slice(y * w, sums.Length);
            for (int x = 0; x < sums.Length; x++)
            {
                row[x] = Pixel(sums[x] * share);
                sums[x] += Channels(enters[x]) - Channels(leaves[x]);
            }
        }
    }

    // Dividing by the window's size: multiplied by its share of 2^23 and shifted, which is exact up to a window of 181.
    private const int Shift = 23;
    private static int Share(int r) => ((1 << Shift) + 2 * r) / (2 * r + 1);

    private static Vector128<int> Channels(uint p) =>
        Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(p).AsByte())).AsInt32();

    private static uint Pixel(Vector128<int> scaled)
    {
        var v = (scaled >>> Shift).AsUInt32();
        var words = Vector128.Narrow(v, v);
        return Vector128.Narrow(words, words).AsUInt32().ToScalar();
    }
}
