using OpenFences.Interop;

namespace OpenFences.Shell;

/// <summary>
/// Resolves items of one file-system folder. Parsing a full path makes the shell walk and open every
/// parent folder again for each item (measured: 5 ms per file, against 0.1 ms relative to the folder).
/// Use on the thread that created it.
/// </summary>
internal sealed unsafe class FolderParser : IDisposable
{
    private readonly Pidl _folder;
    private readonly IShellFolder _shell;

    private FolderParser(Pidl folder, IShellFolder shell) => (_folder, _shell) = (folder, shell);

    /// <summary>Null when the folder can't be opened.</summary>
    public static FolderParser? Open(string dir)
    {
        if (Pidl.FromPath(dir) is not { } folder) return null;
        using var pin = folder.Pin();
        int hr = Native.SHBindToObject(0, pin.Ptr, 0, typeof(IShellFolder).GUID, out nint p);
        return ComHelper.TryWrap<IShellFolder>(hr, p) is { } shell ? new FolderParser(folder, shell) : null;
    }

    /// <summary>Absolute PIDL of a file or folder directly in this folder, or null.</summary>
    public Pidl? Parse(string name)
    {
        fixed (char* n = name)
            return _shell.ParseDisplayName(0, 0, n, out _, out nint child, null) >= 0 && child != 0
                ? Pidl.Combine(_folder, Pidl.FromNativeAndFree(child)) : null;
    }

    public void Dispose() => ComHelper.Dispose(_shell);
}
