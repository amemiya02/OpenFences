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
