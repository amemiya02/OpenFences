using System.Text;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Rendering;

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

    private readonly Dictionary<string, List<(int Size, long Stamp, Picture Px)>> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The icons (one per size) of an item whose file and target look like <paramref name="stamp"/> now.</summary>
    public List<(int Size, Picture Px)> Find(string name, long stamp) =>
        _entries.TryGetValue(name, out var icons) ? icons.Where(i => i.Stamp == stamp).Select(i => (i.Size, i.Px)).ToList() : [];

    public static IconCache Load(string path)
    {
        var cache = new IconCache();
        try
        {
            if (!File.Exists(path)) return cache;
            using var r = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
            if (r.ReadUInt32() != Magic || r.ReadInt32() != Version) return cache;
            int n = r.ReadInt32();
            for (int i = 0; i < n && i < MaxEntries; i++)
            {
                string name = r.ReadString();
                int size = r.ReadInt32(), w = r.ReadInt32(), h = r.ReadInt32();
                long stamp = r.ReadInt64();
                if (w is <= 0 or > 512 || h is <= 0 or > 512) break; // corrupt: keep what was read
                var px = r.ReadBytes(w * h * 4);
                if (px.Length != w * h * 4) break;
                if (!cache._entries.TryGetValue(name, out var icons)) cache._entries[name] = icons = new(1);
                icons.Add((size, stamp, new Picture(w, h, px)));
            }
        }
        catch (Exception ex) // corrupt or unreadable: start empty, never fail start-up over a cache
        {
            Log.Info($"Icon cache unreadable ({ex.GetType().Name}: {ex.Message}); icons are extracted fresh.");
            cache._entries.Clear();
            try { File.Delete(path); } catch (Exception) { /* rewritten on the next save anyway */ }
        }
        return cache;
    }

    /// <summary>Writes a cache with exactly these icons (the ones fences show now).</summary>
    public static void Save(string path, IReadOnlyList<CachedIcon> icons)
    {
        string tmp = path + ".tmp";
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
                    var (name, size, px, stamp) = icons[i];
                    w.Write(name);
                    w.Write(size);
                    w.Write(px.Width);
                    w.Write(px.Height);
                    w.Write(stamp ?? ItemFacts.Read(name).Stamp);
                    w.Write(px.Bgra);
                }
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Info($"Saving the icon cache failed: {ex.Message}");
        }
    }
}

/// <param name="Stamp">See <see cref="ItemFacts"/>; null = not known.</param>
internal readonly record struct CachedIcon(string Name, int Size, Picture Px, long? Stamp = null);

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
    /// <param name="known">Read earlier: a shortcut's target is still the same if its last write is.</param>
    public static ItemFacts Read(string path, ItemFacts known = default)
    {
        var (stamp, write) = FileStamp(path);
        if (stamp == 0 || !Desktop.DesktopStorage.IsShortcut(path)) return new ItemFacts(path, write, null, false, stamp);
        bool locked = false;
        var target = known.WriteTicks == write ? known.Target : ShellOps.ReadShortcutTarget(path, out locked);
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
