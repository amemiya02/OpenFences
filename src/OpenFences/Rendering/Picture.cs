using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace OpenFences.Rendering;

/// <summary>Premultiplied BGRA pixels, top-down.</summary>
public sealed record Picture(int Width, int Height, byte[] Bgra)
{
    public ReadOnlySpan<uint> Row(int y) => MemoryMarshal.Cast<byte, uint>(Bgra.AsSpan(y * Width * 4, Width * 4));

    /// <summary>Scaled so that the longer side is <paramref name="size"/>, keeping the shape.</summary>
    public Picture FitTo(int size)
    {
        int longer = Math.Max(Width, Height);
        if (longer == size || longer == 0) return this;
        int w = Math.Max(1, (int)MathF.Round(Width * size / (float)longer)), h = Math.Max(1, (int)MathF.Round(Height * size / (float)longer));
        var to = new Picture(w, h, new byte[w * h * 4]);
        // Averages the source pixels a target pixel covers, or interpolates when it is enlarged.
        float sx = Width / (float)w, sy = Height / (float)h, rx = MathF.Max(1, sx) / 2, ry = MathF.Max(1, sy) / 2;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float cx = (x + 0.5f) * sx - 0.5f, cy = (y + 0.5f) * sy - 0.5f, weights = 0;
                var sum = Vector128<float>.Zero;
                for (int j = (int)MathF.Ceiling(cy - ry - 0.5f); j <= cy + ry + 0.5f; j++)
                    for (int i = (int)MathF.Ceiling(cx - rx - 0.5f); i <= cx + rx + 0.5f; i++)
                    {
                        float weight = MathF.Max(0, rx + 0.5f - MathF.Abs(i - cx)) * MathF.Max(0, ry + 0.5f - MathF.Abs(j - cy));
                        if (weight <= 0) continue;
                        uint p = Row(Math.Clamp(j, 0, Height - 1))[Math.Clamp(i, 0, Width - 1)];
                        sum += Vector128.Create((float)(p & 255), p >> 8 & 255, p >> 16 & 255, p >> 24) * weight;
                        weights += weight;
                    }
                sum /= Vector128.Create(weights);
                for (int c = 0; c < 4; c++) to.Bgra[(y * w + x) * 4 + c] = (byte)(sum[c] + 0.5f);
            }
        return to;
    }
}
