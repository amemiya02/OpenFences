using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>
/// An immutable, thread-agnostic copy of an ITEMIDLIST. Because desktop children are root-level
/// items, a desktop-relative child PIDL is also a valid absolute PIDL, which lets every layer
/// (Explorer's IFolderView, in-proc IShellFolder, ShellExecute, image factory) share one identity.
/// </summary>
public sealed class Pidl : IEquatable<Pidl>
{
    private readonly byte[] _bytes;
    private readonly int _hash;

    private Pidl(byte[] bytes)
    {
        _bytes = bytes;
        var h = new HashCode();
        h.AddBytes(bytes);
        _hash = h.ToHashCode();
    }

    public int Length => _bytes.Length;

    /// <summary>Copies a native PIDL (does not free it).</summary>
    public static unsafe Pidl FromNative(nint p)
    {
        uint size = Native.ILGetSize(p);
        var bytes = new byte[size];
        new ReadOnlySpan<byte>((void*)p, (int)size).CopyTo(bytes);
        return new Pidl(bytes);
    }

    /// <summary>Copies a native PIDL and frees it with CoTaskMemFree.</summary>
    public static Pidl FromNativeAndFree(nint p)
    {
        try { return FromNative(p); } finally { Native.CoTaskMemFree(p); }
    }

    public static Pidl FromBytes(ReadOnlySpan<byte> bytes) => new(bytes.ToArray());

    /// <summary>Absolute PIDL of a file-system path, or null.</summary>
    public static Pidl? FromPath(string path) =>
        Native.SHParseDisplayName(path, 0, out nint p, 0, out _) >= 0 && p != 0 ? FromNativeAndFree(p) : null;

    /// <summary>Offset of the last item id, or -1 for the empty PIDL (the desktop root).</summary>
    private int LastIdOffset()
    {
        int off = 0, last = -1;
        while (off + 2 <= _bytes.Length)
        {
            int cb = BitConverter.ToUInt16(_bytes, off);
            if (cb == 0) break;
            last = off;
            off += cb;
        }
        return last;
    }

    /// <summary>True for a root-level item (a single item id): a direct child of the desktop root.</summary>
    public bool IsDesktopChild
    {
        get
        {
            if (_bytes.Length < 2) return false;
            int cb = BitConverter.ToUInt16(_bytes, 0);
            return cb > 0 && cb + 2 <= _bytes.Length && BitConverter.ToUInt16(_bytes, cb) == 0;
        }
    }

    /// <summary>The containing folder (the empty PIDL for desktop children).</summary>
    public Pidl Parent
    {
        get
        {
            int last = LastIdOffset();
            var b = new byte[Math.Max(0, last) + 2]; // keeps everything before the last id + terminator
            if (last > 0) Array.Copy(_bytes, b, last);
            return new Pidl(b);
        }
    }

    /// <summary>The last item id as a single-level (child) PIDL.</summary>
    public Pidl Last
    {
        get
        {
            int last = LastIdOffset();
            if (last < 0) return this;
            int cb = BitConverter.ToUInt16(_bytes, last);
            var b = new byte[cb + 2];
            Array.Copy(_bytes, last, b, 0, cb);
            return new Pidl(b);
        }
    }

    public bool IsEmpty => _bytes.Length <= 2;

    /// <summary>parent + child (child relative to parent).</summary>
    public static Pidl Combine(Pidl parent, Pidl child)
    {
        int pl = Math.Max(0, parent._bytes.Length - 2);
        var b = new byte[pl + child._bytes.Length];
        Array.Copy(parent._bytes, b, pl);
        Array.Copy(child._bytes, 0, b, pl, child._bytes.Length);
        return new Pidl(b);
    }

    /// <summary>Pins the bytes so they can be passed to native code as a PIDL pointer.</summary>
    public unsafe PinnedPidl Pin() => new(_bytes);

    public bool Equals(Pidl? other) => other is not null && _hash == other._hash && _bytes.AsSpan().SequenceEqual(other._bytes);
    public override bool Equals(object? obj) => obj is Pidl p && Equals(p);
    public override int GetHashCode() => _hash;

    public readonly unsafe struct PinnedPidl : IDisposable
    {
        private readonly System.Runtime.InteropServices.GCHandle _handle;
        public PinnedPidl(byte[] bytes) => _handle = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
        public nint Ptr => _handle.AddrOfPinnedObject();
        public void Dispose() => _handle.Free();
    }
}

/// <summary>Pins a set of PIDLs and exposes them as a native PCUITEMID_CHILD_ARRAY.</summary>
public sealed unsafe class PidlArray : IDisposable
{
    private readonly Pidl.PinnedPidl[] _pins;
    private readonly nint[] _ptrs;
    private System.Runtime.InteropServices.GCHandle _arrHandle;

    public PidlArray(IReadOnlyList<Pidl> pidls)
    {
        _pins = new Pidl.PinnedPidl[pidls.Count];
        _ptrs = new nint[pidls.Count];
        for (int i = 0; i < pidls.Count; i++) { _pins[i] = pidls[i].Pin(); _ptrs[i] = _pins[i].Ptr; }
        _arrHandle = System.Runtime.InteropServices.GCHandle.Alloc(_ptrs, System.Runtime.InteropServices.GCHandleType.Pinned);
    }

    public uint Count => (uint)_ptrs.Length;
    public nint* Ptr => (nint*)_arrHandle.AddrOfPinnedObject();

    public void Dispose()
    {
        if (_arrHandle.IsAllocated) _arrHandle.Free();
        foreach (var p in _pins) p.Dispose();
    }
}
