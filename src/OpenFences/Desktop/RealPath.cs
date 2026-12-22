using OpenFences.Interop;

namespace OpenFences.Desktop;

/// <summary>What a path really is on disk: volume serial number + file id. Survives a rename.</summary>
internal readonly record struct FileIdentity(uint Volume, ulong Index)
{
    /// <summary>Null when the item is gone or can't be opened. Never blocks other programs' access.</summary>
    public static unsafe FileIdentity? Of(string path)
    {
        nint h = Native.OpenForMetadata(path);
        if (h == Native.INVALID_HANDLE) return null;
        try
        {
            BY_HANDLE_FILE_INFORMATION info;
            return Native.GetFileInformationByHandle(h, &info)
                ? new FileIdentity(info.dwVolumeSerialNumber, (ulong)info.nFileIndexHigh << 32 | info.nFileIndexLow)
                : null;
        }
        finally { Native.CloseHandle(h); }
    }
}

/// <summary>
/// Compares folders by what they are, not by how they are spelled: short names, junctions, subst
/// drives, "\\localhost\C$" and case can all disguise the storage folder or the real Desktop.
/// </summary>
internal static class RealPath
{
    /// <summary>The path with links resolved (as far as it exists), without a trailing separator.</summary>
    public static string Resolve(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), rest = "";
        for (string? p = full; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            if (Native.FinalPath(p) is { } final) return rest.Length == 0 ? final : Path.Join(final, rest);
            rest = rest.Length == 0 ? Path.GetFileName(p) : Path.Join(Path.GetFileName(p), rest);
        }
        return full;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or lies anywhere inside it.</summary>
    public static bool IsSameOrInside(string path, string folder)
    {
        string real = Resolve(path), realFolder = Resolve(folder);
        var id = FileIdentity.Of(realFolder);
        for (string? p = real; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            if (p.Equals(realFolder, StringComparison.OrdinalIgnoreCase)) return true;
            if (id is not null && FileIdentity.Of(p) == id) return true;
        }
        return false;
    }
}
