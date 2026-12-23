using OpenFences.App;
using OpenFences.Model;

namespace OpenFences.Desktop;

/// <summary>Brings the layout and the storage folder back together after a crash, an older layout or without the app running.</summary>
internal static class StorageRecovery
{
    /// <summary>
    /// Startup: every file in storage gets its fence entry back. What no fence claims returns to the desktop.
    /// </summary>
    /// <param name="recovered">
    /// The layout is an older one (<see cref="LayoutStore.RecoveredFromBackup"/>): it may still name files in
    /// storage that have been on the desktop since a normal exit. The same goes for one that says
    /// <see cref="LayoutDocument.ReturningFiles"/>.
    /// </param>
    public static (int Repaired, int Resumed, int Returned) Reconcile(LayoutDocument doc, DesktopStorage storage, bool recovered = false)
    {
        recovered |= doc.ReturningFiles;
        doc.ReturningFiles = false;
        storage.IsClaimed = doc.IsFenced; // from here on every move avoids names that some entry still uses
        int repaired = storage.RepairCorruptedAsideEntries(doc.Fences.Select(m => m.Items));
        int returned = 0, resumed = 0;
        if (recovered)
            foreach (var item in doc.AllItems.ToList())
            {
                if (!storage.IsStored(item) || DesktopStorage.Exists(item)) continue;
                string onDesk = Path.Combine(storage.DesktopDir, Path.GetFileName(item));
                if (DesktopStorage.Exists(onDesk) && !doc.IsFenced(onDesk) && doc.Rename(item, onDesk)) resumed++;
            }
        foreach (var p in storage.List())
        {
            if (doc.IsFenced(p)) continue;
            // Crash between the move into storage and saving the layout: the fence entry still
            // names the desktop path, which no longer exists. Re-attach the file to that entry.
            string was = Path.Combine(storage.DesktopDir, Path.GetFileName(p));
            if (!DesktopStorage.Exists(was) && doc.Rename(was, p)) resumed++;
            else if (storage.MoveOut(p) is not null) returned++;
        }
        return (repaired, resumed, returned);
    }

    /// <summary>
    /// A portal owns no files. Should its entry list ever hold some (edited or damaged layout), they are
    /// dropped here, before reconciling: whatever is in storage then returns to the desktop.
    /// </summary>
    public static void ClearPortalItems(LayoutDocument doc)
    {
        foreach (var m in doc.Fences.Where(m => m.IsPortal && m.Items.Count > 0))
        {
            Log.Info($"Folder portal '{m.Title}' had {m.Items.Count} fence item(s); ignoring them.");
            m.Items.Clear();
        }
    }

    /// <summary>
    /// <c>--restore-storage</c>: moves every stored item back to the desktop without starting the UI.
    /// Scheduled via RunOnce when files were still open at log-off and OpenFences won't start again.
    /// </summary>
    public static int RestoreStorage()
    {
        var store = new LayoutStore(LayoutStore.DefaultPath);
        LayoutDocument doc;
        try { doc = store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the layout the files would lose their fences.
            Log.Error("--restore-storage: the layout can't be read", ex);
            AutoStart.ScheduleStorageRestore("the layout could not be read");
            return 1;
        }
        var storage = DesktopStorage.Create();
        if (storage is null) return 1;
        var (moved, stuck) = RestoreOffline(doc, storage, store.RecoveredFromBackup, store.Save);
        Log.Info($"--restore-storage: moved {moved} item(s) back to the desktop; {stuck} still in use.");
        return stuck == 0 ? 0 : 2;
    }

    public static (int Moved, int Stuck) RestoreOffline(LayoutDocument doc, DesktopStorage storage, bool recovered, Action<LayoutDocument> save)
    {
        ClearPortalItems(doc);
        // First give every file back to the entry it belongs to, or that entry's name counts as taken.
        int returned = Reconcile(doc, storage, recovered).Returned;
        doc.ReturningFiles = true;
        save(doc);
        var stuck = ReturnAll(doc, storage, storage.MoveOut, out int moved);
        doc.ReturningFiles = false;
        save(doc);
        return (moved + returned, stuck.Count);
    }

    /// <summary>
    /// Every stored file goes back to the desktop, those of no fence too, and entries become desktop paths
    /// again. Returns the files that are open in another program: they stay, under their entry.
    /// </summary>
    /// <param name="moveOut">Moves one and returns its desktop path, or null.</param>
    public static List<string> ReturnAll(LayoutDocument doc, DesktopStorage storage, Func<string, string?> moveOut, out int moved)
    {
        storage.IsClaimed = doc.IsFenced;
        moved = 0;
        var stuck = new List<string>();
        foreach (var m in doc.Fences.ToArray()) // copies: after a crash this may run while the UI thread edits a fence
            foreach (var n in m.Items.ToArray())
            {
                if (!storage.IsStored(n) || !DesktopStorage.Exists(n)) continue;
                if (moveOut(n) is { } back) { m.Items.Replace(n, back); moved++; }
                else stuck.Add(n);
            }
        foreach (var p in storage.List())
            if (!doc.IsFenced(p) && moveOut(p) is not null) moved++;
        return stuck;
    }
}
