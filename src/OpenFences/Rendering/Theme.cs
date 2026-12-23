using Microsoft.Win32;
using OpenFences.App;
using OpenFences.Interop;
using Vortice.Mathematics;

namespace OpenFences.Rendering;

/// <summary>
/// Every colour a fence is painted with, by what it is for. Nothing else may name a colour (a test
/// checks that).
/// </summary>
/// <param name="Surface">Laid over the blurred wallpaper with <paramref name="SurfaceOpacity"/>.</param>
/// <param name="Text">Preferred for text on <paramref name="Surface"/>, see <see cref="InkOn"/>.</param>
/// <param name="Accent">Focus and drop marks.</param>
/// <param name="Selected">In the fence that has the keyboard focus; elsewhere <paramref name="SelectedInactive"/>.</param>
public sealed record Theme(
    Color4 Surface, float SurfaceOpacity, Color4 Text,
    Color4 Accent, Color4 Stroke, Color4 Hover, Color4 Selected, Color4 SelectedInactive, Color4 Shadow, bool HighContrast = false)
{
    private static readonly Color4 s_white = new(1f, 1f, 1f, 1f), s_black = new(0f, 0f, 0f, 1f), s_nearBlack = new(0.08f, 0.08f, 0.08f, 1f);

    public static Theme Current()
    {
        // OPENFENCES_THEME=dark|light: developer aid (documentation screenshots in both themes).
        string? wanted = AppPaths.NonEmpty("OPENFENCES_THEME");
        if (wanted is null && IsHighContrast()) return Contrast(SystemColor(5 /*COLOR_WINDOW*/), SystemColor(8 /*COLOR_WINDOWTEXT*/), SystemColor(13 /*COLOR_HIGHLIGHT*/));
        bool dark = wanted is null ? ReadDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) == 0 : wanted == "dark";
        // AccentColor is stored as 0xAABBGGRR.
        var accent = FromBgr((uint)ReadDword(@"Software\Microsoft\Windows\DWM", "AccentColor", unchecked((int)0xFFD47800)));
        return dark ? Dark(accent) : Light(accent);
    }

    public static Theme Dark(Color4 accent) => new(
        Surface: new Color4(0.125f, 0.125f, 0.125f, 1f), SurfaceOpacity: 0.62f, Text: s_white,
        Accent: accent, Stroke: s_white.WithAlpha(0.10f),
        Hover: s_white.WithAlpha(0.08f), Selected: accent.WithAlpha(0.45f), SelectedInactive: s_white.WithAlpha(0.14f),
        Shadow: s_black.WithAlpha(0.28f));

    public static Theme Light(Color4 accent) => new(
        Surface: new Color4(0.953f, 0.953f, 0.953f, 1f), SurfaceOpacity: 0.68f, Text: s_nearBlack,
        Accent: accent, Stroke: s_black.WithAlpha(0.10f),
        Hover: s_black.WithAlpha(0.06f), Selected: accent.WithAlpha(0.30f), SelectedInactive: s_black.WithAlpha(0.10f),
        Shadow: s_black.WithAlpha(0.18f));

    /// <summary>Windows' contrast themes: their own colours, and nothing shines through.</summary>
    public static Theme Contrast(Color4 window, Color4 text, Color4 highlight) => new(
        Surface: window, SurfaceOpacity: 1f, Text: text,
        Accent: highlight, Stroke: text,
        Hover: highlight.WithAlpha(0.15f), Selected: highlight.WithAlpha(0.4f), SelectedInactive: highlight.WithAlpha(0.27f),
        Shadow: s_black.WithAlpha(0f), HighContrast: true);

    /// <summary>Colours offered for a fence: blue, teal, green, yellow, orange, red, pink, purple.</summary>
    public static readonly string[] FenceColors = ["#3B82F6", "#14B8A6", "#22C55E", "#EAB308", "#F97316", "#EF4444", "#EC4899", "#8B5CF6"];

    /// <summary>
    /// This theme with a fence's own colour ("#RRGGBB") mixed into the background. A coloured surface covers
    /// more of the wallpaper, or the wallpaper would decide how it looks.
    /// </summary>
    public Theme WithTint(string? color)
    {
        if (HighContrast || color is not { Length: 7 } || color[0] != '#'
            || !uint.TryParse(color.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, null, out uint rgb)) return this;
        const float mix = 0.35f;
        float Mix(float own, uint channel) => own + ((channel & 0xFF) / 255f - own) * mix;
        return this with { Surface = new Color4(Mix(Surface.R, rgb >> 16), Mix(Surface.G, rgb >> 8), Mix(Surface.B, rgb), 1f), SurfaceOpacity = 0.8f };
    }

    // ---- text that can be read ------------------------------------------------------------------

    /// <summary>WCAG's minimum for normal text.</summary>
    public const float MinContrast = 4.5f;

    /// <param name="Halo">Behind the letters, where the background alone isn't enough; null = not needed.</param>
    public readonly record struct Ink(Color4 Text, Color4? Halo)
    {
        /// <summary>For symbols, which need less contrast than text.</summary>
        public Ink Muted => this with { Text = Text.WithAlpha(0.78f) };
    }

    /// <summary>
    /// The text colour for a background between two brightnesses: the theme's own if it can be read everywhere
    /// on it, or else black or white, whichever is better.
    /// </summary>
    /// <param name="sharp">The wallpaper itself shows through, with details that these brightnesses don't tell.</param>
    public Ink InkOn(float darkest, float brightest, bool sharp)
    {
        float Worst(Color4 c) => MathF.Min(ContrastOf(Luminance(c), darkest), ContrastOf(Luminance(c), brightest));
        // Where a halo is needed anyway, white looks better than black, as on the desktop itself.
        float bias = sharp ? 1.5f : 1f;
        var text = Worst(Text) >= MinContrast ? Text : Worst(s_white) * bias >= Worst(s_nearBlack) ? s_white : s_nearBlack;
        bool halo = sharp || Worst(text) < MinContrast;
        return new Ink(text, !halo ? null : Luminance(text) > 0.5f ? s_black : s_white);
    }

    public static float ContrastOf(float a, float b) => (MathF.Max(a, b) + 0.05f) / (MathF.Min(a, b) + 0.05f);

    /// <summary>WCAG relative luminance.</summary>
    public static float Luminance(Color4 c)
    {
        static float Linear(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
        return 0.2126f * Linear(c.R) + 0.7152f * Linear(c.G) + 0.0722f * Linear(c.B);
    }

    // ---- Windows ----------------------------------------------------------------------------------

    private static unsafe bool IsHighContrast()
    {
        var hc = new HIGHCONTRASTW { cbSize = (uint)sizeof(HIGHCONTRASTW) };
        return Native.SystemParametersInfoW(0x0042 /*SPI_GETHIGHCONTRAST*/, hc.cbSize, &hc, 0) && (hc.dwFlags & 1) != 0;
    }

    private static Color4 SystemColor(int index) => FromBgr(Native.GetSysColor(index));
    private static Color4 FromBgr(uint bgr) => new((bgr & 0xFF) / 255f, (bgr >> 8 & 0xFF) / 255f, (bgr >> 16 & 0xFF) / 255f, 1f);

    private static int ReadDword(string key, string name, int fallback)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        return k?.GetValue(name) is int v ? v : fallback;
    }
}

public static class ColorExtensions
{
    public static Color4 WithAlpha(this Color4 c, float a) => new(c.R, c.G, c.B, a);

    /// <summary>For GDI, which knows no transparency.</summary>
    public static uint ColorRef(this Color4 c)
    {
        uint p = c.WithAlpha(1).Pixel();
        return (p & 0xFF) << 16 | (p & 0xFF00) | (p >> 16 & 0xFF);
    }

    /// <summary>Premultiplied BGRA.</summary>
    public static uint Pixel(this Color4 c)
    {
        static uint Byte(float v) => (uint)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f);
        return Byte(c.A) << 24 | Byte(c.R * c.A) << 16 | Byte(c.G * c.A) << 8 | Byte(c.B * c.A);
    }
}
