using OpenFences.Core;

namespace OpenFences.Desktop;

/// <summary>
/// Remembers which files were already around, by what they are (<see cref="FileIdentity"/>) rather
/// than by name. The auto-collector only knows names, so without this a renamed desktop item, or a
/// file cut from a fence and pasted on the desktop, would look new and be moved into a fence.
///
/// An item that arrived within the last minute stays "new" when it is renamed: Explorer's
/// New ▸ Text Document is created first and named afterwards.
/// </summary>
internal sealed class ItemHistory(Func<string, FileIdentity?> identify, Func<string, bool> exists)
{
    // A deleted item can come back (Undo, Recycle Bin): remember it long enough to know it again.
    private const long FreshMs = 60_000, GoneGraceMs = 10_000, ForgetMs = 24 * 60 * 60_000;

    private sealed class Entry
    {
        public FileIdentity? Id;
        public long FirstSeen; // 0 = was already there
        public long GoneAt;    // 0 = still there
        public bool OnDesktop;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes in the current state and returns the desktop paths that look new but are older files.
    /// </summary>
    /// <param name="fenced">Files in fences: never new, wherever they turn up next.</param>
    /// <param name="armed">False: everything on the desktop counts as already there.</param>
    public List<string> Update(IEnumerable<string> desktop, IEnumerable<string> fenced, long nowMs, bool armed)
    {
        // Compare with the ids from before this update: saving "a.txt" can turn the old file into
        // "a.txt.bak" and put a new one in its place, both in the same step.
        var known = new Dictionary<FileIdentity, long>();
        foreach (var e in _entries.Values)
            if (e.Id is { } id) known[id] = known.TryGetValue(id, out long other) ? Math.Min(other, e.FirstSeen) : e.FirstSeen;

        long Since(FileIdentity? id) => id is { } i && known.TryGetValue(i, out long since) ? (IsNew(since, nowMs) ? since : 0) : nowMs;

        var old = new List<string>();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void See(string path, bool onDesktop)
        {
            // A finished download is new, although the browser wrote it as "x.crdownload" before.
            if (ItemClassifier.IsIncomplete(path) || !present.Add(path)) return;
            var id = identify(path);
            if (_entries.TryGetValue(path, out var e))
            {
                if (armed && onDesktop && e.GoneAt != 0 && nowMs - e.GoneAt >= GoneGraceMs)
                {
                    // The same file again (Undo) is as old as it was; another file of that name is a new one.
                    if (id is not null && e.Id is not null && id != e.Id) e.FirstSeen = Since(id);
                    if (!IsNew(e.FirstSeen, nowMs)) old.Add(path);
                }
                e.Id = id ?? e.Id;
                e.GoneAt = 0;
                e.OnDesktop = onDesktop;
                return;
            }
            long first = !armed || !onDesktop ? 0 : Since(id);
            if (first == 0 && armed && onDesktop) old.Add(path);
            _entries[path] = new Entry { Id = id, FirstSeen = first, OnDesktop = onDesktop };
        }
        foreach (var p in desktop) See(p, onDesktop: true);
        foreach (var p in fenced) See(p, onDesktop: false);

        foreach (var (path, e) in _entries.ToList())
        {
            if (present.Contains(path)) continue;
            // Explorer's list can be incomplete: what is still on the disk isn't gone.
            if (e.GoneAt == 0) { if (!exists(path)) e.GoneAt = nowMs; }
            else if (nowMs - e.GoneAt > ForgetMs && !exists(path)) _entries.Remove(path);
        }
        return old;
    }

    /// <summary>The shell reported a rename. True when <paramref name="to"/> is an older item, not a new one.</summary>
    public bool Renamed(string from, string to, long nowMs)
    {
        if (ItemClassifier.IsIncomplete(from) || !_entries.Remove(from, out var e)) return false;
        // Many programs save by renaming the old file and writing a new one under its name: that name has
        // only just vanished and is as old as before when it comes back.
        if (!from.Equals(to, StringComparison.OrdinalIgnoreCase))
            _entries[from] = new Entry { Id = e.Id, FirstSeen = e.FirstSeen, OnDesktop = e.OnDesktop, GoneAt = nowMs };
        _entries[to] = e;
        e.GoneAt = 0;
        return !IsNew(e.FirstSeen, nowMs);
    }

    /// <summary>OpenFences put it there: old from now on, whatever it is renamed to.</summary>
    public void MarkOld(string path, long nowMs)
    {
        if (_entries.TryGetValue(path, out var e)) e.FirstSeen = 0;
        else _entries[path] = new Entry { GoneAt = nowMs, OnDesktop = true }; // possibly not there yet
    }

    /// <summary>
    /// Gone for a moment only: many programs save by deleting the file and writing it again, which
    /// must not turn an old desktop file into a new one.
    /// </summary>
    public bool JustVanished(string path, long nowMs) =>
        _entries.TryGetValue(path, out var e) && e.GoneAt != 0 && nowMs - e.GoneAt < GoneGraceMs;

    /// <summary>Milliseconds until the last <see cref="JustVanished"/> item counts as gone; 0 = none.</summary>
    public long GraceLeft(long nowMs) =>
        _entries.Values.Where(e => e.OnDesktop && e.GoneAt != 0).Select(e => Math.Max(0, e.GoneAt + GoneGraceMs - nowMs)).DefaultIfEmpty().Max();

    private static bool IsNew(long firstSeen, long nowMs) => firstSeen != 0 && nowMs - firstSeen <= FreshMs;
}
