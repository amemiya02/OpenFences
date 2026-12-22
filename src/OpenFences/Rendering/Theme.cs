using Microsoft.Win32;
using Vortice.Mathematics;

namespace OpenFences.Rendering;

/// <summary>Fluent palette derived from the system light/dark mode and accent colour.</summary>
public sealed record Theme(
    bool Dark,
    Color4 Tint, float TintOpacity,
    Color4 Text, Color4 TextSecondary,
    Color4 Accent, Color4 Stroke, Color4 Hover, Color4 Selected, Color4 Shadow)
{
    public static Theme Current()
    {
        // OPENFENCES_THEME=dark|light: developer aid (documentation screenshots in both themes).
        bool dark = Environment.GetEnvironmentVariable("OPENFENCES_THEME") switch
        {
            "dark" => true,
            "light" => false,
            _ => ReadDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) == 0,
        };
        // AccentColor is stored as 0xAABBGGRR.
        uint abgr = (uint)ReadDword(@"Software\Microsoft\Windows\DWM", "AccentColor", unchecked((int)0xFFD47800));
        var accent = new Color4((abgr & 0xFF) / 255f, ((abgr >> 8) & 0xFF) / 255f, ((abgr >> 16) & 0xFF) / 255f, 1f);

        return dark
            ? new Theme(true,
                Tint: new Color4(0.125f, 0.125f, 0.125f, 1f), TintOpacity: 0.58f,
                Text: new Color4(1f, 1f, 1f, 1f), TextSecondary: new Color4(1f, 1f, 1f, 0.72f),
                Accent: accent, Stroke: new Color4(1f, 1f, 1f, 0.10f),
                Hover: new Color4(1f, 1f, 1f, 0.08f), Selected: accent.WithAlpha(0.38f),
                Shadow: new Color4(0f, 0f, 0f, 0.28f))
            : new Theme(false,
                Tint: new Color4(0.953f, 0.953f, 0.953f, 1f), TintOpacity: 0.55f,
                Text: new Color4(0.1f, 0.1f, 0.1f, 1f), TextSecondary: new Color4(0.1f, 0.1f, 0.1f, 0.62f),
                Accent: accent, Stroke: new Color4(0f, 0f, 0f, 0.08f),
                Hover: new Color4(0f, 0f, 0f, 0.05f), Selected: accent.WithAlpha(0.30f),
                Shadow: new Color4(0f, 0f, 0f, 0.16f));
    }

    /// <summary>Colours offered for a fence: blue, teal, green, yellow, orange, red, pink, purple.</summary>
    public static readonly string[] FenceColors = ["#3B82F6", "#14B8A6", "#22C55E", "#EAB308", "#F97316", "#EF4444", "#EC4899", "#8B5CF6"];

    /// <summary>
    /// This theme with a fence's own colour ("#RRGGBB") mixed into the background. A coloured tint covers
    /// more of the wallpaper, so text keeps its contrast whatever is behind the fence.
    /// </summary>
    public Theme WithTint(string? color)
    {
        if (color is not { Length: 7 } || color[0] != '#'
            || !uint.TryParse(color.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, null, out uint rgb)) return this;
        const float mix = 0.35f;
        float Mix(float own, uint channel) => own + ((channel & 0xFF) / 255f - own) * mix;
        return this with { Tint = new Color4(Mix(Tint.R, rgb >> 16), Mix(Tint.G, rgb >> 8), Mix(Tint.B, rgb), 1f), TintOpacity = 0.8f };
    }

    private static int ReadDword(string key, string name, int fallback)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        return k?.GetValue(name) is int v ? v : fallback;
    }
}

public static class ColorExtensions
{
    public static Color4 WithAlpha(this Color4 c, float a) => new(c.R, c.G, c.B, a);
}
