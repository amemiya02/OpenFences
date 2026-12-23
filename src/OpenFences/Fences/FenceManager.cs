using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;

namespace OpenFences.Fences;

/// <summary>
/// Owns the fence windows and brings the parts together: <see cref="Workspace"/> knows where every item is,
/// the classes in Desktop keep it in line with Explorer, and this one decides when each has its turn.
///
/// A fenced file is moved into the storage folder (<see cref="DesktopStorage"/>), so Explorer's desktop simply
/// doesn't have it. Items that can't be moved (Public Desktop, This PC, files in use) are parked off-screen
/// instead (<see cref="IconParking"/>).
///
/// Core invariant: when OpenFences is not running the desktop is a normal desktop. On exit every stored item
/// is moved back, every fenced icon is laid out where its fence was and Explorer's folder flags are restored.
/// </summary>
internal sealed class FenceManager : IDisposable
{
    private const nuint TimerAnimate = 1, TimerSave = 2, TimerRefresh = 3, TimerRender = 4, TimerReattach = 5, TimerAudit = 6,
        TimerDesktopChanged = 7, TimerCollect = 8, TimerSlowDrop = 9;
    private const int AuditMs = 3000;

    private readonly nint _host;
    private readonly SynchronizationContext _ui;
    private readonly StartupPrefetch _prefetch = StartupPrefetch.Take();
    private readonly DesktopBridge _bridge = new();
    private readonly IconLoader _loader;
    private readonly Workspace _space;
    private readonly IconParking _parking;
    private readonly DesktopRefreshHook _hook;
    private readonly ShortcutUpdates _shortcuts;
    private readonly DropArrivals _arrivals;
    private readonly LostFiles _lost;
    private readonly Adoption _adoption;
    private readonly Collecting _collecting;
    private readonly LayoutHistory _history;
    private readonly ShellRenameGuard _renames = new();
    private readonly Canvas _canvas = new();
    private Renderer? _renderer;
    private FencePainter? _painter;

    private readonly List<FenceWindow> _fences = [];
    private readonly HashSet<FenceWindow> _animating = [], _outdated = [];
    private long _lastTick;

    public LayoutDocument Document => _space.Document;
    public DesktopHandles Explorer => _space.Explorer;
    public ItemIcons Icons { get; }
    public Portals Portals { get; }
    public DesktopDropForwarder Outside { get; } = new();
    public IDropTargetHelper? DropHelper { get; }
    public int DesktopIconSize => _space.IconSize;
    /// <summary>Items that are being dragged out of a fence right now.</summary>
    public OwnDrag? Drag { get; set; }
    public bool FencesVisible { get; private set; } = true;
    /// <summary>False until start-up has created the windows of the saved fences: no fence can be added before that.</summary>
    public bool WindowsBuilt { get; private set; }
    /// <summary>False during start-up, while a fence without visible items may simply not have them yet.</summary>
    public bool ItemsKnown { get; private set; }
    public ChangeWatcher? Watcher { get; set; }
    private ChangeWatcher? _storageWatcher;

    public Renderer Renderer => _renderer ??= _prefetch.Renderer.GetAwaiter().GetResult();
    public FencePainter Painter => _painter ??= new FencePainter(Renderer);

    public sealed class OwnDrag
    {
        /// <summary>A fence has taken the items, so they didn't leave.</summary>
        public bool Taken { get; set; }
    }

    public FenceManager(nint host, SynchronizationContext ui)
    {
        _times = $"message loop window +{StartupPrefetch.SinceProcessStart()} ms, ";
        _host = host;
        _ui = ui;
        var (store, document, _) = _prefetch.Layout.GetAwaiter().GetResult();
        if (store.RecoveredFromBackup)
        {
            Log.Info("The layout file was damaged: using the last good copy (layout.json.bak).");
            document.ReturningFiles = true; // may be from before the last exit; stays noted until the storage folder can be checked
        }
        StorageRecovery.ClearPortalItems(document);

        _loader = new IconLoader(ui);
        Icons = new ItemIcons(_loader.Request, OnIconChanged);
        _space = new Workspace(store, document);
        _history = new LayoutHistory(document);
        _parking = new IconParking(_space, _bridge, RefreshIn);
        _hook = new DesktopRefreshHook(host, TimerDesktopChanged);
        _shortcuts = new ShortcutUpdates(_space, Icons.ReadTarget);
        _adoption = new Adoption(_space, ui, ConflictDialog.Show, OnItemsAdopted, ReportNotReplaced);
        _arrivals = new DropArrivals(_space, () => Outside.TargetDir ?? ShellOps.DesktopDirectory(), _adoption.Adopt);
        _lost = new LostFiles(_space, _arrivals, _adoption.Adopt);
        _collecting = new Collecting(_space, _shortcuts, _adoption.IsShownByPortal, (names, fence) => _adoption.Adopt(names, fence, int.MaxValue),
            ms => Arm(TimerCollect, Math.Clamp(ms, 10, int.MaxValue)));
        Portals = new Portals(ui, _space, OnPortalChanged);

        _space.PutOnDesktop += _collecting.MarkKnown;
        _space.Outdated += path => { Icons.Forget(path); _parking.Forget(path); };
        _space.Renamed += (from, to, keepIcon) =>
        {
            _parking.Renamed(from, to);
            Icons.Renamed(from, to, keepIcon);
            _history.Renamed(from, to);
        };
        _space.Changed += () =>
        {
            foreach (var f in _fences) f.OnItemsChanged();
            ScheduleSave();
        };
        try { DropHelper = ComHelper.Create<IDropTargetHelper>(ShellGuids.CLSID_DragDropHelper, Native.CLSCTX_INPROC_SERVER); }
        catch (COMException ex) { Log.Error("Drag image helper unavailable", ex); }
        _times += $"fence manager +{StartupPrefetch.SinceProcessStart()} ms, ";
    }

    // ---- start ------------------------------------------------------------------------------

    private string _times; // for the log
    private long _cachedIconsAt;
    private bool _startLogged, _started, _missedRefresh, _snapshotOk, _snapshotFailing;
    private Task<DesktopSnapshot>? _firstSnapshot;
    private Task<WallpaperImage>? _composing;
    private FileSystemWatcher? _sandboxWatcher;

    private void Passed(string step) => _times += $"{step} +{StartupPrefetch.SinceProcessStart()} ms, ";

    public async Task StartAsync()
    {
        Passed("main"); // the tray icon comes before this
        // Storage first: it needs no desktop, and a sign-out during the waits below must find it.
        OpenStorage(_prefetch.Storage.GetAwaiter().GetResult());
        if (_space.Ended) return; // the wait lets a sign-out in, see Shutdown
        Passed("storage checked");

        // Started by the sign-in task, OpenFences can be up before Explorer has created the desktop.
        _space.Explorer = DesktopWindows.Find();
        var waited = Stopwatch.StartNew();
        while (!Explorer.IsValid && waited.ElapsedMilliseconds < 90_000 && !_space.Ended)
        {
            await Task.Delay(100);
            _space.Explorer = DesktopWindows.Find();
        }
        if (_space.Ended) return; // signed out (or exited) while waiting
        if (waited.ElapsedMilliseconds > 300) Passed($"waited {waited.ElapsedMilliseconds} ms for the desktop");
        if (!Explorer.IsValid) Log.Error("Desktop view not found; fences will run as standalone windows.");
        else _firstSnapshot = _bridge.SnapshotAsync(); // Explorer can answer while the windows are created

        await _prefetch.Renderer;
        bool itemsReady = _prefetch.Items.IsCompleted;
        if (itemsReady) await TakeStoredItemsAsync();
        if (_space.Ended) return;
        if (_composing is null && _prefetch.Wallpaper.IsCompletedSuccessfully) Renderer.Wallpaper = _prefetch.Wallpaper.Result;
        if (Document.Fences.Count == 0) Document.Fences.Add(NewModel(L.T("Fence"), null, null));
        foreach (var m in Document.Fences.ToList()) AddWindow(m);
        WindowsBuilt = true;
        Passed("fence windows");

        // Stored items need no answer from Explorer: show them (with cached icons) right away.
        if (!itemsReady)
        {
            await TakeStoredItemsAsync();
            if (_space.Ended) return;
            foreach (var f in _fences) f.OnItemsChanged();
        }
        if (_space.InStorage.Count > 0) Passed($"{_space.InStorage.Count} stored items shown");
        StartupPrefetch.SignalShown();

        if (_composing is null && Renderer.Wallpaper is null) _ = UpdateWallpaperAsync(_prefetch.Wallpaper);
        if (_space.Storage is { } storage && Watcher is not null) _storageWatcher = new ChangeWatcher(_host, Watcher.Message, storage.Dir);
        // The first refresh compares shortcuts and stores items; give the background check of their files
        // the time it needs, but don't wait for a shortcut into a dead network share.
        await Task.WhenAny(_prefetch.Checked, Task.Delay(2000));
        TakePrefetched();
        _started = true;
        var sw = Stopwatch.StartNew();
        // Right after sign-in Explorer may not answer yet (its shell windows register late): retry.
        await RefreshAsync();
        while (!_snapshotOk && sw.ElapsedMilliseconds < 60_000 && !_space.Ended)
        {
            await Task.Delay(500);
            await RefreshAsync();
        }
        if (_space.Ended) return;
        if (_missedRefresh) RequestRefresh();
        if (!_snapshotOk) Log.Error("Explorer's desktop did not answer within 60 s; retrying on the next change.");
        Passed($"desktop read (Explorer answered in {sw.ElapsedMilliseconds} ms, {_space.OnDesktop.Count} desktop + {_space.InStorage.Count} stored items)");
        ItemsKnown = true;
        InvalidateAll(); // an empty fence may say so now
        Arm(TimerAudit, AuditMs);
        _hook.Watch(Explorer);
        if (AppPaths.SandboxDesktop is { } dir) WatchSandboxDesktop(dir);
        _collecting.StartArming();
        LogStartIfComplete();
    }

    private void OpenStorage(DesktopStorage? storage)
    {
        if (_space.Ended && _space.Storage is not null) return;
        if (storage is not null)
        {
            storage.OnInternalRename = (from, to) => _renames.Suppress(from, to, Environment.TickCount64);
            Outside.TargetDir = storage.Dir;
        }
        _space.Open(storage);
    }

    private async Task TakeStoredItemsAsync()
    {
        try { _space.Take(await _prefetch.Items); }
        catch (Exception ex) { Log.Error("Reading the stored items ahead failed", ex); _space.Rescan(); }
        Action take = () => _ui.Post(_ => TakePrefetched(), null);
        _prefetch.OnChecked = take;
        _ = _prefetch.Checked.ContinueWith(_ => take(), TaskScheduler.Default); // the last look ends it
        TakePrefetched();
    }

    private void TakePrefetched()
    {
        if (_space.Ended) return;
        bool over = _prefetch.Checked.IsCompleted;
        int before = Icons.FromLastSession;
        foreach (var (facts, icons) in _prefetch.TakeChecked()) Icons.TakePrefetched(facts, icons);
        if (over) Icons.PrefetchIsOver();
        if (Icons.FromLastSession > before) _cachedIconsAt = StartupPrefetch.SinceProcessStart();
    }

    /// <summary>One log line per start: when the fences were complete (desktop read, every icon loaded).</summary>
    private void LogStartIfComplete()
    {
        if (_startLogged || !ItemsKnown || Icons.Outstanding > 0) return;
        bool anyItems = _fences.Exists(f => !f.Model.IsPortal && ItemsOf(f.Model).Count > 0);
        if (anyItems && Icons.Requested == 0) return; // the first picture hasn't asked for icons yet
        _startLogged = true;
        string cached = Icons.FromLastSession > 0 ? $"{Icons.FromLastSession} icons from cache +{_cachedIconsAt} ms, " : "";
        Log.Info($"Startup: {_times}{cached}all {Icons.Requested} icons fresh +{StartupPrefetch.SinceProcessStart()} ms. In the background: {_prefetch.Times}.");
        var icons = Icons.ForCache(Document.IsFenced);
        if (icons.Count > 0) _ = Task.Run(() => IconCache.Save(StartupPrefetch.IconCachePath, icons)); // never replace a good cache with an empty one
    }

    /// <summary>Stand-in for <see cref="DesktopRefreshHook"/>: a sandbox's desktop is a plain folder.</summary>
    private void WatchSandboxDesktop(string dir)
    {
        _sandboxWatcher = new FileSystemWatcher(dir);
        void Changed(object _, FileSystemEventArgs e) => _ui.Post(_ => RequestRefresh(), null);
        _sandboxWatcher.Created += Changed;
        _sandboxWatcher.Deleted += Changed;
        _sandboxWatcher.Changed += Changed;
        _sandboxWatcher.Renamed += Changed;
        _sandboxWatcher.EnableRaisingEvents = true;
    }

    // ---- keeping up with the desktop --------------------------------------------------------------

    private bool _refreshing, _refreshAgain;
    private RefreshClock _refreshClock = new();
    private List<string>? _leaving;
    private long _leavingUntil;

    private void Arm(nuint timer, long ms) => Native.SetTimer(_host, timer, (uint)ms, 0);

    /// <summary>Something changed.</summary>
    public void RequestRefresh() => Arm(TimerRefresh, _refreshClock.Changed(Environment.TickCount64));
    private void RefreshIn(int ms) => Arm(TimerRefresh, _refreshClock.Within(Environment.TickCount64, ms));

    /// <summary>
    /// The user lets the shell delete, move or copy files. News of that can be late or missing, and to take
    /// it back is not for <see cref="UndoByKey"/>.
    /// </summary>
    /// <param name="leaving">Items that may be about to leave their fence.</param>
    public void OnShellWork(FenceModel fence, IReadOnlyList<string> leaving)
    {
        _history.MarkStale();
        if (fence.IsPortal) { Portals.Of(fence)?.Poke(); return; }
        if (leaving.Count == 0) return;
        _leaving = [.. leaving];
        _leavingUntil = Environment.TickCount64 + 3000;
        RequestRefresh();
    }
    /// <summary>Never throws: nobody waits for the refreshes that timers start, and start-up must go on after a failed one.</summary>
    private async Task RefreshAsync()
    {
        if (!_started) { _missedRefresh = true; return; } // StartAsync does the first one, when everything is there
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                if (await ReadDesktopAsync() is not { } snap) return;
                _space.Take(snap);

                _arrivals.Take();
                var (full, slow) = _arrivals.LookAgain;
                if (full > 0) RefreshIn(full);
                else if (slow > 0) Arm(TimerSlowDrop, slow);
                if (_leaving is not null && Environment.TickCount64 < _leavingUntil && _leaving.Exists(p => _space.Find(p) is not null)) RefreshIn(500);
                else _leaving = null;

                bool armed = _collecting.Armed;
                _shortcuts.MarkSeen(_collecting.TakeUnlisted());
                if (_shortcuts.Absorb(armed)) RefreshIn(1000);
                _space.StoreFenced(); // newly fenced files, a layout from an older version, retries
                _ = Icons.CheckFilesAsync(() => Document.AllItems.Where(Workspace.IsFile).ToList());
                foreach (var f in _fences) f.OnItemsChanged();
                _parking.RecoverOrphans();
                _parking.PlaceListed();
                _ = _collecting.RunAsync();
                _shortcuts.MarkAllSeen(armed);
                _ = _shortcuts.ForgetGoneAsync(_collecting.Folders().FirstOrDefault());
                await _parking.ParkUnstoredAsync();
            } while (_refreshAgain);
        }
        catch (Exception ex) { Log.Error("Refreshing the desktop items failed", ex); }
        finally { _refreshing = false; }
    }

    private async Task<DesktopSnapshot?> ReadDesktopAsync()
    {
        var reading = _firstSnapshot ?? _bridge.SnapshotAsync();
        _firstSnapshot = null;
        try
        {
            var snap = await reading;
            (_snapshotOk, _snapshotFailing) = (true, false);
            return snap;
        }
        catch (Exception ex)
        {
            if (!ItemsKnown) return null; // start-up tries again by itself
            if (!_snapshotFailing) Log.Error("Desktop snapshot failed; trying again every few seconds", ex);
            _snapshotFailing = true;
            RefreshIn(5_000); // whatever this refresh was for is still due
            return null;
        }
    }

    public void OnShellChange(ShellChange c)
    {
        long now = Environment.TickCount64;
        foreach (var (name, backup) in _renames.TakeReappeared(DesktopStorage.Exists, now)) Follow(backup, name);
        switch (c.Event)
        {
            case ChangeWatcher.SHCNE_RENAMEITEM or ChangeWatcher.SHCNE_RENAMEFOLDER when c is { Name1: { } from, Name2: { } to }:
                _collecting.Renamed(from, to);
                if (_renames.ShouldFollow(from, to, DesktopStorage.Exists, now) && Follow(from, to)) _renames.Followed(from, to, now);
                _arrivals.Announced(to);
                break;
            case ChangeWatcher.SHCNE_CREATE or ChangeWatcher.SHCNE_MKDIR when c.Name1 is { } path:
                _arrivals.Announced(path);
                break;
            case ChangeWatcher.SHCNE_UPDATEITEM or ChangeWatcher.SHCNE_UPDATEIMAGE when c.Name1 is { } path:
                Icons.Renew(path);
                _arrivals.Announced(path);
                break;
            case ChangeWatcher.SHCNE_UPDATEIMAGE or ChangeWatcher.SHCNE_ASSOCCHANGED: // without a name: any icon
                Icons.RenewAll();
                break;
        }
        // Deleted items are intentionally *not* dropped from their fence: many apps save via
        // delete + rename, and the item should come back into the same fence. Missing items
        // simply aren't shown.
        RequestRefresh();
    }

    private bool Follow(string from, string to)
    {
        if (!_space.Rename(from, to, keepIcon: true)) return false;
        ScheduleSave();
        return true;
    }

    private async Task AuditAsync()
    {
        try
        {
            _ = _parking.AuditAsync();
            if (Environment.TickCount64 >= _watchRetryAt) RenewWatchers(onlyFailed: true);
            if (await _lost.LookAsync()) RefreshIn(10);
        }
        catch (Exception ex) { Log.Error("The regular check failed", ex); }
    }

    /// <summary>Explicit user refresh: reads the desktop again and extracts every icon afresh.</summary>
    public void RefreshAllIcons()
    {
        Icons.RenewAll();
        foreach (var p in Portals.All) p.Poke();
        RequestRefresh();
    }

    // ---- items ------------------------------------------------------------------------------

    public IReadOnlyList<DesktopItem> ItemsOf(FenceModel m) => m.IsPortal ? Portals.Of(m)?.Items ?? [] : _space.ItemsOf(m);

    /// <summary>A desktop icon or a stored fence item.</summary>
    public bool IsDesktopItem(string path) => _space.Find(path) is not null;

    private void OnItemsAdopted()
    {
        _space.StoreFenced(); // desktop files leave the desktop right away
        _ = _parking.ParkUnstoredAsync();
    }

    private void OnPortalChanged(FenceModel m, IReadOnlyList<string> gone, IReadOnlyList<string> files)
    {
        foreach (var p in gone) Icons.Forget(p);
        foreach (var p in files) Icons.Renew(p);
        _fences.Find(f => f.Model == m)?.OnItemsChanged();
    }

    /// <summary>Moves items from fence to fence, or within one.</summary>
    public void Move(IReadOnlyList<string> names, FenceWindow to, int index) =>
        _history.Record(L.T("Move to fence"), () => _adoption.Adopt(names, to.Model, index));

    public void AdoptFromDesktop(IReadOnlyList<string> names, FenceWindow to, int index) =>
        _adoption.AdoptFromDesktop(names, to.Model, index, change =>
        {
            _history.MarkStale(); // a file that is only replaced changes no fence, and doesn't come back either
            _history.Record(L.T("Move to fence"), change);
        });

    /// <summary>The shell copies, moves or links files into a fence.</summary>
    /// <param name="letShellDoIt">Uses <see cref="Outside"/>.</param>
    public uint TakeFromOutside(nint data, FenceWindow to, int index, Func<uint> letShellDoIt)
    {
        _history.MarkStale();
        uint effect = _arrivals.Start(data, to.Model, index, letShellDoIt);
        RequestRefresh();
        return effect;
    }

    public void CollectNow(FenceWindow f)
    {
        var names = _collecting.Matching(f.Model.Rule);
        if (names.Count > 0) AdoptFromDesktop(names, f, int.MaxValue); // asks when a fence has a file of that name
    }

    /// <param name="at">Where they were dropped; null = beside the fence.</param>
    public void ReleaseToDesktop(IReadOnlyList<string> names, POINT? at, FenceWindow from)
    {
        List<string> stuck = [];
        _history.Record(L.T("Remove from fence"), () => stuck = Release(names, at is { } p
            ? new FenceSlots(p.X - _space.Spacing.X / 2, p.Y - _space.Spacing.Y / 3, 1, Monitors.Of(from.Body).WorkArea)
            : SlotsBeside(from)));
        ReportInUse(stuck, from.Hwnd);
    }

    /// <summary>
    /// Takes items out of their fences. A file that is open in another program stays in its fence, rather than
    /// becoming an invisible, unclaimed stored file; returns those.
    /// </summary>
    private List<string> Release(IReadOnlyList<string> names, FenceSlots slots)
    {
        var (back, stuck) = _space.ReturnToDesktop(names);
        foreach (var n in names.Concat(back).Except(stuck, StringComparer.OrdinalIgnoreCase)) Document.Release(n);
        _parking.PlaceWhenListed(back, slots);
        _space.NotifyChanged();
        return stuck;
    }

    /// <summary>Never underneath the fence, where the icons would be hidden.</summary>
    private FenceSlots SlotsBeside(FenceWindow f)
    {
        var work = Monitors.Of(f.Body).WorkArea;
        int x = f.Body.Right + _space.Spacing.X < work.Right ? f.Body.Right + 12 : f.Body.X - _space.Spacing.X - 12;
        return new FenceSlots(x, f.Body.Y, 1, work);
    }

    /// <summary>Desktop slots that reproduce the fence's layout.</summary>
    private FenceSlots SlotsOf(FenceWindow f)
    {
        var first = f.Metrics.Cell(0, 0);
        return new FenceSlots(f.Body.X + first.X, f.Body.Y + first.Y, Math.Max(1, (f.Body.W - 2 * first.X) / Math.Max(1, _space.Spacing.X)), Monitors.Of(f.Body).WorkArea);
    }

    private static void ReportInUse(IReadOnlyList<string> stuck, nint owner)
    {
        if (stuck.Count == 0) return;
        Native.MessageBoxW(owner,
            L.T("{0} item(s) are open in another program and stay in the fence for now:\n\n{1}\n\nClose them, then try again.",
                stuck.Count, string.Join("\n", stuck.Select(Path.GetFileName))),
            "OpenFences", Native.MB_ICONINFORMATION);
    }

    private static void ReportNotReplaced(IReadOnlyList<string> files) => Native.MessageBoxW(0,
        L.T("{0} file(s) stay on the desktop, because the old or the new one is open in another program:\n\n{1}\n\nClose it, then try again.",
            files.Count, string.Join("\n", files.Select(Path.GetFileName))),
        "OpenFences", Native.MB_ICONINFORMATION | Native.MB_SETFOREGROUND);

    /// <summary>Sorts a fence once, or sets a portal's lasting order.</summary>
    public void SortBy(FenceWindow f, SortMode mode)
    {
        if (f.Model.IsPortal)
        {
            f.Model.Sort = mode;
            Portals.Of(f.Model)?.SetSort(mode);
            ScheduleSave();
            return;
        }
        _history.Record(L.T("Sort"), () => f.Model.Items.Reorder(ItemSorter.Sort(f.Model.Items, n =>
        {
            bool dir = Directory.Exists(n);
            return new ItemSortKey(_space.Find(n)?.DisplayName ?? Path.GetFileName(n), dir, dir ? "" : Path.GetExtension(n), File.GetLastWriteTimeUtc(n));
        }, mode, foldersFirst: false)));
        _space.NotifyChanged();
    }

    /// <summary>Returns the item's new path when it is known already.</summary>
    public string? RenameItem(DesktopItem item, string newName, nint hwnd)
    {
        var renamed = ShellOps.Rename(item.Pidl, newName, hwnd);
        if (renamed is null) { Log.Info($"Rename of '{item.DisplayName}' was rejected by the shell."); return null; }
        _history.MarkStale();
        // Desktop items: the resulting SHCNE_RENAMEITEM keeps fence membership in sync. Stored items are
        // updated right away (file-system notifications are not reliable on every machine).
        string? now = ShellOps.ParsingName(renamed);
        if (item.Stored && now is not null && !now.Equals(item.ParsingName, StringComparison.OrdinalIgnoreCase))
        {
            // The shell sometimes delivers the notification before Rename returns: then the entry has its new
            // name already, and must stay as it is.
            _space.Rename(item.ParsingName, now, keepIcon: true);
            _space.Save();
            _space.Rescan();
            _space.NotifyChanged();
        }
        return now;
    }

    /// <summary>What <see cref="Undo"/> would take back; null = nothing.</summary>
    public string? UndoLabel => _history.Next;

    /// <summary>Ctrl+Z: only if it is clear what that means. The menus say what they undo.</summary>
    public void UndoByKey()
    {
        if (!_history.IsStale) Undo();
    }

    public void Undo()
    {
        if (!WindowsBuilt || _history.Next is null) return;
        List<string> stuck = [], shown = [];
        bool CanReturn(string p)
        {
            if (!DesktopStorage.Exists(p) && _space.Find(p) is null) return false;
            if (!_adoption.IsShownByPortal(p)) return true;
            shown.Add(p);
            return false;
        }
        _history.Undo(CanReturn, names =>
            stuck = Release(names, _fences.Find(f => f.Model == Document.OwnerOf(names[0])) is { } from ? SlotsBeside(from) : new FenceSlots(0, 0, 1, Monitors.Primary.WorkArea)));
        foreach (var m in Document.Fences.Where(m => !_fences.Exists(f => f.Model == m)).ToList()) AddWindow(m);
        _space.NotifyChanged();
        OnItemsAdopted();
        if (shown.Count > 0) _adoption.ExplainPortalFolders(shown);
        ReportInUse(stuck, 0);
    }

    // ---- fences -----------------------------------------------------------------------------

    /// <param name="at">Null: near the top right corner of the primary monitor. Explorer fills icons from the top left.</param>
    private FenceModel NewModel(string title, string? folder, RectI? at)
    {
        var mon = Monitors.Primary;
        int Px(int v) => (int)(v * mon.Dpi / 96);
        int step = Px(28) * (_fences.Count % 8); // so that new fences don't lie exactly on top of each other
        var body = at ?? new RectI(mon.WorkArea.Right - Px(380 + 24) + step, mon.WorkArea.Y + Px(24) + step, Px(380), Px(280));
        if (at is not null) mon = Monitors.Of(body);
        return new FenceModel { Title = title, FolderPath = folder, Bounds = Placement.Clamp(body, mon.WorkArea), Monitor = mon.Device, MonitorWorkArea = mon.WorkArea, Dpi = mon.Dpi };
    }

    /// <summary>Where a fence goes on the monitors there are now. Its saved place stays as it is, for when its monitor comes back.</summary>
    internal static (RectI Body, uint Dpi) Locate(FenceModel m, IReadOnlyList<MonitorDesc> monitors)
    {
        var mon = Placement.PickMonitor(m.Monitor, m.Bounds, monitors);
        return (Placement.Restore(m.Bounds, m.MonitorWorkArea, m.Dpi, mon), mon.Dpi);
    }

    private FenceWindow AddWindow(FenceModel m)
    {
        var (body, dpi) = Locate(m, Monitors.All);
        var f = new FenceWindow(this, m, body, dpi);
        _fences.Add(f);
        Portals.Open(m);
        if (!FencesVisible) Native.ShowWindow(f.Hwnd, Native.SW_HIDE);
        return f;
    }

    /// <param name="near">Put it beside this fence.</param>
    private FenceWindow AddFence(string title, string? folder, FenceWindow? near)
    {
        var m = NewModel(title, folder, near is not null && _fences.Contains(near) ? Beside(near) : null);
        Document.Fences.Add(m);
        ScheduleSave();
        if (!FencesVisible) SetFencesVisible(true);
        return AddWindow(m);
    }

    private static RectI Beside(FenceWindow f)
    {
        var (b, work, gap) = (f.Body, Monitors.Of(f.Body).WorkArea, f.Metrics.Px(8));
        return b.Right + gap + b.W <= work.Right ? b with { X = b.Right + gap }
            : b.X - gap - b.W >= work.X ? b with { X = b.X - gap - b.W }
            : b with { Y = Math.Min(b.Bottom + gap, work.Bottom - b.H) };
    }

    public void CreateFence(FenceWindow? near = null) => AddFence(L.T("Fence {0}", Document.Fences.Count + 1), null, near).BeginRenameFence();

    /// <summary>Asks for a folder and adds a portal fence that shows it.</summary>
    public void CreatePortal(FenceWindow? near = null) => _ = Portals.ChooseAsync((folder, name) => AddFence(name, folder, near));

    public void ChangePortalFolder(FenceWindow f) => _ = Portals.ChooseAsync((folder, name) =>
    {
        if (!_fences.Contains(f) || f.Model.FolderPath is not { } old || folder.Equals(old, StringComparison.OrdinalIgnoreCase)) return;
        bool ownTitle = f.Model.Title != Path.GetFileName(old) && (Portals.Of(f.Model)?.FolderPidl is not { } p || f.Model.Title != ShellOps.DisplayName(p));
        Portals.Close(f.Model);
        f.Model.FolderPath = folder;
        if (!ownTitle) f.Model.Title = name;
        Portals.Open(f.Model);
        ScheduleSave();
        f.OnItemsChanged();
    });

    /// <summary>Items return to the desktop first. A portal has none: its folder and files stay as they are.</summary>
    public void RemoveFence(FenceWindow f)
    {
        List<string> stuck = [];
        _history.Record(L.T("Remove fence"), () =>
        {
            if (!f.Model.IsPortal) stuck = Release(f.Model.Items.ToArray(), SlotsOf(f));
            if (stuck.Count > 0) return; // it keeps them, so nothing is left stored without an owner
            Portals.Close(f.Model);
            Document.Fences.Remove(f.Model);
            _fences.Remove(f);
            _animating.Remove(f);
            _outdated.Remove(f);
            f.Dispose();
            _space.NotifyChanged();
        });
        ReportInUse(stuck, f.Hwnd);
    }

    public void ApplyLookToAll(FenceModel like)
    {
        foreach (var f in _fences)
        {
            (f.Model.Transparency, f.Model.Tint, f.Model.IconSize) = (like.Transparency, like.Tint, like.IconSize);
            f.OnLookChanged();
        }
        ScheduleSave();
    }

    public void SetFencesVisible(bool visible)
    {
        FencesVisible = visible;
        _collecting.Paused = !visible;
        foreach (var f in _fences) Native.ShowWindow(f.Hwnd, visible ? Native.SW_SHOWNOACTIVATE : Native.SW_HIDE);
    }

    /// <summary>Tab: the next fence in reading order gets the keyboard.</summary>
    public void FocusNext(FenceWindow from, bool back)
    {
        var order = _fences.OrderBy(f => f.Body.Y / 100).ThenBy(f => f.Body.X).ToList();
        int i = order.IndexOf(from) + (back ? -1 : 1);
        order[(i + order.Count) % order.Count].FocusByKey();
    }

    // ---- Explorer, monitors, theme ----------------------------------------------------------------

    private bool _reattaching;
    private int _reattachTries, _watchRetryMs = AuditMs;
    private long _watchRetryAt;

    /// <summary>Its parent, Explorer's desktop, is gone. Waits for that to come back.</summary>
    public void OnFenceWindowLost(FenceWindow f)
    {
        if (_space.Ended || _reattaching || !_fences.Contains(f)) return;
        _collecting.Disarm(); // until the new Explorer has a complete desktop again
        Arm(TimerReattach, 1000);
    }

    public void Reattach()
    {
        _space.Explorer = DesktopWindows.Find();
        if (!Explorer.IsValid)
        {
            if (++_reattachTries < 30) Arm(TimerReattach, 1000);
            return;
        }
        _reattachTries = 0;
        bool any = false;
        _reattaching = true; // our own DestroyWindow must not be mistaken for losing the desktop
        try
        {
            foreach (var f in _fences)
            {
                if (f.Hwnd != 0 && Native.GetParent(f.Hwnd) == Explorer.DefView) continue; // already home
                f.Reattach();
                if (!FencesVisible) Native.ShowWindow(f.Hwnd, Native.SW_HIDE);
                any = true;
            }
        }
        finally { _reattaching = false; }
        Native.KillTimer(_host, TimerReattach);
        _hook.Watch(Explorer);
        RenewWatchers(onlyFailed: false);
        foreach (var p in Portals.All) p.Reconnect();
        if (!any) return;
        _collecting.StartArming();
        _parking.ForgetAll(); // a fresh Explorer re-lays out icons
        RequestRefresh();
    }

    /// <summary>Explorer may not take registrations yet right after it started: the audit tries again, less and less often.</summary>
    private void RenewWatchers(bool onlyFailed)
    {
        bool failed = false, renewed = false;
        foreach (var w in new[] { Watcher, _storageWatcher })
        {
            if (w is null || (onlyFailed && w.IsRegistered)) continue;
            w.Renew();
            if (w.IsRegistered) renewed = true; else failed = true;
        }
        _watchRetryMs = failed ? Math.Min(_watchRetryMs * 2, 300_000) : AuditMs;
        _watchRetryAt = Environment.TickCount64 + (failed ? _watchRetryMs : 0);
        if (renewed) RequestRefresh(); // for what happened in between
    }

    /// <summary>Call for every message that can mean a change of monitors, scaling or the taskbar; most don't.</summary>
    public void OnMonitorsMayHaveChanged()
    {
        var before = Monitors.All;
        Monitors.Changed();
        if (before.SequenceEqual(Monitors.All)) return;
        foreach (var f in _fences)
        {
            var (body, dpi) = Locate(f.Model, Monitors.All);
            f.SetPlace(body, dpi);
        }
        _ = UpdateWallpaperAsync();
        _parking.ForgetAll();
        RequestRefresh();
    }

    /// <summary>The user has put a fence somewhere: that is its place from now on.</summary>
    public void CapturePlacement(FenceWindow f)
    {
        var mon = Monitors.Of(f.Body);
        if (mon.Dpi != f.Dpi) // on another monitor it stays as large as it looks
        {
            float scale = mon.Dpi / (float)f.Dpi;
            f.SetPlace(f.Body with { W = (int)MathF.Round(f.Body.W * scale), H = (int)MathF.Round(f.Body.H * scale) }, mon.Dpi);
        }
        (f.Model.Bounds, f.Model.Monitor, f.Model.MonitorWorkArea, f.Model.Dpi) = (f.Body, mon.Device, mon.WorkArea, mon.Dpi);
        ScheduleSave();
    }

    public POINT ToParent(POINT screen)
    {
        if (Explorer.DefView != 0) Native.ScreenToClient(Explorer.DefView, ref screen);
        return screen;
    }

    /// <summary>What a moved fence snaps to.</summary>
    public (List<RectI> WorkAreas, List<RectI> Fences) SnapTargets(FenceWindow self) =>
        (Monitors.All.Select(m => m.WorkArea).ToList(), _fences.Where(f => f != self).Select(f => f.VisibleRect).ToList());

    public Task UpdateWallpaperAsync() => UpdateWallpaperAsync(WallpaperComposer.ComposeAsync());

    private async Task UpdateWallpaperAsync(Task<WallpaperImage> composing)
    {
        _composing = composing;
        try
        {
            var img = await composing;
            if (_composing != composing || _space.Ended) return; // a newer one is on its way, or already here
            Renderer.Wallpaper = img;
            InvalidateAll();
        }
        catch (Exception) when (composing == _prefetch.Wallpaper) // begun before Explorer, which knows the wallpaper, was up
        {
            if (_composing == composing) _ = UpdateWallpaperAsync();
        }
        catch (Exception ex) { Log.Error("Wallpaper composition failed; using a plain background", ex); }
    }

    /// <summary>Call for every settings change; most have nothing to do with colours.</summary>
    public void OnThemeMayHaveChanged()
    {
        var now = Theme.Current();
        if (_renderer is null || now == _renderer.Theme) return;
        _renderer.Theme = now;
        PopupMenu.FollowTheme();
        InvalidateAll();
    }

    // ---- painting ---------------------------------------------------------------------------

    private static readonly string? s_dumpDir = AppPaths.NonEmpty("OPENFENCES_DUMP");

    public void Paint(FenceView v, FenceWindow to)
    {
        var portal = Portals.Of(to.Model);
        portal?.IconUse.NextFrame();
        Painter.Paint(_canvas, v, (item, size) => Icons.Get(item, size, portal));
        _canvas.Present(to.Hwnd);
        if (s_dumpDir is not null) _canvas.Dump(Path.Combine(s_dumpDir, $"fence-{to.Model.Id:N}.bgra"));
    }

    private void OnIconChanged(string path)
    {
        foreach (var f in _fences) if (f.Model.IsPortal ? Portals.Of(f.Model)?.Contains(path) == true : f.Model.Items.Contains(path)) Invalidate(f);
        LogStartIfComplete();
    }

    private void Invalidate(FenceWindow f)
    {
        if (_outdated.Count == 0) Arm(TimerRender, 10);
        _outdated.Add(f);
    }

    public void InvalidateAll() => _fences.ForEach(Invalidate);

    public void Animate(FenceWindow f)
    {
        if (_animating.Count == 0) { _lastTick = Stopwatch.GetTimestamp(); Arm(TimerAnimate, 8); }
        _animating.Add(f);
    }

    public void ScheduleSave() => Arm(TimerSave, 600);

    public void OnTimer(nuint id)
    {
        if (id is not (TimerAnimate or TimerAudit)) Native.KillTimer(_host, id); // the others run once
        switch (id)
        {
            case TimerAnimate:
                long now = Stopwatch.GetTimestamp();
                float seconds = Math.Min(0.05f, (now - _lastTick) / (float)Stopwatch.Frequency);
                _lastTick = now;
                _animating.RemoveWhere(f => !f.Tick(seconds));
                if (_animating.Count == 0) Native.KillTimer(_host, TimerAnimate);
                break;
            case TimerRender:
                var outdated = _outdated.ToList();
                _outdated.Clear();
                foreach (var f in outdated) f.Render();
                break;
            case TimerSave: _space.Save(); break;
            case TimerRefresh:
                _refreshClock.Clear();
                _ = RefreshAsync();
                break;
            case TimerDesktopChanged: _ = RefreshAsync(); break; // new and removed icons, and escaped ones
            case TimerReattach: Reattach(); break;
            case TimerAudit: _ = AuditAsync(); break;
            // Only looks again at the files it knows about, unless it still needs a complete list from Explorer.
            case TimerCollect: _ = _collecting.Armed ? _collecting.RunAsync() : RefreshAsync(); break;
            case TimerSlowDrop:
                if (_arrivals.NeedsRefresh()) _ = RefreshAsync();
                else if (_arrivals.LookAgain.SlowMs is > 0 and var ms) Arm(TimerSlowDrop, ms);
                break;
        }
    }

    // ---- end --------------------------------------------------------------------------------

    private bool _shutDown, _stuckAtSessionEnd;

    /// <summary>
    /// Restores a normal desktop: stored items moved back, icons laid out where their fences were,
    /// original folder flags back.
    /// </summary>
    /// <param name="keepStored">
    /// Windows is logging off and OpenFences starts with Windows: leave stored items in storage, so
    /// they don't flash onto the desktop at the next sign-in before OpenFences is running again.
    /// </param>
    /// <param name="sessionEnding">Windows is logging off: no UI may be shown.</param>
    public void Shutdown(bool keepStored = false, bool sessionEnding = false)
    {
        if (_shutDown || _space.Ended) return;
        _shutDown = true;
        _space.End();
        Icons.End();
        _hook.Dispose();
        OpenStorageForExit();

        var slots = _fences.Select(f => (f.Model, Slots: SlotsOf(f))).ToList();
        List<string> stuck = [];
        if (!keepStored) stuck = _space.ReturnAll();
        else
        {
            Log.Info("Session ending: fenced items stay in the storage folder until the next start.");
            if (_space.Storage?.List().Count > 0) AutoStart.ScheduleStorageRestore("fenced files kept in storage over sign-out");
        }
        _stuckAtSessionEnd = sessionEnding && stuck.Count > 0;
        _space.Save(); // fence entries now name desktop paths again: persist before anything else can fail

        // Destroy our child windows *before* blocking on Explorer, so Explorer can never be
        // waiting on a window owned by this (blocked) thread.
        Portals.Dispose();
        _sandboxWatcher?.Dispose();
        foreach (var f in _fences) f.Dispose();
        _fences.Clear();

        _parking.RestoreDesktop(slots.ConvertAll(s => (s.Model.Items.ToArray(), s.Slots)));
        _space.Save();
        // After a normal exit the items have their desktop names again, and the cache written at start-up is
        // better than one with only the icons that happen to have such a name.
        if (keepStored && Icons.ForCache(Document.IsFenced) is { Count: > 0 } icons)
            try { IconCache.Save(StartupPrefetch.IconCachePath, icons); }
            catch (Exception ex) { Log.Error("Saving the icon cache failed", ex); }

        if (stuck.Count > 0 && !sessionEnding)
            Native.MessageBoxW(0,
                L.T("{0} fenced item(s) are open in another program and could not be moved back to the desktop:\n\n{1}\n\nThey are safe in \"{2}\" and stay in their fence. They return to the desktop the next time OpenFences exits.",
                    stuck.Count, string.Join("\n", stuck.Select(Path.GetFileName)), _space.Storage!.Dir),
                "OpenFences", Native.MB_ICONINFORMATION);
    }

    /// <summary>
    /// The end came while StartAsync was still waiting for the storage folder: its files need it now. If it
    /// doesn't open in time, Windows has them returned at the next sign-in.
    /// </summary>
    private void OpenStorageForExit()
    {
        if (_space.Storage is not null) return;
        var opening = _prefetch.Storage;
        DesktopStorage? storage = null;
        try { if (opening.Wait(3_000)) storage = opening.Result; }
        catch (AggregateException ex) { Log.Error("Opening the storage folder failed", ex); }
        if (!opening.IsCompletedSuccessfully) AutoStart.ScheduleStorageRestore("ended while starting");
        OpenStorage(storage); // brings the layout in line before files return, or some would come back as "x (2)"
    }

    /// <summary>Puts stored items back on the desktop after <see cref="Shutdown"/> kept them (log-off cancelled).</summary>
    public void ReleaseStorage()
    {
        var stuck = _space.ReturnAll();
        _space.Save();
        ReportInUse(stuck, 0);
    }

    /// <summary>
    /// WM_ENDSESSION(TRUE): editors that still held fenced documents at WM_QUERYENDSESSION have closed
    /// them by now, so retry. Anything still stuck is moved back by a RunOnce entry at the next sign-in.
    /// </summary>
    public void FinishSessionEnd()
    {
        if (!_stuckAtSessionEnd) return;
        var stuck = _space.ReturnAll();
        _space.Save();
        if (stuck.Count > 0) AutoStart.ScheduleStorageRestore("files still in use at sign-out");
    }

    /// <summary>
    /// Last-chance restore from an unhandled exception on an arbitrary thread: touches no windows,
    /// moves stored files back and asks Explorer (via the bridge thread) to restore icons and flags.
    /// </summary>
    public void EmergencyRestore()
    {
        if (_space.Ended) return;
        _space.End(); // waits for a move that is under way on the UI thread; stops any further one
        // Independent steps: a failure in one never skips the next.
        void Try(string step, Action run)
        {
            try { run(); }
            catch (Exception ex) { Log.Error($"Emergency restore: {step} failed", ex); }
        }
        List<(FenceModel Model, FenceSlots Slots)> slots = [];
        Try("opening the storage folder", OpenStorageForExit);
        Try("reading fence geometry", () => slots = _fences.ToArray().Select(f => (f.Model, SlotsOf(f))).ToList());
        Try("moving stored items back", () => { if (_space.ReturnAll().Count > 0) AutoStart.ScheduleStorageRestore("files still in use after a crash"); });
        _space.Save();
        Try("restoring the desktop", () => _parking.RestoreDesktop(slots.ConvertAll(s => (s.Model.Items.ToArray(), s.Slots))));
        _space.Save();
    }

    public void Dispose()
    {
        Shutdown();
        Watcher?.Dispose();
        _storageWatcher?.Dispose();
        _loader.Dispose();
        _bridge.Dispose();
        _canvas.Dispose();
        _renderer?.Dispose(); // not the property: it throws again if creating the renderer failed
    }
}
