namespace OpenFences.Core;

public sealed record MonitorDesc(string Device, RectI Bounds, RectI WorkArea, uint Dpi, bool Primary);

/// <summary>
/// Monitor-aware fence placement. A placement remembers the monitor and its work area at save
/// time; when the display topology changes (dock/undock, resolution, scaling) the fence is mapped
/// proportionally onto the same monitor (or the primary one) and kept edge-anchored, so a fence
/// that hugged the right edge still hugs it.
/// </summary>
public static class Placement
{
    public const int EdgeAnchor = 24;
    /// <summary>No fence can be made smaller than this: the saved size is damaged.</summary>
    private const int Smallest = 48;

    public static MonitorDesc PickMonitor(string? device, RectI rect, IReadOnlyList<MonitorDesc> monitors)
    {
        var byName = monitors.FirstOrDefault(m => m.Device == device);
        if (byName is not null) return byName;
        var containing = monitors.FirstOrDefault(m => m.Bounds.Contains(rect.CenterX, rect.CenterY));
        return containing ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
    }

    public static RectI Restore(RectI saved, RectI savedWorkArea, uint savedDpi, MonitorDesc target)
    {
        var wa = target.WorkArea;
        float scale = savedDpi == 0 ? 1f : target.Dpi / (float)savedDpi;
        if (Math.Min(saved.W, saved.H) * Math.Min(1, scale) < Smallest) return Clamp(new RectI(wa.X + 32, wa.Y + 32, 300, 220), wa);
        if (savedWorkArea == wa && savedDpi == target.Dpi) return Clamp(saved, wa);

        int w = (int)MathF.Round(saved.W * scale), h = (int)MathF.Round(saved.H * scale);

        int x = AnchorAxis(saved.X, saved.W, savedWorkArea.X, savedWorkArea.W, wa.X, wa.W, w);
        int y = AnchorAxis(saved.Y, saved.H, savedWorkArea.Y, savedWorkArea.H, wa.Y, wa.H, h);
        return Clamp(new RectI(x, y, w, h), wa);
    }

    private static int AnchorAxis(int pos, int size, int oldOrigin, int oldExtent, int newOrigin, int newExtent, int newSize)
    {
        int lead = pos - oldOrigin, trail = oldOrigin + oldExtent - (pos + size);
        if (lead <= EdgeAnchor) return newOrigin + lead;
        if (trail <= EdgeAnchor) return newOrigin + newExtent - trail - newSize;
        float centre = oldExtent <= 0 ? 0.5f : (lead + size / 2f) / oldExtent;
        return newOrigin + (int)MathF.Round(centre * newExtent - newSize / 2f);
    }

    public static RectI Clamp(RectI r, RectI wa)
    {
        int w = Math.Min(r.W, wa.W), h = Math.Min(r.H, wa.H);
        int x = Math.Clamp(r.X, wa.X, wa.Right - w), y = Math.Clamp(r.Y, wa.Y, wa.Bottom - h);
        return new RectI(x, y, w, h);
    }
}
