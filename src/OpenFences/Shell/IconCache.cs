using System.Text;
using OpenFences.App;
using OpenFences.Core;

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

    public IconPixels? Get(string name, int size) =>
        Find(name, ItemFacts.Read(name).Stamp).FirstOrDefault(e => e.Size == size).Px;

    /// <summary>The icons (one per size) of an item whose file and target look like <paramref name="stamp"/> now.</summary>
    public List<(int Size, IconPixels Px)> Find(string name, long stamp) =>
        _entries.Where(e => e.Value.Stamp == stamp && e.Key.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(e => (e.Key.Size, e.Value.Px)).ToList();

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
                    w.Write(ItemFacts.Read(name).Stamp);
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

/// <summary>What decides an item's icon. Reading it opens the file and may wait for an unreachable server: not on the UI thread.</summary>
/// <param name="WriteTicks">Last write of the file itself (UTC); 0 = missing or virtual.</param>
/// <param name="Locked">The shortcut can't be read right now (an installer is writing it).</param>
/// <param name="Stamp">
/// Changes whenever the file is replaced or rewritten — and for shortcuts (.lnk/.url), also
/// whenever the shortcut's target executable or custom icon file changes (e.g. an app updates
/// its exe in place without rewriting the .lnk). 0 for missing and virtual items (This PC, …).
/// </param>
internal readonly record struct ItemFacts(string Path, long WriteTicks, ShortcutTarget? Target, bool Locked, long Stamp)
{
    /// <param name="known">Targets read earlier, valid while the shortcut's last write is the same.</param>
    public static ItemFacts Read(string path, IReadOnlyDictionary<string, (long WriteTicks, ShortcutTarget? Target)>? known = null)
    {
        var (stamp, write) = FileStamp(path);
        if (stamp == 0 || !Desktop.DesktopStorage.IsShortcut(path)) return new ItemFacts(path, write, null, false, stamp);
        bool locked = false;
        var target = known is not null && known.TryGetValue(path, out var k) && k.WriteTicks == write
            ? k.Target : ShellOps.ReadShortcutTarget(path, out locked);
        if (target is { } t)
        {
            if (t.IconPath.Length > 0) stamp ^= HashMix(FileStamp(t.IconPath).Stamp);
            if (t.TargetPath.Length > 0) stamp ^= HashMix(FileStamp(t.TargetPath).Stamp * 31L);
            stamp |= 1;
        }
        return new ItemFacts(path, write, target, locked, stamp);
    }

    private static (long Stamp, long WriteTicks) FileStamp(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !System.IO.Path.IsPathRooted(path)) return default;
            var fi = new FileInfo(path);
            if (fi.Exists) return ((fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 1)) | 1, fi.LastWriteTimeUtc.Ticks);
            var di = new DirectoryInfo(path);
            if (di.Exists) return (di.LastWriteTimeUtc.Ticks | 1, di.LastWriteTimeUtc.Ticks);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        return default;
    }

    private static long HashMix(long x) => (x << 13) ^ (long)((ulong)x >> 7);
}
