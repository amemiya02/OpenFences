using System.Runtime.InteropServices;
using OpenFences.Core;
using OpenFences.Interop;
using Vortice.WIC;

namespace OpenFences.Rendering;

/// <summary>Blurred, downscaled image of the whole virtual screen's wallpaper (premultiplied BGRA).</summary>
public sealed record WallpaperImage(int Width, int Height, uint[] Pixels, RectI Virtual)
{
    /// <summary>One of its pixels is so many on the screen, in both directions.</summary>
    public const int Scale = 4;
}

/// <summary>
/// Reproduces what Explorer paints behind the icons (per-monitor wallpaper, fit mode and
/// background colour) at 1/<see cref="Scale"/> resolution, then blurs it. Fences sample this
/// image as their backdrop, giving a true "acrylic over wallpaper" look that is fully opaque —
/// which is also what guarantees parked desktop icons can never bleed through a fence.
/// </summary>
public static unsafe class WallpaperComposer
{
    private const int Scale = WallpaperImage.Scale;
    public const int BlurRadius = 10; // ×Scale ≈ 40 device px; three passes ≈ Gaussian

    public static Task<WallpaperImage> ComposeAsync()
    {
        var tcs = new TaskCompletionSource<WallpaperImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { tcs.SetResult(Compose()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }) { IsBackground = true, Name = "OpenFences.Wallpaper", Priority = ThreadPriority.BelowNormal };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    private static WallpaperImage Compose()
    {
        var vs = Native.VirtualScreen();
        var virt = new RectI(vs.Left, vs.Top, vs.Width, vs.Height);
        int w = Math.Max(1, virt.W / Scale), h = Math.Max(1, virt.H / Scale);
        var px = new uint[w * h];

        var dw = ComHelper.Create<IDesktopWallpaper>(ShellGuids.CLSID_DesktopWallpaper);
        using var wic = new IWICImagingFactory();
        try
        {
            dw.GetBackgroundColor(out uint bgr);
            uint bg = 0xFF000000 | (bgr & 0xFF) << 16 | (bgr & 0xFF00) | (bgr >> 16 & 0xFF);
            px.AsSpan().Fill(bg);
            dw.GetPosition(out int posRaw);
            var pos = (WallpaperPosition)posRaw;

            dw.GetMonitorDevicePathCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (dw.GetMonitorDevicePathAt(i, out nint idPtr) < 0) continue;
                string? id = Native.TakeCoTaskString(idPtr);
                if (id is null) continue;
                RECT mr; string? path;
                fixed (char* pid = id)
                {
                    if (dw.GetMonitorRECT(pid, out mr) < 0) continue;
                    path = dw.GetWallpaper(pid, out nint wp) >= 0 ? Native.TakeCoTaskString(wp) : null;
                }
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) path = TranscodedWallpaper();
                // OPENFENCES_WALLPAPER=<image>: developer aid, renders against a known wallpaper
                // (documentation screenshots must not show the developer's own desktop).
                if (Environment.GetEnvironmentVariable("OPENFENCES_WALLPAPER") is { Length: > 0 } demo && File.Exists(demo))
                {
                    path = demo;
                    pos = WallpaperPosition.Fill;
                }
                if (path is null) continue;

                var monitor = new RectF((mr.Left - virt.X) / (float)Scale, (mr.Top - virt.Y) / (float)Scale, mr.Width / (float)Scale, mr.Height / (float)Scale);
                var target = pos == WallpaperPosition.Span ? new RectF(0, 0, w, h) : monitor;
                DrawImage(wic, path, pos, target, monitor, px, w, h);
                if (pos == WallpaperPosition.Span) break;
            }
        }
        finally { ComHelper.Dispose(dw); }

        BoxBlur.Blur(px, w, h, BlurRadius);
        return new WallpaperImage(w, h, px, virt);
    }

    private static string? TranscodedWallpaper()
    {
        string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
        return File.Exists(p) ? p : null;
    }

    private static void DrawImage(IWICImagingFactory wic, string path, WallpaperPosition pos, RectF target, RectF clip, uint[] dst, int dw, int dh)
    {
        using var decoder = wic.CreateDecoderFromFileName(path, FileAccess.Read, DecodeOptions.CacheOnDemand);
        using var frame = decoder.GetFrame(0);
        frame.GetSize(out uint iw, out uint ih);

        // Center/Tile draw at native size, which at our scale is 1/Scale.
        float nativeW = iw / (float)Scale, nativeH = ih / (float)Scale;
        var dest = WallpaperMath.Place(pos, pos is WallpaperPosition.Center or WallpaperPosition.Tile ? nativeW : iw,
                                            pos is WallpaperPosition.Center or WallpaperPosition.Tile ? nativeH : ih, target);
        int sw = Math.Max(1, (int)MathF.Round(dest.W)), sh = Math.Max(1, (int)MathF.Round(dest.H));

        using var conv = wic.CreateFormatConverter();
        conv.Initialize(frame, PixelFormat.Format32bppPBGRA, BitmapDitherType.None, null, 0, BitmapPaletteType.Custom);
        using var scaler = wic.CreateBitmapScaler();
        scaler.Initialize(conv, (uint)sw, (uint)sh, BitmapInterpolationMode.Fant);
        var img = new uint[sw * sh];
        fixed (uint* p = img) scaler.CopyPixels(new Vortice.Mathematics.RectI(0, 0, sw, sh), (uint)(sw * 4), (uint)(img.Length * 4), (nint)p);

        if (pos == WallpaperPosition.Tile)
        {
            for (float ty = clip.Y; ty < clip.Bottom; ty += sh)
                for (float tx = clip.X; tx < clip.Right; tx += sw)
                    Blit(img, sw, sh, (int)tx, (int)ty, clip, dst, dw, dh);
        }
        else Blit(img, sw, sh, (int)MathF.Round(dest.X), (int)MathF.Round(dest.Y), clip, dst, dw, dh);
    }

    private static void Blit(uint[] src, int sw, int sh, int ox, int oy, RectF clip, uint[] dst, int dw, int dh)
    {
        int x0 = Math.Max(ox, (int)clip.X), y0 = Math.Max(oy, (int)clip.Y);
        int x1 = Math.Min(Math.Min(ox + sw, (int)MathF.Ceiling(clip.Right)), dw);
        int y1 = Math.Min(Math.Min(oy + sh, (int)MathF.Ceiling(clip.Bottom)), dh);
        for (int y = y0; y < y1; y++)
        {
            var s = src.AsSpan((y - oy) * sw + (x0 - ox), Math.Max(0, x1 - x0));
            var d = dst.AsSpan(y * dw + x0, s.Length);
            // Wallpapers are opaque; force alpha so PNGs with transparency composite over the colour.
            for (int i = 0; i < s.Length; i++)
            {
                uint c = s[i]; uint a = c >> 24;
                d[i] = a == 255 ? c : Over(c, d[i]);
            }
        }
    }

    private static uint Over(uint src, uint dst)
    {
        uint a = src >> 24, ia = 255 - a;
        uint b = (src & 0xFF) + ((dst & 0xFF) * ia / 255);
        uint g = ((src >> 8) & 0xFF) + (((dst >> 8) & 0xFF) * ia / 255);
        uint r = ((src >> 16) & 0xFF) + (((dst >> 16) & 0xFF) * ia / 255);
        return 0xFF000000 | Math.Min(r, 255) << 16 | Math.Min(g, 255) << 8 | Math.Min(b, 255);
    }
}
