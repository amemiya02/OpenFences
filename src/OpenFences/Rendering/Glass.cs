using System.Runtime.Intrinsics;
using OpenFences.Core;

namespace OpenFences.Rendering;

/// <summary>
/// The material of a fence: the blurred wallpaper at its place on the screen under the theme's surface, with a
/// barely visible grain that hides banding, as in Windows' own acrylic. Has to keep up with a fence that is
/// being dragged, so it enlarges the small wallpaper by itself: four pixels at a time, in sixteenths of a
/// brightness level.
/// </summary>
internal static class Glass
{
    private const int Scale = WallpaperImage.Scale, GrainSize = 64, GrainLevels = 3;

    /// <summary>Two neighbouring pixels each. The same for every fence, fixed to the screen.</summary>
    private static readonly Vector128<short>[] s_grain = MakeGrain();

    private static Vector128<short>[] MakeGrain()
    {
        var rng = new Random(7);
        short Next() => (short)rng.Next(-GrainLevels * 16, GrainLevels * 16 + 1);
        var grain = new Vector128<short>[GrainSize * GrainSize / 2];
        for (int i = 0; i < grain.Length; i++)
        {
            short a = Next(), b = Next();
            grain[i] = Vector128.Create(a, a, a, 0, b, b, b, 0);
        }
        return grain;
    }

    /// <param name="at">Where to paint on the canvas.</param>
    /// <param name="screenX">Where that is on the screen.</param>
    public static void Paint(Canvas canvas, RectI at, int screenX, int screenY, WallpaperImage wall, Theme theme, float opacity)
    {
        // The nearest wallpaper pixels are 4 screen pixels apart, with their centres between the 2nd and the 3rd.
        int left = screenX - wall.Virtual.X - Scale / 2, top = screenY - wall.Virtual.Y - Scale / 2;
        int firstColumn = left >> 2, skip = left & 3, columns = (at.W + skip + 3) / Scale;
        var upper = new Vector128<short>[columns + 1];
        var lower = new Vector128<short>[columns + 1];
        var line = new uint[columns * Scale];
        int row = int.MinValue;

        var near = Vector128.Create(1, 1, 1, 1, 3, 3, 3, 3); // eighths of the way to the next wallpaper pixel
        var far = Vector128.Create(5, 5, 5, 5, 7, 7, 7, 7);
        var most = Vector128.Create((short)MathF.Round(255 * 16 * opacity));
        var half = Vector128.Create((short)8);
        short strength = (short)MathF.Round(opacity * 8);
        for (int y = 0; y < at.H; y++)
        {
            int from = (top + y) >> 2;
            if (from != row)
            {
                if (from == row + 1) (upper, lower) = (lower, upper); else Tint(from, upper);
                Tint(from + 1, lower);
                row = from;
            }
            short down = (short)(((top + y) & 3) * 2 + 1), up = (short)(8 - down);
            int grainRow = (top + y & GrainSize - 1) * (GrainSize / 2);
            var a = upper[0] * up + lower[0] * down >> 3;
            for (int c = 0; c < columns; c++)
            {
                var b = upper[c + 1] * up + lower[c + 1] * down >> 3;
                var step = b - a;
                int g = grainRow + ((firstColumn + c) * 2 & GrainSize / 2 - 1);
                var p = a + (step * near >> 3) + (s_grain[g] * strength >> 3);
                var q = a + (step * far >> 3) + (s_grain[g + 1] * strength >> 3);
                p = Vector128.Min(Vector128.Max(p, Vector128<short>.Zero), most) + half >> 4;
                q = Vector128.Min(Vector128.Max(q, Vector128<short>.Zero), most) + half >> 4;
                Vector128.Narrow(p.AsUInt16(), q.AsUInt16()).AsUInt32().CopyTo(line, c * Scale);
                a = b;
            }
            line.AsSpan(skip, at.W).CopyTo(canvas.Row(at.Y + y)[at.X..]);
        }

        // One row of wallpaper pixels with the surface over them; beyond the edge the last one goes on.
        void Tint(int wallRow, Vector128<short>[] to)
        {
            var pixels = wall.Pixels.AsSpan(Math.Clamp(wallRow, 0, wall.Height - 1) * wall.Width, wall.Width);
            float cover = theme.SurfaceOpacity, scale = 16 * opacity;
            var keep = Vector128.Create(1 - cover, 1 - cover, 1 - cover, 1) * scale;
            var add = Vector128.Create(theme.Surface.B, theme.Surface.G, theme.Surface.R, 0) * (255 * cover * scale) + Vector128.Create(0.5f);
            for (int i = 0; i < to.Length; i++)
            {
                uint p = pixels[Math.Clamp(firstColumn + i, 0, wall.Width - 1)] | 0xFF000000;
                var channels = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(p).AsByte())).AsInt32();
                var v = Vector128.ConvertToInt32(Vector128.ConvertToSingle(channels) * keep + add);
                to[i] = Vector128.Narrow(v, v);
            }
        }
    }

    /// <summary>Makes the corners round.</summary>
    public static void Round(Canvas canvas, RectI at, int radius)
    {
        for (int y = 0; y < radius; y++)
            for (int x = 0; x < radius; x++)
            {
                float dx = radius - x - 0.5f, dy = radius - y - 0.5f, inside = radius - MathF.Sqrt(dx * dx + dy * dy) + 0.5f;
                if (inside >= 1) break; // so is the rest of the row
                uint part = (uint)MathF.Round(MathF.Max(0, inside) * 256);
                foreach (int row in (ReadOnlySpan<int>)[at.Y + y, at.Bottom - 1 - y])
                    foreach (int column in (ReadOnlySpan<int>)[at.X + x, at.Right - 1 - x])
                    {
                        ref uint p = ref canvas.Row(row)[column];
                        p = (p & 0xFF00FF) * part >> 8 & 0xFF00FF | (p >> 8 & 0xFF00FF) * part & 0xFF00FF00;
                    }
            }
    }
}
