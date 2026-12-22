using System.Numerics;
using OpenFences.Interop;
using OpenFences.Shell;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;
using DWFactoryType = Vortice.DirectWrite.FactoryType;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace OpenFences.Rendering;

public enum TextKind { Label, Title, Glyph }

/// <summary>
/// One Direct2D DC render target shared by every fence. Fences render sequentially on the UI
/// thread, rebinding the target to their own DIB, so all device resources — icon bitmaps,
/// wallpaper backdrop, brushes, text formats — exist exactly once regardless of fence count.
/// </summary>
public sealed class Renderer : IDisposable
{
    internal sealed class IconKeyComparer : IEqualityComparer<(string Key, int Size)>
    {
        public static readonly IconKeyComparer Instance = new();
        public bool Equals((string Key, int Size) x, (string Key, int Size) y) =>
            x.Size == y.Size && string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Key, int Size) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key), obj.Size);
    }

    private readonly ID2D1Factory _d2d = D2D1.D2D1CreateFactory<ID2D1Factory>(D2DFactoryType.SingleThreaded);
    private readonly IDWriteFactory _dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>(DWFactoryType.Shared);
    private readonly Dictionary<(TextKind, int), IDWriteTextFormat> _formats = [];
    private readonly Dictionary<(string, int), IconPixels> _iconPixels = new(IconKeyComparer.Instance);
    private readonly Dictionary<(string, int), ID2D1Bitmap> _icons = new(IconKeyComparer.Instance);
    private readonly string _textFamily, _glyphFamily;

    private ID2D1DCRenderTarget? _rt;
    private ID2D1SolidColorBrush? _brush;
    private ID2D1BitmapBrush? _wallBrush, _noiseBrush;
    private WallpaperImage? _wallpaper;

    public Theme Theme { get; set; } = Theme.Current();
    public WallpaperImage? Wallpaper => _wallpaper;

    public Renderer()
    {
        using var fonts = _dwrite.GetSystemFontCollection(false);
        _textFamily = Has(fonts, "Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
        _glyphFamily = Has(fonts, "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    }

    private static bool Has(IDWriteFontCollection c, string name) => c.FindFamilyName(name, out _);

    public ID2D1DCRenderTarget Target => _rt ??= CreateTarget();

    private ID2D1DCRenderTarget CreateTarget()
    {
        // Software rasterisation is the default on purpose (measured with --bench): fences are small
        // surfaces that must be read back to a DIB for UpdateLayeredWindow, so a GPU target pays a
        // synchronous GPU→CPU copy every frame and keeps a D3D device (~45 MB private) alive.
        // Software: ~2× faster p50, ~14× better p99, ~1/3 of the memory, zero idle CPU.
        var type = Environment.GetEnvironmentVariable("OPENFENCES_RENDER") == "hardware" ? RenderTargetType.Default : RenderTargetType.Software;
        var props = new RenderTargetProperties(type,
            new PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96, 96,
            RenderTargetUsage.None, FeatureLevel.Default);
        var rt = _d2d.CreateDCRenderTarget(props);
        rt.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale; // layered surfaces can't use ClearType
        return rt;
    }

    public ID2D1SolidColorBrush Brush(Color4 c)
    {
        _brush ??= Target.CreateSolidColorBrush(c);
        _brush.Color = c;
        return _brush;
    }

    public IDWriteTextFormat Format(TextKind kind, float px)
    {
        int key = (int)MathF.Round(px * 4);
        if (_formats.TryGetValue((kind, key), out var f)) return f;
        f = kind switch
        {
            TextKind.Title => _dwrite.CreateTextFormat(_textFamily, null, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, px, ""),
            TextKind.Glyph => _dwrite.CreateTextFormat(_glyphFamily, null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, px, ""),
            _ => _dwrite.CreateTextFormat(_textFamily, null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, px, ""),
        };
        f.TextAlignment = kind == TextKind.Title ? TextAlignment.Leading : TextAlignment.Center;
        f.ParagraphAlignment = kind == TextKind.Label ? ParagraphAlignment.Near : ParagraphAlignment.Center;
        f.WordWrapping = kind == TextKind.Label ? WordWrapping.EmergencyBreak : WordWrapping.NoWrap;
        using var sign = _dwrite.CreateEllipsisTrimmingSign(f);
        f.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, sign);
        _formats[(kind, key)] = f;
        return f;
    }

    public IDWriteTextLayout Layout(string text, TextKind kind, float px, float maxW, float maxH) =>
        _dwrite.CreateTextLayout(text, Format(kind, px), maxW, maxH);

    // ---- wallpaper backdrop ------------------------------------------------------------

    public void SetWallpaper(WallpaperImage img)
    {
        _wallpaper = img;
        _wallBrush?.Dispose();
        _wallBrush = null;
    }

    /// <summary>Brush that paints the blurred wallpaper aligned to the screen for a surface at <paramref name="screenX"/>/<paramref name="screenY"/>.</summary>
    public unsafe ID2D1BitmapBrush? WallpaperBrush(int screenX, int screenY)
    {
        if (_wallpaper is null) return null;
        if (_wallBrush is null)
        {
            var wp = _wallpaper;
            ID2D1Bitmap bmp;
            fixed (uint* p = wp.Pixels)
                bmp = Target.CreateBitmap(new SizeI(wp.Width, wp.Height), (nint)p, (uint)(wp.Width * 4),
                    new BitmapProperties(new PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied)));
            _wallBrush = Target.CreateBitmapBrush(bmp, new BitmapBrushProperties(ExtendMode.Clamp, ExtendMode.Clamp, BitmapInterpolationMode.Linear), null);
            bmp.Dispose();
        }
        var w = _wallpaper;
        _wallBrush.Transform = Matrix3x2.CreateScale(w.Scale) * Matrix3x2.CreateTranslation(w.Virtual.X - screenX, w.Virtual.Y - screenY);
        return _wallBrush;
    }

    /// <summary>Subtle luminosity noise layer (Fluent acrylic texture).</summary>
    public unsafe ID2D1BitmapBrush NoiseBrush()
    {
        if (_noiseBrush is not null) return _noiseBrush;
        const int n = 64;
        var px = new uint[n * n];
        var rng = new Random(7);
        for (int i = 0; i < px.Length; i++)
        {
            uint a = (uint)rng.Next(0, 10); // ≤ 4% alpha, premultiplied white
            px[i] = a << 24 | a << 16 | a << 8 | a;
        }
        ID2D1Bitmap bmp;
        fixed (uint* p = px)
            bmp = Target.CreateBitmap(new SizeI(n, n), (nint)p, n * 4,
                new BitmapProperties(new PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied)));
        _noiseBrush = Target.CreateBitmapBrush(bmp, new BitmapBrushProperties(ExtendMode.Wrap, ExtendMode.Wrap, BitmapInterpolationMode.NearestNeighbor), null);
        bmp.Dispose();
        return _noiseBrush;
    }

    // ---- icons -------------------------------------------------------------------------

    public bool HasIcon(string key, int size) => _iconPixels.ContainsKey((key, size));

    public void AddIcon(string key, int size, IconPixels px)
    {
        _iconPixels[(key, size)] = px;
        if (_icons.Remove((key, size), out var old)) old.Dispose();
    }

    /// <summary>Decoded icons whose key passes <paramref name="keep"/> (for the on-disk icon cache).</summary>
    public List<(string Name, int Size, IconPixels Px)> IconPixels(Func<string, bool> keep) =>
        _iconPixels.Where(kv => keep(kv.Key.Item1)).Select(kv => (kv.Key.Item1, kv.Key.Item2, kv.Value)).ToList();

    public void ForgetIcon(string key) => ForgetIcons(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>In every size.</summary>
    public void ForgetIcons(Func<string, bool> keys)
    {
        foreach (var k in _iconPixels.Keys.Where(k => keys(k.Item1)).ToList()) RemoveIcon(k.Item1, k.Item2);
    }

    /// <summary>Frees the pixels and the bitmap.</summary>
    public void RemoveIcon(string key, int size)
    {
        _iconPixels.Remove((key, size));
        if (_icons.Remove((key, size), out var b)) b.Dispose();
    }

    /// <summary>Drops all cached icon pixels and bitmaps so every visible icon is re-extracted fresh.</summary>
    public void ForgetAllIcons()
    {
        foreach (var b in _icons.Values) b.Dispose();
        _icons.Clear();
        _iconPixels.Clear();
    }

    public unsafe ID2D1Bitmap? Icon(string key, int size)
    {
        if (_icons.TryGetValue((key, size), out var bmp)) return bmp;
        if (!_iconPixels.TryGetValue((key, size), out var px)) return null;
        fixed (byte* p = px.Bgra)
            bmp = Target.CreateBitmap(new SizeI(px.Width, px.Height), (nint)p, (uint)(px.Width * 4),
                new BitmapProperties(new PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied)));
        _icons[(key, size)] = bmp;
        return bmp;
    }

    /// <summary>Drops every device-dependent resource (D2DERR_RECREATE_TARGET / theme change). CPU copies survive.</summary>
    public void ResetDevice()
    {
        foreach (var b in _icons.Values) b.Dispose();
        _icons.Clear();
        _wallBrush?.Dispose(); _wallBrush = null;
        _noiseBrush?.Dispose(); _noiseBrush = null;
        _brush?.Dispose(); _brush = null;
        _rt?.Dispose(); _rt = null;
    }

    public void Dispose()
    {
        ResetDevice();
        foreach (var f in _formats.Values) f.Dispose();
        _dwrite.Dispose();
        _d2d.Dispose();
    }
}

/// <summary>A 32bpp premultiplied DIB + memory DC that a fence renders into and hands to UpdateLayeredWindow.</summary>
public sealed unsafe class LayeredSurface : IDisposable
{
    public nint Dc { get; private set; }
    private nint _bmp, _old, _bits;

    /// <summary>Developer aid: writes the last frame as raw "W H\n" + BGRA bytes (see OPENFENCES_DUMP).</summary>
    public void Dump(string path)
    {
        using var fs = File.Create(path);
        fs.Write(System.Text.Encoding.ASCII.GetBytes($"{Width} {Height}\n"));
        fs.Write(new ReadOnlySpan<byte>((void*)_bits, Width * Height * 4));
    }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public void EnsureSize(int w, int h)
    {
        if (w == Width && h == Height && Dc != 0) return;
        Free();
        Width = Math.Max(1, w); Height = Math.Max(1, h);
        var bih = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = Width, biHeight = -Height,
            biPlanes = 1, biBitCount = 32, biCompression = 0,
        };
        nint screen = Native.GetDC(0);
        Dc = Native.CreateCompatibleDC(screen);
        _bmp = Native.CreateDIBSection(screen, &bih, 0, out _bits, 0, 0);
        Native.ReleaseDC(0, screen);
        _old = Native.SelectObject(Dc, _bmp);
    }

    public void Present(nint hwnd, byte opacity = 255)
    {
        var size = new SIZE(Width, Height);
        var src = new POINT(0, 0);
        var blend = new BLENDFUNCTION { BlendOp = Native.AC_SRC_OVER, SourceConstantAlpha = opacity, AlphaFormat = Native.AC_SRC_ALPHA };
        Native.UpdateLayeredWindow(hwnd, 0, null, &size, Dc, &src, 0, &blend, Native.ULW_ALPHA);
    }

    private void Free()
    {
        if (Dc != 0) { Native.SelectObject(Dc, _old); Native.DeleteDC(Dc); Dc = 0; }
        if (_bmp != 0) { Native.DeleteObject(_bmp); _bmp = 0; }
    }

    public void Dispose() => Free();
}
