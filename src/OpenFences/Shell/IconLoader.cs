using System.Collections.Concurrent;
using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>Premultiplied BGRA, top-down.</summary>
public sealed record IconPixels(int Width, int Height, byte[] Bgra);

/// <summary>
/// Extracts icons/thumbnails on a background STA thread via IShellItemImageFactory so slow
/// thumbnail providers (video, PSD, network shortcuts) never block rendering. Results are
/// delivered through the captured UI SynchronizationContext. LIFO so the most recently
/// requested (= visible) icons win when the queue is long.
/// </summary>
public sealed class IconLoader : IDisposable
{
    private const uint SIIGBF_RESIZETOFIT = 0x0, SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_ICONONLY = 0x4, SIIGBF_SCALEUP = 0x100;

    private readonly BlockingCollection<(Pidl Pidl, int Size, Action<IconPixels?> Done)> _queue = new(new ConcurrentStack<(Pidl, int, Action<IconPixels?>)>());
    private readonly SynchronizationContext _ui;
    private readonly Thread _thread;

    public IconLoader(SynchronizationContext ui)
    {
        _ui = ui;
        _thread = new Thread(Run) { IsBackground = true, Name = "OpenFences.Icons", Priority = ThreadPriority.BelowNormal };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Request(Pidl pidl, int size, Action<IconPixels?> done) => _queue.Add((pidl, size, done));

    private void Run()
    {
        foreach (var (pidl, size, done) in _queue.GetConsumingEnumerable())
        {
            IconPixels? px = null;
            try { px = Load(pidl, size); } catch { /* broken shell extension: fall back to placeholder */ }
            _ui.Post(_ => done(px), null);
        }
    }

    private static unsafe IconPixels? Load(Pidl pidl, int size)
    {
        using var pin = pidl.Pin();
        if (Native.SHCreateItemFromIDList(pin.Ptr, typeof(IShellItemImageFactory).GUID, out nint pf) < 0) return null;
        var factory = ComHelper.Wrap<IShellItemImageFactory>(pf);
        try
        {
            // Thumbnails for images/videos (like Explorer's large icons); falls back to the icon.
            if (factory.GetImage(new SIZE(size, size), SIIGBF_RESIZETOFIT, out nint hbmp) < 0 || hbmp == 0)
                return null;
            try { return Extract(hbmp); }
            finally { Native.DeleteObject(hbmp); }
        }
        finally { ComHelper.Dispose(factory); }
    }

    private static unsafe IconPixels? Extract(nint hbmp)
    {
        BITMAP bm;
        // IShellItemImageFactory always hands back a 32bpp DIB section; anything else is unusable.
        if (Native.GetObjectW(hbmp, sizeof(BITMAP), &bm) == 0 || bm.bmBitsPixel != 32 || bm.bmBits == 0) return null;

        int w = bm.bmWidth, h = Math.Abs(bm.bmHeight), stride = bm.bmWidthBytes;
        var dst = new byte[w * h * 4];
        // DIB sections from the image factory are bottom-up (positive height).
        bool bottomUp = bm.bmHeight > 0;
        var src = new ReadOnlySpan<byte>((void*)bm.bmBits, stride * h);
        for (int y = 0; y < h; y++)
        {
            int sy = bottomUp ? h - 1 - y : y;
            src.Slice(sy * stride, w * 4).CopyTo(dst.AsSpan(y * w * 4));
        }
        FixAlpha(dst);
        return new IconPixels(w, h, dst);
    }

    /// <summary>
    /// Some providers return opaque bitmaps with alpha = 0 everywhere; treat those as opaque.
    /// Otherwise the factory output is already premultiplied.
    /// </summary>
    internal static void FixAlpha(Span<byte> bgra)
    {
        bool anyAlpha = false;
        for (int i = 3; i < bgra.Length; i += 4) if (bgra[i] != 0) { anyAlpha = true; break; }
        if (!anyAlpha) for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
    }

    public void Dispose() => _queue.CompleteAdding();
}
