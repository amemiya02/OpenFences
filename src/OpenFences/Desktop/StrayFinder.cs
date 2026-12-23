using OpenFences.Core;
using OpenFences.Model;

namespace OpenFences.Desktop;

/// <param name="TooBig">A folder that can't be checked completely: something may still be writing into it.</param>
internal readonly record struct Stray(string Path, bool TooBig);

/// <summary>
/// Finds files in the storage folder that belong to no fence and that nobody is working on: unchanged and
/// not open for several looks. Files that are normal there for a while (downloads, lock files, hidden
/// files of an editor) are left alone.
/// </summary>
internal sealed class StrayFinder
{
    private const int QuietLooks = 3;

    private readonly DesktopProbe _probe = new();
    private Dictionary<string, (long Stamp, int Quiet)> _seen = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _reset;

    /// <summary>Starts counting again: files were on the move. Any thread.</summary>
    public void Reset() => _reset = true;

    /// <summary>There are files that may turn out to be lost at one of the next looks.</summary>
    public bool Undecided => _seen.Count > 0;

    /// <summary>It couldn't be dealt with: don't report it again for some minutes.</summary>
    public void Postpone(string path) => _seen[path] = (_seen.GetValueOrDefault(path).Stamp, -100);

    /// <summary>One look; call it every few seconds.</summary>
    public List<Stray> Look(DesktopStorage storage, IReadOnlySet<string> claimed)
    {
        if (_reset) { _reset = false; _seen.Clear(); }
        var found = new List<Stray>();
        var seen = new Dictionary<string, (long Stamp, int Quiet)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(storage.Dir)) return found; // an external drive that isn't there right now
        foreach (var p in storage.List())
        {
            if (claimed.Contains(p) || ItemClassifier.IsIncomplete(p) || _probe.Probe(p) is not { } now) continue;
            int quiet = _seen.TryGetValue(p, out var last) && last.Stamp == now.Stamp && (now.TooBig || !now.Busy) ? last.Quiet + 1 : 0;
            if (quiet >= QuietLooks) found.Add(new Stray(p, now.TooBig));
            seen[p] = (now.Stamp, quiet);
        }
        _seen = seen;
        _probe.Forget(p => !seen.ContainsKey(p));
        return found;
    }

    /// <summary>
    /// Which fence shows the file from now on. It stays where it lies, because a program may go on using it
    /// under this path: the document it was exported from, or a database that needs its journal. Only when
    /// there is no fence that could show it, it goes to the desktop. (null, false) = leave it alone.
    /// </summary>
    /// <param name="drop">The fence it was dropped into in this session (even if it is gone since), or null.</param>
    public static (FenceModel? Fence, bool ToDesktop) PlaceFor(Stray stray, FenceModel? drop, IEnumerable<FenceModel> fences, bool insideDesktop)
    {
        if (insideDesktop && drop is null) return (null, false); // synced: another PC may have it in a fence
        var normal = fences.Where(f => !f.IsPortal).ToList();
        if (normal.Count == 0) return (null, !stray.TooBig);
        if (drop is not null && normal.Contains(drop)) return (drop, false);
        return (normal.MaxBy(f => f.Items.Select(i => SharedName(stray.Path, i)).DefaultIfEmpty().Max()), false); // the first one if there is no relation
    }

    /// <summary>How closely a file is related to an item: "app.db-wal" to "app.db", "report.pdf" to "report.docx". 0 = not at all.</summary>
    private static int SharedName(string path, string item)
    {
        string name = Path.GetFileName(path), itemName = Path.GetFileName(item), stem = Path.GetFileNameWithoutExtension(item);
        if (name.StartsWith(itemName, StringComparison.OrdinalIgnoreCase)) return itemName.Length;
        return stem.Equals(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase) ? stem.Length : 0;
    }
}
