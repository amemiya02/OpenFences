using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenFences.Desktop;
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
    private volatile bool _disposed;

    /// <summary>
    /// Several extraction threads: one slow provider (a shortcut whose target is on a sleeping network
    /// drive, a big video thumbnail) no longer holds up every icon behind it. Normal priority: right
    /// after sign-in, a below-normal thread got almost no CPU while a dozen apps were starting.
    /// </summary>
    public IconLoader(SynchronizationContext ui, int threads = 0)
    {
        _ui = ui;
        if (threads == 0) threads = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
        for (int i = 0; i < threads; i++)
        {
            var t = new Thread(Run) { IsBackground = true, Name = $"OpenFences.Icons{i}" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
    }

    public void Request(Pidl pidl, int size, Action<IconPixels?> done) => _queue.Add((pidl, size, done));

    private void Run()
    {
        foreach (var (pidl, size, done) in _queue.GetConsumingEnumerable())
        {
            if (_disposed) continue; // nobody wants the rest of the queue any more
            IconPixels? px = null;
            long t0 = Environment.TickCount64;
            try { px = Load(pidl, size); } catch { /* broken shell extension: fall back to placeholder */ }
            long ms = Environment.TickCount64 - t0;
            if (ms > 1000) App.Log.Info($"Slow icon: {ShellOps.ParsingName(pidl)} took {ms} ms.");
            _ui.Post(_ => done(px), null);
        }
    }

    internal static unsafe IconPixels? Load(Pidl pidl, int size)
    {
        // Bypass shell32's process-global icon cache for .exe/.ico files and shortcuts pointing to
        // them: IShellItemImageFactory keeps returning the first bitmap it ever extracted for a path
        // even after an app updates its executable or .ico file in place.
        if (TryLoadDirect(ShellOps.ParsingName(pidl), size) is { } direct)
            return direct;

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

    private static IconPixels? TryLoadDirect(string? path, int size)
    {
        if (string.IsNullOrEmpty(path) || size <= 0) return null;
        if (DesktopStorage.IsShortcut(path))
        {
            if (ShellOps.ReadShortcutTarget(path) is not { } target) return null;
            if (target.IconPath.Length > 0)
            {
                // Explicit custom icon: extract directly when it resolves to an existing file on disk;
                // otherwise fall back to IShellItemImageFactory (handles system DLL search paths / fallbacks).
                return IsExistingFile(target.IconPath)
                    ? TryExtractIconFromFile(target.IconPath, target.IconIndex, size)
                    : null;
            }
            if (target.TargetPath.Length > 0
                && target.TargetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && IsExistingFile(target.TargetPath))
                return TryExtractIconFromFile(target.TargetPath, target.IconIndex, size);
            return null;
        }
        string ext = Path.GetExtension(path);
        if ((ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
            && IsExistingFile(path))
            return TryExtractIconFromFile(path, 0, size);
        return null;
    }

    private static bool IsExistingFile(string path)
    {
        try { return Path.IsPathRooted(path) && File.Exists(path); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo32
    {
        public BITMAPINFOHEADER Header;
        public uint Pad0, Pad1, Pad2;
    }

    private static unsafe IconPixels? TryExtractIconFromFile(string file, int index, int size)
    {
        uint count = Native.PrivateExtractIconsW(file, index, size, size, out nint hIcon, out _, 1, 0);
        if (count == 0 || count == uint.MaxValue || hIcon == 0)
        {
            if (hIcon != 0) Native.DestroyIcon(hIcon);
            return null;
        }
        try
        {
            if (!Native.GetIconInfo(hIcon, out ICONINFO ii)) return null;
            try
            {
                if (ii.hbmColor == 0) return null; // monochrome icon: let shell image factory render it
                BITMAP bm;
                if (Native.GetObjectW(ii.hbmColor, sizeof(BITMAP), &bm) == 0) return null;
                int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
                if (w is <= 0 or > 512 || h is <= 0 or > 512) return null;

                nint dc = Native.GetDC(0);
                if (dc == 0) return null;
                try
                {
                    var colorBi = CreateTopDown32BppHeader(w, h);
                    var bits = new byte[w * h * 4];
                    fixed (byte* pBits = bits)
                    {
                        if (Native.GetDIBits(dc, ii.hbmColor, 0, (uint)h, pBits, &colorBi.Header, 0 /*DIB_RGB_COLORS*/) == 0)
                            return null;
                    }

                    bool hasAlpha = false;
                    for (int i = 3; i < bits.Length; i += 4)
                    {
                        if (bits[i] != 0) { hasAlpha = true; break; }
                    }

                    if (hasAlpha)
                    {
                        FixAlpha(bits);
                    }
                    else if (ii.hbmMask != 0
                        && Native.GetObjectW(ii.hbmMask, sizeof(BITMAP), &bm) != 0
                        && bm.bmWidth == w && Math.Abs(bm.bmHeight) == h)
                    {
                        var maskBi = CreateTopDown32BppHeader(w, h);
                        var mask = new byte[w * h * 4];
                        fixed (byte* pMask = mask)
                        {
                            if (Native.GetDIBits(dc, ii.hbmMask, 0, (uint)h, pMask, &maskBi.Header, 0) != 0)
                            {
                                for (int i = 0; i < bits.Length; i += 4)
                                {
                                    if (mask[i] != 0) { bits[i] = 0; bits[i + 1] = 0; bits[i + 2] = 0; bits[i + 3] = 0; }
                                    else bits[i + 3] = 255;
                                }
                            }
                            else FixAlpha(bits);
                        }
                    }
                    else
                    {
                        FixAlpha(bits);
                    }

                    return new IconPixels(w, h, bits);
                }
                finally
                {
                    Native.ReleaseDC(0, dc);
                }
            }
            finally
            {
                if (ii.hbmColor != 0) Native.DeleteObject(ii.hbmColor);
                if (ii.hbmMask != 0) Native.DeleteObject(ii.hbmMask);
            }
        }
        finally
        {
            Native.DestroyIcon(hIcon);
        }
    }

    private static unsafe BitmapInfo32 CreateTopDown32BppHeader(int w, int h) => new()
    {
        Header = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = w,
            biHeight = -h, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        },
    };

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
    /// Normalises image-factory output to premultiplied BGRA, which Direct2D and UpdateLayeredWindow
    /// require. Providers disagree: some return opaque bitmaps with alpha = 0 everywhere (treat as
    /// opaque), many icons come back with *straight* alpha. Straight alpha is detectable because a
    /// colour channel exceeds alpha, which is impossible for premultiplied data. Left as-is it
    /// produces coloured fringes on transparent fences.
    /// </summary>
    internal static void FixAlpha(Span<byte> bgra)
    {
        bool anyAlpha = false, straight = false;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (a != 0) anyAlpha = true;
            if (bgra[i] > a || bgra[i + 1] > a || bgra[i + 2] > a) straight = true;
        }
        if (!anyAlpha)
        {
            for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
            return;
        }
        if (!straight) return;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            bgra[i] = (byte)((bgra[i] * a + 127) / 255);
            bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
            bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _queue.CompleteAdding();
    }
}
