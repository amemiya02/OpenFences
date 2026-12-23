using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using OpenFences.Core;
using OpenFences.Interop;

namespace OpenFences.Rendering;

/// <summary>
/// The pixels of a window, put together from pictures. Direct2D can draw on it too, through its DC, but that
/// costs a millisecond before the first shape: it copies the whole surface back and forth.
/// </summary>
public sealed unsafe class Canvas : IDisposable
{
    private nint _bitmap, _former;
    private uint* _bits;
    private int _stride, _rows;

    public nint Dc { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>What is on it is lost when it has to grow.</summary>
    public void Resize(int width, int height)
    {
        (Width, Height) = (Math.Max(1, width), Math.Max(1, height));
        if (Width <= _stride && Height <= _rows) return;
        int stride = Math.Max(Width, _stride), rows = Math.Max(Height, _rows);
        Free();
        var bih = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = stride, biHeight = -rows, biPlanes = 1, biBitCount = 32,
        };
        nint screen = Native.GetDC(0);
        Dc = Native.CreateCompatibleDC(screen);
        _bitmap = Native.CreateDIBSection(screen, &bih, 0, out nint bits, 0, 0);
        Native.ReleaseDC(0, screen);
        if (Dc == 0 || _bitmap == 0) { Free(); throw new OutOfMemoryException($"No {stride} × {rows} bitmap."); }
        _bits = (uint*)bits;
        (_stride, _rows) = (stride, rows);
        _former = Native.SelectObject(Dc, _bitmap);
    }

    public Span<uint> Row(int y)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)_rows, nameof(y));
        return new(_bits + y * _stride, Width);
    }

    /// <summary>Takes over the whole picture of a canvas of the same size.</summary>
    public void Copy(Canvas from)
    {
        for (int y = 0; y < Height; y++) from.Row(y).CopyTo(Row(y));
    }

    /// <summary>Lays a frame around the canvas: its corners as they are, its middle row and column as often as necessary.</summary>
    public void BlendFrame(Picture frame)
    {
        int corner = frame.Width / 2, last = frame.Width - 1;
        var all = new RectI(0, 0, Width, Height);
        for (int y = 0; y < Height; y++)
        {
            var from = frame.Row(y < corner ? y : Math.Max(corner, last - (Height - 1 - y)));
            var to = Row(y);
            Over(from[..corner], to);
            if (from[corner] != 0) Fill(new RectI(corner, y, Width - 2 * corner, 1), from[corner], all);
            Over(from[^corner..], to[^corner..]);
        }
    }

    /// <summary>Lays a picture over what is there.</summary>
    public void Blend(Picture p, int x, int y, RectI clip)
    {
        var r = Visible(p, x, y, clip);
        for (int row = r.Y; row < r.Bottom; row++) Over(p.Row(row - y).Slice(r.X - x, r.W), Row(row)[r.X..]);
    }

    /// <summary>Lays a colour over a rectangle.</summary>
    /// <param name="colour">Premultiplied BGRA.</param>
    public void Fill(RectI area, uint colour, RectI clip)
    {
        var r = area.Intersect(clip).Intersect(new RectI(0, 0, Width, Height));
        if (r.IsEmpty) return;
        Span<uint> line = stackalloc uint[Math.Min(r.W, 256)];
        line.Fill(colour);
        for (int row = r.Y; row < r.Bottom; row++)
            for (int x = r.X; x < r.Right; x += line.Length) Over(line[..Math.Min(line.Length, r.Right - x)], Row(row)[x..]);
    }

    private RectI Visible(Picture p, int x, int y, RectI clip) =>
        new RectI(x, y, p.Width, p.Height).Intersect(clip).Intersect(new RectI(0, 0, Width, Height));

    /// <summary>Source over destination, both premultiplied; four pixels at a time.</summary>
    internal static void Over(ReadOnlySpan<uint> from, Span<uint> to)
    {
        if (to.Length < from.Length) throw new ArgumentException("Too short.", nameof(to));
        ref uint s = ref MemoryMarshal.GetReference(from), d = ref MemoryMarshal.GetReference(to);
        var even = Vector128.Create(0x00FF00FFu);
        var half = Vector128.Create((ushort)128);
        nuint i = 0, n = (nuint)from.Length;
        for (; i + 4 <= n; i += 4)
        {
            var src = Vector128.LoadUnsafe(ref s, i);
            var alpha = src >>> 24;
            if (alpha == Vector128<uint>.Zero) continue;
            var rest = Vector128.Create(255u) - alpha;
            var factor = (rest | rest << 16).AsUInt16();
            var dst = Vector128.LoadUnsafe(ref d, i);
            var rb = (dst & even).AsUInt16() * factor + half;
            var ag = (dst >>> 8 & even).AsUInt16() * factor + half;
            rb = (rb + (rb >>> 8)) >>> 8;
            ag = ag + (ag >>> 8) & Vector128.Create((ushort)0xFF00);
            (src + (rb | ag).AsUInt32()).StoreUnsafe(ref d, i);
        }
        for (; i < n; i++)
        {
            uint src = from[(int)i], rest = 255 - (src >> 24), dst = to[(int)i];
            uint rb = (dst & 0xFF00FF) * rest + 0x800080, ag = (dst >> 8 & 0xFF00FF) * rest + 0x800080;
            rb = rb + (rb >> 8 & 0xFF00FF) >> 8 & 0xFF00FF;
            ag = ag + (ag >> 8 & 0xFF00FF) & 0xFF00FF00;
            to[(int)i] = src + (rb | ag);
        }
    }

    /// <summary>Shows it in a layered window, which gets its size.</summary>
    public void Present(nint hwnd)
    {
        var size = new SIZE(Width, Height);
        var origin = new POINT(0, 0);
        var blend = new BLENDFUNCTION { BlendOp = Native.AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = Native.AC_SRC_ALPHA };
        Native.UpdateLayeredWindow(hwnd, 0, null, &size, Dc, &origin, 0, &blend, Native.ULW_ALPHA);
    }

    /// <summary>Developer aid: writes the picture as "W H\n" + BGRA bytes (see OPENFENCES_DUMP).</summary>
    public void Dump(string path)
    {
        using var file = File.Create(path);
        file.Write(System.Text.Encoding.ASCII.GetBytes($"{Width} {Height}\n"));
        for (int y = 0; y < Height; y++) file.Write(MemoryMarshal.AsBytes(Row(y)));
    }

    private void Free()
    {
        if (Dc != 0) { Native.SelectObject(Dc, _former); Native.DeleteDC(Dc); Dc = 0; }
        if (_bitmap != 0) { Native.DeleteObject(_bitmap); _bitmap = 0; }
        _bits = null;
        _stride = _rows = 0; // the next one is made anew, whatever its size
    }

    public void Dispose() => Free();
}
