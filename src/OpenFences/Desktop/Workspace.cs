using OpenFences.App;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Shell;

namespace OpenFences.Desktop;

/// <summary>
/// Which item is where: the layout, the storage folder and Explorer's desktop, and every file move between
/// them. Members are for the UI thread, except where noted.
/// </summary>
/// <param name="recycle">Sends a file to the Recycle Bin; tests must not do that for real.</param>
internal sealed class Workspace(LayoutStore store, LayoutDocument document, Func<string, bool>? recycle = null)
{
    private Dictionary<string, DesktopItem> _desktop = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, DesktopItem> _stored = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, (int Version, IReadOnlyList<DesktopItem> Items)> _shown = [];
    private readonly HashSet<string> _cantStore = new(StringComparer.OrdinalIgnoreCase);
    private int _version;

    /// <summary>
    /// Serialises every change to storage + fence entries between the UI thread and the crash handler, which
    /// can run on any thread.
    /// </summary>
    private readonly object _gate = new();

    public LayoutDocument Document { get; } = document;
    /// <summary>Null: there is none, so fenced icons can only be parked off-screen.</summary>
    public DesktopStorage? Storage { get; private set; }
    public DesktopHandles Explorer { get; set; }
    public POINT Spacing { get; private set; } = new(76, 100);
    public int IconSize { get; private set; } = 48;
    /// <summary>OpenFences is ending: no more files go into storage.</summary>
    public bool Ended { get; private set; }

    /// <summary>Desktop icons as Explorer listed them last.</summary>
    public IReadOnlyDictionary<string, DesktopItem> OnDesktop => _desktop;
    public IReadOnlyDictionary<string, DesktopItem> InStorage => _stored;

    /// <summary>An item has a new path (from, to). Last: it stays in its fence as it is, so its icon can stay up.</summary>
    public event Action<string, string, bool>? Renamed;
    /// <summary>What was known about this path doesn't hold any more: another file, or none in a fence.</summary>
    public event Action<string>? Outdated;
    /// <summary>Any thread: this file is about to turn up on the desktop, and isn't new there.</summary>
    public event Action<string>? PutOnDesktop;
    /// <summary>Fences have other items, or a different order.</summary>
    public event Action? Changed;

    // ---- items ------------------------------------------------------------------------------

    /// <summary>A desktop icon or a stored fence item (drags between fences carry storage paths).</summary>
    public DesktopItem? Find(string path) => _stored.GetValueOrDefault(path) ?? _desktop.GetValueOrDefault(path);

    /// <summary>What a fence shows: its entries without those that aren't there right now. The same list as long as nothing changes.</summary>
    public IReadOnlyList<DesktopItem> ItemsOf(FenceModel m)
    {
        bool known = _shown.TryGetValue(m.Id, out var shown);
        if (known && shown.Version == _version) return shown.Items;
        var items = new List<DesktopItem>(m.Items.Count);
        foreach (var n in m.Items) if (Find(n) is { } it) items.Add(it);
        IReadOnlyList<DesktopItem> now = known && shown.Items.SequenceEqual(items) ? shown.Items : items;
        _shown[m.Id] = (_version, now);
        return now;
    }

    /// <summary>Fenced items still in Explorer's desktop view (not stored): these need parking.</summary>
    public List<DesktopItem> Unstored()
    {
        var list = new List<DesktopItem>();
        foreach (var item in _desktop.Values) if (Document.IsFenced(item.ParsingName)) list.Add(item);
        return list;
    }

    public void Take(DesktopSnapshot snap)
    {
        TakeDesktop(snap);
        Rescan();
    }

    public void TakeDesktop(DesktopSnapshot snap)
    {
        _desktop = snap.Items.DistinctBy(i => i.ParsingName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(i => i.ParsingName, StringComparer.OrdinalIgnoreCase);
        if (snap.Spacing.X > 0) Spacing = snap.Spacing;
        IconSize = snap.IconSize is >= 16 and <= 256 ? snap.IconSize : 48;
    }

    /// <summary>Stored items that were resolved ahead.</summary>
    public void Take(Dictionary<string, DesktopItem> stored)
    {
        foreach (var (path, item) in stored) _stored.TryAdd(path, item);
        Rescan(); // what is really there: reconciling may have moved files since
    }

    /// <summary>Looks at the storage folder again.</summary>
    public void Rescan()
    {
        _version++;
        if (Storage is null) { _stored.Clear(); return; }
        var paths = Storage.List();
        using var folder = paths.TrueForAll(_stored.ContainsKey) ? null : FolderParser.Open(Storage.Dir);
        var now = new Dictionary<string, DesktopItem>(paths.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
            if (_stored.TryGetValue(p, out var it) || (it = DesktopStorage.Resolve(p, folder)) is not null) now[p] = it;
        _stored = now;
    }

    /// <summary>The shell put another file in its place. Call <see cref="Rescan"/> afterwards.</summary>
    public void MarkReplaced(string stored)
    {
        _stored.Remove(stored);
        Outdated?.Invoke(stored);
    }

    public void NotifyChanged()
    {
        _version++;
        Changed?.Invoke();
    }

    // ---- names ------------------------------------------------------------------------------

    public static bool IsFile(string path)
    {
        try { return Path.IsPathRooted(path); }
        catch (ArgumentException) { return false; } // "::{CLSID}"
    }

    /// <summary>Where a desktop file would go in storage; null for virtual items and without storage.</summary>
    private string? PlaceFor(string desktopFile) =>
        Storage is not null && IsFile(desktopFile) && Path.GetFileName(desktopFile) is { Length: > 0 } name ? Path.Combine(Storage.Dir, name) : null;

    /// <summary>The stored file that has this desktop file's name already, or null.</summary>
    public string? NamesakeOf(string desktopFile) =>
        PlaceFor(desktopFile) is { } place && !place.Equals(desktopFile, StringComparison.OrdinalIgnoreCase) && DesktopStorage.Exists(place) ? place : null;

    /// <summary>A deleted file keeps its fence entry in case it comes back. A new file of that name must not take that entry over.</summary>
    public void DropDeadNamesakes(IEnumerable<string> incoming)
    {
        foreach (var n in incoming)
            if (PlaceFor(n) is { } place && !DesktopStorage.Exists(place)) Document.Release(place);
    }

    public bool Rename(string from, string to, bool keepIcon = false)
    {
        bool fenced = Document.Rename(from, to);
        Renamed?.Invoke(from, to, keepIcon);
        return fenced;
    }

    // ---- moving files --------------------------------------------------------------------------

    /// <summary>
    /// Moves every fenced item that is still a file in the user's Desktop folder into storage, keeping
    /// its place in the fence. Items in use stay on the desktop (parked) and are retried by the audit.
    /// </summary>
    public bool StoreFenced()
    {
        if (Storage is not { } storage) return false;
        bool moved = false;
        lock (_gate)
        {
            if (Ended) return false;
            foreach (var n in Document.AllItems.Where(storage.IsMovable).ToList())
            {
                if (storage.MoveIn(n, out string stored) == DesktopStorage.Outcome.Moved)
                {
                    _desktop.Remove(n);
                    _cantStore.Remove(n);
                    Rename(n, stored, keepIcon: true);
                    moved = true;
                }
                else if (_cantStore.Add(n))
                    Log.Info($"'{Path.GetFileName(n)}' can't be moved into storage right now (in use?); it stays parked off-screen and is retried.");
            }
            // The layout is the only record of which stored file belongs to which fence: persist now.
            if (moved) Save();
        }
        if (moved) { Rescan(); NotifyChanged(); }
        return moved;
    }

    /// <summary>
    /// A desktop item takes the place of a stored one. Everything stays as it is if one of them is in use.
    /// </summary>
    /// <param name="keepName">The new file gets the old one's name; otherwise it keeps its own.</param>
    /// <param name="replaced">Gets the old file, for <see cref="Recycle"/>.</param>
    /// <param name="now">The new item's path. One from the Public Desktop can't be moved: it stays there, to be parked.</param>
    public DesktopStorage.Outcome Replace(string stored, string incoming, bool keepName, List<string> replaced, out string now)
    {
        now = stored;
        lock (_gate)
        {
            if (Ended || Storage is not { } storage) return DesktopStorage.Outcome.Failed;
            bool movable = storage.IsMovable(incoming);
            string aside;
            if (movable && keepName)
            {
                if (storage.ReplaceItem(stored, incoming, out aside) is not DesktopStorage.Outcome.Moved and var failed) return failed;
            }
            else
            {
                if (storage.SetAside(stored, out aside) is not DesktopStorage.Outcome.Moved and var failed) return failed;
                now = incoming;
                if (movable && storage.MoveInAs(incoming, Path.GetFileName(incoming), out now) is not DesktopStorage.Outcome.Moved and var stuck)
                {
                    storage.RestoreAside(aside, stored);
                    now = stored;
                    return stuck;
                }
            }
            replaced.Add(aside);
            _stored.Remove(stored);
            if (movable) _desktop.Remove(incoming);
            Outdated?.Invoke(incoming);
            Outdated?.Invoke(stored);
            if (now != stored) { Rename(stored, now); Save(); }
            return DesktopStorage.Outcome.Moved;
        }
    }

    /// <summary>
    /// Sends replaced files to the Recycle Bin, or to the desktop if that fails. It can show a question
    /// (Recycle Bin disabled), which lets messages in: call it when everything else is done.
    /// </summary>
    public void Recycle(List<string> replaced)
    {
        foreach (var aside in replaced)
        {
            if (!(recycle ?? ShellOps.Recycle)(aside) && DesktopStorage.Exists(aside))
            {
                Log.Error($"Could not recycle the replaced item {aside}; returning it to the desktop.");
                lock (_gate) MoveOut(aside);
            }
            Storage?.ForgetAside(aside);
        }
    }

    /// <summary>
    /// Storage → desktop. The item is announced before Explorer can report it, or what the user just took
    /// out of a fence would be collected again.
    /// </summary>
    private string? MoveOut(string stored)
    {
        string? to = Storage?.MoveOut(stored);
        if (to is not null) PutOnDesktop?.Invoke(to);
        return to;
    }

    /// <summary>A stored file of no fence goes to the desktop.</summary>
    public string? Expel(string stored)
    {
        lock (_gate) return Ended ? null : MoveOut(stored);
    }

    /// <summary>
    /// Moves items back to the desktop. Their entries are for the caller to remove, except those of files
    /// that are open in another program (<c>Stuck</c>).
    /// </summary>
    public (List<string> Back, List<string> Stuck) ReturnToDesktop(IEnumerable<string> names)
    {
        List<string> back = [], stuck = [];
        lock (_gate)
        {
            foreach (var n in names)
            {
                if (Storage?.IsStored(n) == true)
                {
                    if (!DesktopStorage.Exists(n)) continue; // deleted meanwhile: nothing to bring back
                    if (MoveOut(n) is not { } to) { stuck.Add(n); continue; }
                    Rename(n, to);
                    back.Add(to);
                }
                else if (_desktop.ContainsKey(n)) // parked
                {
                    PutOnDesktop?.Invoke(n);
                    Outdated?.Invoke(n);
                    back.Add(n);
                }
            }
        }
        Rescan();
        return (back, stuck);
    }

    // ---- start and end ---------------------------------------------------------------------------

    /// <summary>The storage folder is there (or can't be used): brings the layout in line with what is in it.</summary>
    public void Open(DesktopStorage? storage)
    {
        Storage = storage;
        if (storage is null)
        {
            if (store.RecoveredFromBackup) Save(); // see below
            return;
        }
        lock (_gate)
        {
            bool doubtful = Document.ReturningFiles;
            if (doubtful && !store.RecoveredFromBackup) Log.Info("The last exit was cut off while files went back to the desktop.");
            var (repaired, resumed, returned) = StorageRecovery.Reconcile(Document, storage, store.RecoveredFromBackup);
            if (repaired > 0) Log.Info($"Repaired {repaired} corrupted '(old)' fence entry/entries.");
            if (resumed > 0) Log.Info($"Re-attached {resumed} item(s) to their fence after an interrupted move or a damaged layout.");
            // A recovered layout is written back at once, or the backup stays the only good copy until something changes.
            if (repaired > 0 || resumed > 0 || doubtful) Save();
            if (returned > 0) Log.Info($"Moved {returned} unclaimed item(s) from the storage folder back to the desktop.");
        }
    }

    /// <summary>Any thread. Waits for a file move that is under way; no further one starts.</summary>
    public void End() { lock (_gate) Ended = true; }

    /// <summary>
    /// Any thread. Moves every stored item back to the desktop; fence entries become desktop paths again.
    /// Files that are open in another program are retried for a moment, then stay in storage under their
    /// fence entry (and are picked up again on the next start). Returns those.
    /// </summary>
    public List<string> ReturnAll()
    {
        if (Storage is null) return []; // ReturningFiles stays as it is until some start finds the storage folder again
        Document.ReturningFiles = true;
        Save(); // before the first file moves
        List<string> stuck = [];
        lock (_gate)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (attempt > 0) Thread.Sleep(200);
                stuck = StorageRecovery.ReturnAll(Document, Storage, MoveOut, out _);
                if (stuck.Count == 0) break;
            }
            Document.ReturningFiles = false; // the entries are right again: the caller saves them
        }
        if (stuck.Count > 0)
            Log.Error($"{stuck.Count} fenced item(s) are in use and stay in {Storage.Dir} until the next start: {string.Join(", ", stuck.Select(Path.GetFileName))}");
        return stuck;
    }

    /// <summary>Any thread.</summary>
    public void Save()
    {
        try { store.Save(Document); }
        catch (Exception ex) { Log.Error("Saving layout failed", ex); }
    }
}
