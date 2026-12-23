using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenFences.Core;
using OpenFences.Interop;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;
using DWFactoryType = Vortice.DirectWrite.FactoryType;
using AlphaMode = Vortice.DCommon.AlphaMode;
using RectI = OpenFences.Core.RectI;
using Rect = Vortice.Mathematics.Rect;

namespace OpenFences.Rendering;

public enum TileKind { Label, Title, Note, Button, Glyph, Fill, Ring }

/// <summary>A small part of a fence that looks the same in every frame: a piece of text, a symbol, a rounded shape.</summary>
/// <param name="Size">Of the text; the radius of a shape. The line of a <see cref="TileKind.Ring"/> is a quarter of it wide.</param>
/// <param name="Halo">Behind the letters; null = none.</param>
public readonly record struct TileKey(TileKind Kind, int Width, int Height, float Size, Color4 Color, Color4? Halo = null, string? Text = null);

/// <param name="X">Where the picture is in its tile: empty borders aren't kept.</param>
public sealed record Tile(Picture Picture, int X, int Y);

/// <summary>What is behind a fence's items, and the text colour that can be read on it.</summary>
public readonly record struct Backdrop(Canvas Picture, Theme.Ink Ink);

/// <summary>
/// Makes the pieces that fences are put together from, with Direct2D and DirectWrite. Each is drawn once and
/// kept, so that a frame only has to copy them (see <see cref="Canvas"/>). One instance for all fences.
/// </summary>
public sealed class Renderer : IDisposable
{
    private const int MaxTileBytes = 8 << 20;
    private const int SheetWidth = 1024;

    private readonly ID2D1Factory _d2d = D2D1.D2D1CreateFactory<ID2D1Factory>(D2DFactoryType.SingleThreaded);
    private readonly IDWriteFactory _dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>(DWFactoryType.Shared);
    private readonly Dictionary<(TileKind, float), IDWriteTextFormat> _formats = [];
    private readonly string _textFamily, _glyphFamily;
    private readonly Canvas _sheet = new(), _back = new();

    private readonly Dictionary<TileKey, (Tile Tile, long Used)> _tiles = [];
    private int _tileBytes;
    private long _clock;

    private ID2D1DCRenderTarget? _target;
    private ID2D1SolidColorBrush? _brush;
    private WallpaperImage? _wallpaper;
    private (RectI Body, int Shown, uint Dpi, Theme Theme, float Opacity, float Resting, bool Marked) _backdropKey;
    private Backdrop _backdrop;
    private (uint Dpi, Theme Theme, float Opacity, bool Marked) _frameKey;
    private Picture? _frame;

    public Theme Theme { get; set; } = Theme.Current();

    public WallpaperImage? Wallpaper
    {
        get => _wallpaper;
        set { _wallpaper = value; _backdropKey = default; }
    }

    public Renderer()
    {
        using var fonts = _dwrite.GetSystemFontCollection(false);
        _textFamily = Has(fonts, "Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
        _glyphFamily = Has(fonts, "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    }

    private static bool Has(IDWriteFontCollection c, string name) => c.FindFamilyName(name, out _);

    // ---- tiles ------------------------------------------------------------------------------

    public Tile this[TileKey key]
    {
        get
        {
            if (!_tiles.ContainsKey(key)) Make([key]);
            return _tiles[key].Tile;
        }
    }

    /// <summary>Draws the missing ones in one go: starting Direct2D takes much longer than drawing a label.</summary>
    public void Make(IEnumerable<TileKey> keys)
    {
        _clock++;
        var missing = new List<TileKey>();
        foreach (var k in keys)
        {
            ref var known = ref CollectionsMarshal.GetValueRefOrNullRef(_tiles, k);
            if (!Unsafe.IsNullRef(ref known)) known.Used = _clock;
            else if (!missing.Contains(k)) missing.Add(k);
        }
        if (missing.Count == 0) return;
        // Rows on a sheet, with a pixel between them.
        var at = new List<(int X, int Y)>(missing.Count);
        int width = Math.Max(SheetWidth, missing.Max(k => k.Width) + 2), x = 0, y = 0, rowHeight = 0;
        foreach (var k in missing)
        {
            if (x + k.Width + 1 > width) { x = 0; y += rowHeight; rowHeight = 0; }
            at.Add((x, y));
            x += k.Width + 1;
            rowHeight = Math.Max(rowHeight, k.Height + 1);
        }
        Draw(width, y + rowHeight, rt =>
        {
            for (int i = 0; i < missing.Count; i++)
            {
                rt.Transform = Matrix3x2.CreateTranslation(at[i].X, at[i].Y);
                rt.PushAxisAlignedClip(new RawRectF(0, 0, missing[i].Width, missing[i].Height), AntialiasMode.Aliased);
                DrawTile(rt, missing[i]);
                rt.PopAxisAlignedClip();
            }
        });
        for (int i = 0; i < missing.Count; i++)
        {
            var tile = Cut(new RectI(at[i].X, at[i].Y, missing[i].Width, missing[i].Height));
            _tiles[missing[i]] = (tile, _clock);
            _tileBytes += tile.Picture.Bgra.Length;
        }
        if (_tileBytes > MaxTileBytes) Trim();
    }

    /// <summary>Draws these without keeping them: loads the fonts. Any thread, as long as it is the only one.</summary>
    public void WarmUp(IEnumerable<TileKey> keys) => Draw(SheetWidth, 128, rt => { foreach (var k in keys) DrawTile(rt, k); });

    /// <summary>Throws away the half that hasn't been used for longest; never what the current frame needs.</summary>
    private void Trim()
    {
        foreach (var (key, t) in _tiles.OrderBy(t => t.Value.Used).ToList())
        {
            if (_tileBytes <= MaxTileBytes / 2 || t.Used == _clock) break;
            _tiles.Remove(key);
            _tileBytes -= t.Tile.Picture.Bgra.Length;
        }
    }

    /// <summary>A part of the sheet without its empty border.</summary>
    private Tile Cut(RectI r)
    {
        int left = r.W, right = 0, top = r.H, bottom = 0;
        for (int y = 0; y < r.H; y++)
        {
            var row = _sheet.Row(r.Y + y).Slice(r.X, r.W);
            int first = row.IndexOfAnyExcept(0u);
            if (first < 0) continue;
            left = Math.Min(left, first);
            right = Math.Max(right, row.LastIndexOfAnyExcept(0u) + 1);
            top = Math.Min(top, y);
            bottom = y + 1;
        }
        return bottom == 0 ? new Tile(new Picture(0, 0, []), 0, 0) : new Tile(Read(new RectI(r.X + left, r.Y + top, right - left, bottom - top)), left, top);
    }

    private Picture Read(RectI r)
    {
        var p = new Picture(r.W, r.H, new byte[r.W * r.H * 4]);
        for (int y = 0; y < r.H; y++)
            MemoryMarshal.AsBytes(_sheet.Row(r.Y + y).Slice(r.X, r.W)).CopyTo(p.Bgra.AsSpan(y * r.W * 4));
        return p;
    }

    private void DrawTile(ID2D1RenderTarget rt, TileKey k)
    {
        if (k.Kind is TileKind.Fill or TileKind.Ring)
        {
            float line = k.Kind == TileKind.Ring ? MathF.Max(1, k.Size / 4) : 0;
            var shape = Rounded(line / 2, line / 2, k.Width - line, k.Height - line, k.Size - line / 2);
            if (line == 0) rt.FillRoundedRectangle(ref shape, Brush(k.Color));
            else rt.DrawRoundedRectangle(shape, Brush(k.Color), line);
            return;
        }
        // Room for the halo on every side.
        using var text = _dwrite.CreateTextLayout(k.Text!, Format(k.Kind, k.Size), k.Width - 2 * HaloRoom, k.Height - 2 * HaloRoom);
        if (k.Halo is { } halo)
        {
            float step = MathF.Max(1, k.Size / 12);
            var soft = Brush(halo.WithAlpha(0.22f));
            for (int i = 0; i < 8; i++)
            {
                var (sin, cos) = MathF.SinCos(i * MathF.PI / 4);
                rt.DrawTextLayout(new Vector2(HaloRoom + cos * step, HaloRoom + sin * step), text, soft);
            }
            rt.DrawTextLayout(new Vector2(HaloRoom, HaloRoom + step), text, Brush(halo.WithAlpha(0.6f)));
        }
        rt.DrawTextLayout(new Vector2(HaloRoom, HaloRoom), text, Brush(k.Color));
    }

    /// <summary>Text tiles are larger than their text by this much on each side.</summary>
    public const int HaloRoom = 4;

    private IDWriteTextFormat Format(TileKind kind, float size)
    {
        if (_formats.TryGetValue((kind, size), out var f)) return f;
        f = _dwrite.CreateTextFormat(kind == TileKind.Glyph ? _glyphFamily : _textFamily, null,
            kind == TileKind.Title ? FontWeight.SemiBold : FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, size, "");
        f.TextAlignment = kind == TileKind.Title ? TextAlignment.Leading : TextAlignment.Center;
        f.ParagraphAlignment = kind is TileKind.Label or TileKind.Note ? ParagraphAlignment.Near : ParagraphAlignment.Center;
        f.WordWrapping = kind switch { TileKind.Label => WordWrapping.EmergencyBreak, TileKind.Note => WordWrapping.Wrap, _ => WordWrapping.NoWrap };
        if (kind is TileKind.Label or TileKind.Note) f.SetLineSpacing(LineSpacingMethod.Uniform, size * 4 / 3, size);
        using var sign = _dwrite.CreateEllipsisTrimmingSign(f);
        f.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, sign);
        _formats[(kind, size)] = f;
        return f;
    }

    /// <summary>How wide this text is, up to <paramref name="max"/>.</summary>
    public int Measure(TileKind kind, float size, string text, int max)
    {
        using var layout = _dwrite.CreateTextLayout(text, Format(kind, size), max, 1000);
        return (int)MathF.Ceiling(layout.Metrics.WidthIncludingTrailingWhitespace);
    }

    // ---- the background of a fence --------------------------------------------------------------

    /// <summary>
    /// Shadow, <see cref="Glass"/> and an outline. The one that was asked for last is kept, which is the fence
    /// the mouse is in.
    /// </summary>
    /// <param name="body">On the screen.</param>
    /// <param name="shown">Height that can be seen now.</param>
    /// <param name="opacity">Even at 0 a faint rest stays, or clicks would go through the window.</param>
    /// <param name="resting">The opacity while the mouse is elsewhere. It decides the text colour, which must not change under the mouse.</param>
    /// <param name="marked">Files can be dropped here.</param>
    public Backdrop Backdrop(RectI body, int shown, FenceMetrics m, Theme theme, float opacity, float resting, bool marked)
    {
        opacity = MathF.Max(opacity, theme.HighContrast ? 1f : 0.02f);
        var key = (body, shown, m.Dpi, theme, opacity, resting, marked);
        if (_backdropKey == key) return _backdrop;
        _backdropKey = default; // should painting fail half-way

        int margin = m.Shadow;
        var all = new RectI(0, 0, body.W + 2 * margin, shown + 2 * margin);
        var inner = new RectI(margin, margin, body.W, shown);
        _back.Resize(all.W, all.H);
        for (int y = 0; y < all.H; y++) _back.Row(y).Clear();
        if (theme.HighContrast || _wallpaper is null) _back.Fill(inner, theme.Surface.WithAlpha(opacity).Pixel(), all);
        else Glass.Paint(_back, inner, body.X, body.Y, _wallpaper, theme, opacity);
        Glass.Round(_back, inner, m.Radius);
        _back.BlendFrame(Frame(m, theme, opacity, marked));

        _backdropKey = key;
        return _backdrop = new Backdrop(_back, InkFor(body with { H = shown }, theme, resting));
    }

    /// <summary>Shadow and outline of a fence that is as small as possible: larger ones have longer sides.</summary>
    private Picture Frame(FenceMetrics m, Theme theme, float opacity, bool marked)
    {
        var key = (m.Dpi, theme, opacity, marked);
        if (_frame is not null && _frameKey == key) return _frame;
        int margin = m.Shadow, body = 2 * m.Radius + 1, size = body + 2 * margin;
        Draw(size, size, rt =>
        {
            for (int i = 1; i <= margin; i++) // soft enough, and much cheaper than a blur
            {
                float fade = 1 - (i - 1) / (float)margin;
                rt.DrawRoundedRectangle(Rounded(margin - i + 0.5f, margin - i + 0.5f, body + 2 * i - 1, body + 2 * i - 1, m.Radius + i),
                    Brush(theme.Shadow.WithAlpha(theme.Shadow.A * fade * fade * 0.5f * opacity)), 1f);
            }
            float line = marked || theme.HighContrast ? m.Px(2) : 1;
            rt.DrawRoundedRectangle(Rounded(margin + line / 2, margin + line / 2, body - line, body - line, m.Radius - line / 2),
                Brush(marked ? theme.Accent : theme.Stroke.WithAlpha(theme.Stroke.A * MathF.Max(opacity, 0.5f))), line);
        });
        _frameKey = key;
        return _frame = Read(new RectI(0, 0, size, size));
    }

    /// <summary>The text colour for this place on the wallpaper.</summary>
    public Theme.Ink InkFor(RectI body, Theme theme, float opacity)
    {
        float cover = theme.HighContrast ? 1 : theme.SurfaceOpacity * opacity, darkest = 1, brightest = 0;
        void Look(Color4 behind)
        {
            float Mix(float back, float front) => back + (front - back) * cover;
            float l = Theme.Luminance(new Color4(Mix(behind.R, theme.Surface.R), Mix(behind.G, theme.Surface.G), Mix(behind.B, theme.Surface.B), 1));
            (darkest, brightest) = (MathF.Min(darkest, l), MathF.Max(brightest, l));
        }
        if (_wallpaper is not { } wp || cover >= 1) { Look(theme.Surface); return theme.InkOn(darkest, brightest, sharp: _wallpaper is null && opacity < 0.5f); }
        const int points = 12;
        for (int j = 0; j < points; j++)
            for (int i = 0; i < points; i++)
            {
                int x = Math.Clamp((body.X + body.W * i / (points - 1) - wp.Virtual.X) / WallpaperImage.Scale, 0, wp.Width - 1);
                int y = Math.Clamp((body.Y + body.H * j / (points - 1) - wp.Virtual.Y) / WallpaperImage.Scale, 0, wp.Height - 1);
                uint p = wp.Pixels[y * wp.Width + x];
                Look(new Color4((p >> 16 & 255) / 255f, (p >> 8 & 255) / 255f, (p & 255) / 255f, 1));
            }
        return theme.InkOn(darkest, brightest, sharp: opacity < 0.5f);
    }

    // ---- Direct2D -------------------------------------------------------------------------------

    /// <summary>
    /// Software on purpose (measured): the pixels are needed in memory, and from a GPU they come back slowly
    /// while its device keeps 45 MB.
    /// </summary>
    private ID2D1DCRenderTarget Target
    {
        get
        {
            if (_target is not null) return _target;
            _target = _d2d.CreateDCRenderTarget(new RenderTargetProperties(RenderTargetType.Software,
                new PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96, 96, RenderTargetUsage.None, FeatureLevel.Default));
            _target.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale; // ClearType needs to know what is behind
            return _target;
        }
    }

    /// <summary>Draws on the sheet, which is empty at first.</summary>
    private void Draw(int width, int height, Action<ID2D1RenderTarget> draw)
    {
        _sheet.Resize(width, height);
        for (int attempt = 0; ; attempt++)
        {
            Target.BindDC(_sheet.Dc, new RawRect(0, 0, width, height));
            Target.BeginDraw();
            Target.Transform = Matrix3x2.Identity;
            Target.Clear(default(Color4));
            draw(Target);
            var hr = Target.EndDraw();
            if (hr.Success) { Native.GdiFlush(); return; } // the pixels are read from memory next
            ResetDevice();
            if (attempt > 0) hr.CheckError();
        }
    }

    private ID2D1SolidColorBrush Brush(Color4 c)
    {
        _brush ??= Target.CreateSolidColorBrush(c);
        _brush.Color = c;
        return _brush;
    }

    private static RoundedRectangle Rounded(float x, float y, float w, float h, float radius) => new(new System.Drawing.RectangleF(x, y, w, h), radius, radius);

    /// <summary>Drops what depends on the device (D2DERR_RECREATE_TARGET). Finished tiles don't.</summary>
    private void ResetDevice()
    {
        _brush?.Dispose(); _brush = null;
        _target?.Dispose(); _target = null;
    }

    public void Dispose()
    {
        ResetDevice();
        _sheet.Dispose();
        _back.Dispose();
        foreach (var f in _formats.Values) f.Dispose();
        _dwrite.Dispose();
        _d2d.Dispose();
    }
}
