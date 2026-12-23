using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Rendering;
using OpenFences.Shell;
using Vortice.Mathematics;
using RectI = OpenFences.Core.RectI;

namespace OpenFences.Tests;

public sealed class RenderingTests : IDisposable
{
    private readonly Renderer _renderer = new() { Theme = Theme.Dark(new Color4(0f, 0.47f, 0.83f, 1f)) };
    private readonly Canvas _canvas = new();

    public void Dispose() { _canvas.Dispose(); _renderer.Dispose(); }

    // ---- putting pictures together ----------------------------------------------------------------

    [Fact]
    public void Blending_is_exact_for_every_alignment()
    {
        static uint Over(uint s, uint d)
        {
            uint rest = 255 - (s >> 24), r = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                uint t = (d >> shift & 255) * rest + 128;
                r |= ((s >> shift & 255) + (t + (t >> 8) >> 8)) << shift;
            }
            return r;
        }
        var rng = new Random(5);
        uint Pixel()
        {
            uint a = rng.Next(4) switch { 0 => 0u, 1 => 255u, _ => (uint)rng.Next(256) };
            uint P() => (uint)rng.Next((int)a + 1);
            return a << 24 | P() << 16 | P() << 8 | P();
        }
        for (int run = 0; run < 3_000; run++)
        {
            var from = Enumerable.Range(0, rng.Next(0, 40)).Select(_ => Pixel()).ToArray();
            var to = Enumerable.Range(0, from.Length + rng.Next(3)).Select(_ => Pixel()).ToArray();
            var expected = to.Select((d, i) => i < from.Length ? Over(from[i], d) : d).ToArray();
            Canvas.Over(from, to);
            Assert.Equal(expected, to);
        }
        Assert.Throws<ArgumentException>(() => Canvas.Over(new uint[2], new uint[1]));
    }

    /// <summary>All fences share one canvas: it must not stay broken after one failure.</summary>
    [Fact]
    public void A_canvas_works_again_after_there_was_no_memory_for_it()
    {
        using var c = new Canvas();
        Assert.Throws<OutOfMemoryException>(() => c.Resize(60_000, 60_000));
        c.Resize(20, 10);
        c.Row(9)[19] = 5;
        Assert.Equal(5u, c.Row(9)[19]);
        Assert.Throws<ArgumentOutOfRangeException>(() => c.Row(10)[0] = 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => c.Row(-1)[0] = 1);
    }

    [Fact]
    public void Pictures_are_cut_off_at_the_edges()
    {
        _canvas.Resize(8, 6);
        var all = new RectI(0, 0, 8, 6);
        var red = new Picture(4, 4, Enumerable.Range(0, 16).SelectMany(_ => new byte[] { 0, 0, 255, 255 }).ToArray());
        _canvas.Fill(all, 0xFF000000, all);
        foreach (var (x, y) in new[] { (-3, -3), (6, 4), (100, 0), (0, -50) }) _canvas.Blend(red, x, y, all);
        _canvas.Blend(red, 2, 1, new RectI(3, 2, 1, 1));
        int Reds() { int n = 0; for (int y = 0; y < 6; y++) foreach (uint p in _canvas.Row(y)) if (p == 0xFFFF0000) n++; return n; }
        Assert.Equal(1 + 4 + 1, Reds());
        Assert.Equal(0xFFFF0000, _canvas.Row(2)[3]);
        _canvas.Resize(3, 2); // smaller: the memory stays, the edge doesn't
        Assert.Equal(3, _canvas.Row(1).Length);
    }

    /// <summary>Window, text and highlight of Windows' own contrast themes.</summary>
    [Theory]
    [InlineData("Aquatic", 0x202020, 0xFFFFFF, 0x8EE3F0)]
    [InlineData("Desert", 0xFFFAEF, 0x3D3D3D, 0x903909)]
    [InlineData("Dusk", 0x2D3236, 0xFFFFFF, 0xA1BFDE)]
    [InlineData("Night sky", 0x000000, 0xFFFFFF, 0xD6B4FD)]
    public void Contrast_themes_keep_names_readable_on_every_highlight(string name, int window, int text, int highlight)
    {
        static Color4 Color(int rgb) => new((rgb >> 16) / 255f, (rgb >> 8 & 255) / 255f, (rgb & 255) / 255f, 1f);
        var t = Theme.Contrast(Color(window), Color(text), Color(highlight));
        static Color4 On(Color4 back, Color4 c) => new(back.R + (c.R - back.R) * c.A, back.G + (c.G - back.G) * c.A, back.B + (c.B - back.B) * c.A, 1f);
        foreach (var fill in new[] { t.Hover, t.SelectedInactive, t.Selected, t.Accent.WithAlpha(0.2f) })
        {
            float contrast = Theme.ContrastOf(Theme.Luminance(t.Text), Theme.Luminance(On(t.Surface, fill)));
            Assert.True(contrast >= Theme.MinContrast, $"{name}: {contrast:0.0} at {fill.A}");
        }
        Assert.Equal(3, new[] { t.Hover, t.SelectedInactive, t.Selected }.Distinct().Count());
    }

    // ---- the background ------------------------------------------------------------------------------

    private static WallpaperImage Wallpaper(int w, int h, int x, int y)
    {
        var rng = new Random(3);
        return new WallpaperImage(w, h, Enumerable.Range(0, w * h).Select(_ => (uint)rng.Next() | 0xFF000000).ToArray(), new RectI(x, y, w * 4, h * 4));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.35f)]
    [InlineData(0.02f)]
    public void The_wallpaper_behind_a_fence_is_the_one_at_its_place(float opacity)
    {
        var wall = Wallpaper(40, 30, -80, 12);
        var theme = Theme.Light(new Color4(0f, 0.47f, 0.83f, 1f)).WithTint("#EF4444");
        double Wall(int x, int y, int shift) => wall.Pixels[Math.Clamp(y, 0, 29) * 40 + Math.Clamp(x, 0, 39)] >> shift & 255;
        foreach (var (left, top) in new[] { (-60, 40), (-59, 41), (-58, 42), (-57, 43), (-300, -200), (60, 100) }) // the last two go over the edge
        {
            _canvas.Resize(50, 33);
            Glass.Paint(_canvas, new RectI(1, 2, 47, 30), left, top, wall, theme, opacity);
            for (int y = 0; y < 30; y++)
                for (int x = 0; x < 47; x++)
                {
                    double u = (left + x + 80 + 0.5) / 4 - 0.5, v = (top + y - 12 + 0.5) / 4 - 0.5;
                    int cx = (int)Math.Floor(u), cy = (int)Math.Floor(v);
                    uint p = _canvas.Row(y + 2)[x + 1];
                    Assert.InRange(p >> 24, 255 * opacity - 1, 255 * opacity + 1);
                    foreach (var (shift, surface) in new[] { (0, theme.Surface.B), (8, theme.Surface.G), (16, theme.Surface.R) })
                    {
                        double back = (Wall(cx, cy, shift) * (cx + 1 - u) + Wall(cx + 1, cy, shift) * (u - cx)) * (cy + 1 - v)
                                      + (Wall(cx, cy + 1, shift) * (cx + 1 - u) + Wall(cx + 1, cy + 1, shift) * (u - cx)) * (v - cy);
                        double expected = (back * (1 - theme.SurfaceOpacity) + surface * 255 * theme.SurfaceOpacity) * opacity;
                        Assert.InRange(p >> shift & 255, Math.Max(0, expected - 3 * opacity - 1.5), Math.Min(p >> 24, expected + 3 * opacity + 1.5));
                    }
                }
        }
    }

    [Fact]
    public void The_background_stays_put_when_a_fence_moves_by_a_pixel()
    {
        var wall = Wallpaper(60, 60, 0, 0);
        var theme = Theme.Dark(new Color4(0f, 0.47f, 0.83f, 1f));
        using var before = new Canvas();
        before.Resize(80, 80);
        Glass.Paint(before, new RectI(0, 0, 80, 80), 50, 60, wall, theme, 1);
        _canvas.Resize(80, 80);
        foreach (var (dx, dy) in new[] { (1, 0), (0, 1), (2, 3), (3, 2), (7, 5) })
        {
            Glass.Paint(_canvas, new RectI(0, 0, 80, 80), 50 + dx, 60 + dy, wall, theme, 1);
            for (int y = 0; y < 70; y++) Assert.True(_canvas.Row(y)[..70].SequenceEqual(before.Row(y + dy).Slice(dx, 70)), $"{dx},{dy}: row {y}");
        }
    }

    [Theory]
    [InlineData(35, 35)]
    [InlineData(400, 61)]
    public void Shadow_and_outline_go_all_the_way_around(int w, int h)
    {
        var m = new FenceMetrics(96, 48, w, h, 0);
        var theme = Theme.Light(new Color4(0f, 0.47f, 0.83f, 1f));
        var back = _renderer.Backdrop(new RectI(0, 0, w, h), h, m, theme, 1, 1, marked: true).Picture;
        Assert.Equal((w + 12, h + 12), (back.Width, back.Height));
        for (int y = 0; y < back.Height; y++)
            for (int x = 0; x < back.Width; x++)
            {
                uint p = back.Row(y)[x];
                Same(p, back.Row(y)[back.Width - 1 - x]);
                Same(p, back.Row(back.Height - 1 - y)[x]);
            }
        Assert.Equal(0u, back.Row(0)[0]);
        Assert.InRange(back.Row(h / 2)[0] >> 24, 1u, 40u); // shadow
        Assert.Equal(theme.Accent.Pixel(), back.Row(h / 2)[6]);
        Assert.Equal(theme.Accent.Pixel(), back.Row(6)[w / 2]);
        Assert.Equal(theme.Surface.Pixel(), back.Row(h / 2)[w / 2]);
        Assert.True(back.Row(6)[6] >> 24 < 128); // round

        static void Same(uint a, uint b) // Direct2D smooths round corners a little differently on each side
        {
            for (int shift = 0; shift < 32; shift += 8) Assert.InRange((int)(a >> shift & 255) - (int)(b >> shift & 255), -24, 24);
        }
    }

    [Theory]
    [InlineData(256, 256, 48, 48, 48)]
    [InlineData(100, 50, 48, 48, 24)]
    [InlineData(1, 300, 48, 1, 48)]
    [InlineData(16, 16, 48, 48, 48)]
    public void An_icon_keeps_its_shape_and_colour_when_it_is_scaled(int w, int h, int size, int width, int height)
    {
        var to = new Picture(w, h, Enumerable.Range(0, w * h).SelectMany(_ => new byte[] { 10, 60, 90, 200 }).ToArray()).FitTo(size);
        Assert.Equal((width, height), (to.Width, to.Height));
        for (int y = 0; y < height; y++) foreach (uint p in to.Row(y)) Assert.Equal(0xC85A3C0Au, p);
    }

    // ---- colours ------------------------------------------------------------------------------------

    private static IEnumerable<Theme> Themes()
    {
        foreach (var accent in new[] { new Color4(0f, 0.47f, 0.83f, 1f), new Color4(1f, 0.9f, 0.2f, 1f) })
            foreach (var theme in new[] { Theme.Dark(accent), Theme.Light(accent) })
                foreach (var tint in Theme.FenceColors.Prepend(null)) yield return theme.WithTint(tint);
    }

    /// <summary>Up to 0.2.0 the names were white on a bright wallpaper once a light fence was 50 % transparent.</summary>
    [Fact]
    public void Text_can_be_read_on_every_colour_wallpaper_and_transparency()
    {
        foreach (var theme in Themes())
            foreach (float opacity in new[] { 1f, 0.8f, 0.6f, 0.4f, 0.2f, 0f })
                foreach (uint wall in new[] { 0xFF000000u, 0xFFFFFFFFu, 0xFF808080u, 0xFF2060C0u, 0xFFF0D080u })
                {
                    _renderer.Wallpaper = new WallpaperImage(1, 1, [wall], new RectI(0, 0, 100, 100));
                    var ink = _renderer.InkFor(new RectI(0, 0, 100, 100), theme, opacity);
                    float cover = theme.SurfaceOpacity * opacity;
                    float Mix(uint back, float front) => (back & 255) / 255f * (1 - cover) + front * cover;
                    float behind = Theme.Luminance(new Color4(Mix(wall >> 16, theme.Surface.R), Mix(wall >> 8, theme.Surface.G), Mix(wall, theme.Surface.B), 1f));
                    float contrast = Theme.ContrastOf(Theme.Luminance(ink.Text), behind);
                    if (ink.Halo is { } halo) contrast = Math.Max(contrast, Theme.ContrastOf(Theme.Luminance(ink.Text), Theme.Luminance(halo)));
                    Assert.True(contrast >= Theme.MinContrast, $"{theme.Surface} {opacity} on {wall:X}: {contrast:0.0}");
                    if (opacity == 1) Assert.Null(ink.Halo); // a normal fence needs no help
                    if (Theme.ContrastOf(1, behind) < 2) Assert.True(Theme.Luminance(ink.Text) < 0.5f, $"white on {wall:X}, {opacity}"); // a halo can't save that
                }
    }

    [Fact]
    public void Only_a_valid_colour_changes_a_theme()
    {
        var theme = Theme.Light(new Color4(0f, 0.47f, 0.83f, 1f));
        foreach (var none in new[] { null, "", "red", "#12345G", "#1234567" }) Assert.Same(theme, theme.WithTint(none));
        Assert.All(Theme.FenceColors, c => Assert.NotEqual(theme.Surface, theme.WithTint(c).Surface));
        var contrast = Theme.Contrast(new Color4(0f, 0f, 0f, 1f), new Color4(1f, 1f, 1f, 1f), new Color4(0f, 1f, 1f, 1f));
        Assert.Same(contrast, contrast.WithTint("#3B82F6")); // the user's contrast theme decides
        Assert.Null(contrast.InkOn(0, 0, sharp: false).Halo);
    }

    // ---- a whole fence ------------------------------------------------------------------------------

    private static readonly Pidl s_pidl = Pidl.FromPath(Path.GetTempPath())!;
    private static readonly Picture s_green = new(48, 48, Enumerable.Range(0, 48 * 48).SelectMany(_ => new byte[] { 0, 255, 0, 255 }).ToArray());

    private static FenceView View(int items, int width = 380, int height = 280, uint dpi = 96)
    {
        var v = new FenceView
        {
            Metrics = new FenceMetrics(dpi, 48, width, height, items), Body = new RectI(0, 0, width, height), ShownHeight = height, Title = "Fence",
            Theme = Theme.Dark(new Color4(0f, 0.47f, 0.83f, 1f)), Items = Enumerable.Range(0, items).Select(i => new DesktopItem(s_pidl, $"C:\\{i}", $"Item {i}", default)).ToList(),
        };
        v.Selection.Show(v.Items.Select(i => i.ParsingName).ToList());
        return v;
    }

    private uint[] Paint(FenceView v, Picture? icon = null)
    {
        new FencePainter(_renderer).Paint(_canvas, v, (_, _) => icon);
        var all = new uint[_canvas.Width * _canvas.Height];
        for (int y = 0; y < _canvas.Height; y++) _canvas.Row(y).CopyTo(all.AsSpan(y * _canvas.Width));
        return all;
    }

    private static int Greens(uint[] pixels) => pixels.Count(p => p == 0xFF00FF00);

    [Fact]
    public void Items_are_painted_whole_when_they_fit_and_never_outside_the_content()
    {
        Assert.Equal(3 * 48 * 48, Greens(Paint(View(3), s_green)));
        var many = View(300);
        many.Scroll = many.Metrics.Cell(0, 0).H / 2;
        var pixels = Paint(many, s_green);
        int w = _canvas.Width, title = many.Metrics.Shadow + many.Metrics.Title, bottom = many.Metrics.Shadow + many.ShownHeight;
        Assert.Equal(0, Greens(pixels[..(title * w)]));
        Assert.Equal(0, Greens(pixels[(bottom * w)..]));
        Assert.True(Greens(pixels) > 0);
        many.ShownHeight = many.Metrics.Title; // rolled up
        Assert.Equal(0, Greens(Paint(many, s_green)));
        Assert.Equal(many.Metrics.Title + 2 * many.Metrics.Shadow, _canvas.Height);
    }

    /// <summary>Clicks go through a window where it is completely transparent, and then nothing could bring it back.</summary>
    [Fact]
    public void A_fully_transparent_fence_can_still_be_clicked()
    {
        var v = View(0);
        v.Opacity = v.RestingOpacity = 0;
        var pixels = Paint(v);
        for (int y = 20; y < v.ShownHeight - 8; y += 7) for (int x = 20; x < v.Metrics.Width; x += 7) Assert.NotEqual(0u, pixels[y * _canvas.Width + x] >> 24);
    }

    [Fact]
    public void Every_state_looks_different()
    {
        var seen = new Dictionary<string, uint[]>();
        void Look(string name, Action<FenceView> change)
        {
            var v = View(12);
            change(v);
            var now = Paint(v, s_green);
            foreach (var (other, pixels) in seen) Assert.False(pixels.AsSpan().SequenceEqual(now), $"{name} looks like {other}");
            seen[name] = now;
        }
        Look("resting", _ => { });
        Assert.Equal(seen["resting"], Paint(View(12), s_green));
        var title = View(12); // nothing in it reacts to the mouse there
        title.Hover = new FenceHit(FencePart.Title);
        Assert.Equal(seen["resting"], Paint(title, s_green)); // and no item is marked while the mouse is elsewhere
        Assert.Equal(-1, default(FenceHit).Item);
        Look("mouse over", v => v.Hovered = true);
        Look("item under the mouse", v => { v.Hovered = true; v.Hover = new FenceHit(FencePart.Item, Item: 1); });
        Look("selected", v => { v.Focused = true; v.Selection.Only(1); });
        Look("selected, keyboard elsewhere", v => v.Selection.Only(1));
        Look("focus by keyboard", v => { v.Focused = v.ShowFocus = true; v.Selection.Only(1); });
        Look("drop", v => v.DropTarget = true);
        Look("drop before 2", v => { v.DropTarget = true; v.InsertAt = 2; });
        Look("selection rectangle", v => v.Band = new RectI(20, 50, 100, 80));
        Look("portal", v => v.IsPortal = true);
        Look("rolled up", v => { v.RolledUp = true; v.ShownHeight = v.Metrics.Title; });
        Look("scrolled", v => v.Scroll = 30);
        Look("tint", v => v.Theme = v.Theme.WithTint("#EF4444"));
    }

    [Theory]
    [InlineData(96, 48)]
    [InlineData(96, 32)]
    [InlineData(144, 72)]
    [InlineData(288, 96)]
    public void A_message_fits_into_the_smallest_fence(uint dpi, int icon)
    {
        var smallest = new FenceMetrics(dpi, icon, 1, 1, 0);
        var v = View(0, smallest.MinWidth, smallest.MinHeight, dpi);
        v.Message = new FenceMessage("\uE783", "Folder not available", @"\\server\a very long path\that goes on\and on\without an end", "Change folder…");
        var action = new FencePainter(_renderer).ActionOf(v);
        Assert.False(action.IsEmpty);
        Assert.Equal(action, action.Intersect(v.Metrics.View)); // what can be clicked can be seen
        Paint(v);
    }
}
