using System.Text;
using OpenFences.App;

namespace OpenFences.Shell;

/// <summary>
/// Fence icons from the previous session, so a fence is complete the moment it appears instead of
/// filling in while the shell extracts icons. Right after sign-in, with a dozen apps starting at
/// once, extraction was measured at 9.8 s for 33 icons (0.5 s warm).
///
/// Cached icons are only a first paint: every icon is still extracted fresh in the background and
/// replaces the cached one. An entry is used only while the item's file is unchanged (size and
/// last-write time), so a different file that took over the name never shows a stale icon.
/// </summary>
internal sealed class IconCache
{
    private const uint Magic = 0x4349464F; // "OFIC"
    private const int Version = 1;
    private const int MaxEntries = 2048;

    private readonly string _path;
    private readonly Dictionary<(string Name, int Size), (long Stamp, IconPixels Px)> _entries;

    private IconCache(string path, Dictionary<(string, int), (long, IconPixels)> entries)
    {
        _path = path;
        _entries = entries;
    }

    /// <summary>
    /// Changes whenever the file is replaced or rewritten — and for shortcuts (.lnk/.url), also
    /// whenever the shortcut's target executable or custom icon file changes (e.g. an app updates
    /// its exe in place without rewriting the .lnk). Returns 0 for virtual items (This PC, …).
    /// </summary>
    public static long StampOf(string name)
    {
        long stamp = RawFileStamp(name);
        if (stamp == 0) return 0;
        if (Desktop.DesktopStorage.IsShortcut(name) && ShellOps.ReadShortcutTarget(name) is { } target)
        {
            if (target.IconPath.Length > 0)
                stamp ^= HashMix(RawFileStamp(target.IconPath));
            if (target.TargetPath.Length > 0)
                stamp ^= HashMix(RawFileStamp(target.TargetPath) * 31L);
            stamp |= 1;
        }
        return stamp;
    }

    internal static long RawFileStamp(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return 0;
            var fi = new FileInfo(path);
            if (fi.Exists) return (fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 1)) | 1;
            var di = new DirectoryInfo(path);
            if (di.Exists) return di.LastWriteTimeUtc.Ticks | 1;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        return 0;
    }

    private static long HashMix(long x) => (x << 13) ^ (long)((ulong)x >> 7);

    public IconPixels? Get(string name, int size) =>
        _entries.TryGetValue((name, size), out var e) && e.Stamp == StampOf(name) ? e.Px : null;

    private sealed class KeyComparer : IEqualityComparer<(string Name, int Size)>
    {
        public static readonly KeyComparer Instance = new();
        public bool Equals((string Name, int Size) x, (string Name, int Size) y) =>
            x.Size == y.Size && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Name, int Size) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name), obj.Size);
    }

    public static IconCache Load(string path)
    {
        var entries = new Dictionary<(string, int), (long, IconPixels)>(KeyComparer.Instance);
        try
        {
            if (File.Exists(path))
            {
                using var r = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
                if (r.ReadUInt32() == Magic && r.ReadInt32() == Version)
                {
                    int n = r.ReadInt32();
                    for (int i = 0; i < n && i < MaxEntries; i++)
                    {
                        string name = r.ReadString();
                        int size = r.ReadInt32(), w = r.ReadInt32(), h = r.ReadInt32();
                        long stamp = r.ReadInt64();
                        if (w is <= 0 or > 512 || h is <= 0 or > 512) break; // corrupt: keep what was read
                        var px = r.ReadBytes(w * h * 4);
                        if (px.Length != w * h * 4) break;
                        entries[(name, size)] = (stamp, new IconPixels(w, h, px));
                    }
                }
            }
        }
        catch (Exception ex) // corrupt or unreadable: start empty, never fail start-up over a cache
        {
            Log.Info($"Icon cache unreadable ({ex.GetType().Name}: {ex.Message}); icons are extracted fresh.");
            entries.Clear();
            try { File.Delete(path); } catch (Exception) { /* rewritten on the next save anyway */ }
        }
        return new IconCache(path, entries);
    }

    /// <summary>Replaces the cache with exactly these icons (the ones fences show now).</summary>
    public void Save(IReadOnlyList<(string Name, int Size, IconPixels Px)> icons)
    {
        string tmp = _path + ".tmp";
        try
        {
            using (var w = new BinaryWriter(File.Create(tmp), Encoding.UTF8))
            {
                w.Write(Magic);
                w.Write(Version);
                int n = Math.Min(icons.Count, MaxEntries);
                w.Write(n);
                for (int i = 0; i < n; i++)
                {
                    var (name, size, px) = icons[i];
                    w.Write(name);
                    w.Write(size);
                    w.Write(px.Width);
                    w.Write(px.Height);
                    w.Write(StampOf(name));
                    w.Write(px.Bgra);
                }
            }
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Info($"Saving the icon cache failed: {ex.Message}");
        }
    }
}
