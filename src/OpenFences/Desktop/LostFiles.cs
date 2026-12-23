using OpenFences.App;
using OpenFences.Model;

namespace OpenFences.Desktop;

/// <summary>
/// Safety net: a file in storage that no fence lists can't be seen anywhere. That happens when Explorer's
/// Replace/Skip question is answered long after a drop, or when a program saves a file next to a fenced
/// document. A fence shows it from now on, see <see cref="StrayFinder.PlaceFor"/>. UI thread.
/// </summary>
internal sealed class LostFiles(Workspace space, DropArrivals arrivals, Action<IReadOnlyList<string>, FenceModel, int> adopt)
{
    /// <summary>FAT drives don't note changes in a folder's time, so there is a look now and then without a reason.</summary>
    private const int UnpromptedMs = 60_000;

    private readonly StrayFinder _finder = new();
    private bool _looking;
    private DateTime _folderWritten;
    private int _entries;
    private long _lookedAt = -UnpromptedMs;

    /// <summary>Call every few seconds. Costs one file system call while nothing happens. True: files were put on the desktop.</summary>
    public async Task<bool> LookAsync()
    {
        if (space.Storage is not { } storage || _looking || space.Ended) return false;
        if (arrivals.InMotion) { _finder.Reset(); _lookedAt = -UnpromptedMs; return false; }

        // A file can only get lost when the folder changes, or when an entry is removed without its file.
        long now = Environment.TickCount64;
        var written = Directory.GetLastWriteTimeUtc(storage.Dir);
        int entries = space.Document.Fences.Sum(f => f.Items.Count);
        if (written == _folderWritten && entries == _entries && !_finder.Undecided && now - _lookedAt < UnpromptedMs) return false;
        (_folderWritten, _entries, _lookedAt) = (written, entries, now);

        _looking = true;
        try
        {
            var claimed = new HashSet<string>(space.Document.AllItems, StringComparer.OrdinalIgnoreCase);
            var found = await Task.Run(() => _finder.Look(storage, claimed)); // opens files
            if (found.Count == 0 || space.Ended || arrivals.InMotion) return false; // next time
            bool expelled = false;
            foreach (var stray in found) expelled |= Rescue(stray, storage);
            return expelled;
        }
        catch (Exception ex) { Log.Error("Looking for lost files in the storage folder failed", ex); return false; }
        finally { _looking = false; }
    }

    private bool Rescue(Stray stray, DesktopStorage storage)
    {
        string p = stray.Path, name = Path.GetFileName(p);
        if (space.Document.IsFenced(p) || storage.IsAside(p) || !DesktopStorage.Exists(p)) return false;
        var (drop, waiting) = arrivals.OwnerOf(p);
        if (waiting) return false; // takes it itself, or ends soon
        var (fence, toDesktop) = StrayFinder.PlaceFor(stray, drop, space.Document.Fences, storage.InsideDesktop);
        if (fence is not null)
        {
            Log.Info($"'{name}' was in the storage folder but in no fence; showing it in '{fence.Title}'.");
            if (!space.InStorage.ContainsKey(p)) space.Rescan();
            adopt([p], fence, int.MaxValue);
            return false;
        }
        if (!toDesktop) return false;
        if (space.Expel(p) is not { } back) { _finder.Postpone(p); return false; }
        Log.Info($"'{name}' was in the storage folder and there is no fence to show it; moved back to the desktop as '{Path.GetFileName(back)}'.");
        return true;
    }
}
