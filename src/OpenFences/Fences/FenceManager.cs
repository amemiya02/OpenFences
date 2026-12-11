using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;
using Vortice.Direct2D1;

namespace OpenFences.Fences;

/// <summary>
/// Owns the fences and keeps three things consistent: the persisted layout, the fence windows,
/// and the user's real desktop items. A fenced file is moved into the storage folder
/// (<see cref="DesktopStorage"/>), so Explorer's desktop simply doesn't have it and nothing can ever
/// bring it back into view. Items that can't be moved (Public Desktop, This PC / Recycle Bin, files
/// in use) are "parked" off-screen instead.
///
/// Core invariant: when OpenFences is not running the desktop is a normal desktop. On exit every
/// stored item is moved back, every fenced icon is laid out where its fence was and Explorer's
/// original folder flags are restored.
/// </summary>
internal sealed unsafe class FenceManager : IDisposable
{
    public const nuint TimerAnimate = 1, TimerSave = 2, TimerRefresh = 3, TimerRender = 4, TimerReattach = 5;

    private readonly nint _host;
    private readonly SynchronizationContext _ui;
    private readonly LayoutStore _store = new(LayoutStore.DefaultPath);
    private readonly DesktopBridge _bridge = new();
    private readonly IconLoader _icons;
    private readonly List<FenceWindow> _fences = [];
    private readonly HashSet<FenceWindow> _animating = [];
    private readonly HashSet<(string, int)> _iconPending = [];
    private readonly Dictionary<string, POINT> _parkedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, List<DesktopItem>> _itemsCache = [];
    private readonly List<PendingArrival> _arrivals = [];
    private readonly DesktopDropForwarder _extDrop;
    private Dictionary<string, DesktopItem> _index = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, DesktopItem> _stored = new(StringComparer.OrdinalIgnoreCase);
    private DesktopStorage? _storage;
    private readonly HashSet<string> _moveFailLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PendingPlacement> _placements = [];
    private readonly HashSet<string> _seenDesktop = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _lastShellEvent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _fencedWriteTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long WriteTicks, ShortcutTarget? Target)> _shortcutTargetCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ShellRenameGuard _renameGuard = new();
    private long _shellEventSeq;
    private int _shortcutRetryCount;
    private List<string>? _dragOutWatch;
    private long _dragOutWatchUntil;
    private bool _restoringFlags;

    private readonly record struct FileStamp(bool Exists, bool IsDir, long Length, long LastWriteTicks);
    private sealed record PendingArrival(ArrivalMatcher Matcher, FenceWindow Fence, int Index,
        Dictionary<string, FileStamp> PreExisting, long StartedSeq);

    /// <summary>Items that just left storage, to be positioned once Explorer shows them.</summary>
    private sealed record PendingPlacement(List<string> Names, FenceSlots Slots, long Deadline);

    /// <summary>Where icons laid out "like the fence" go: first slot, columns, work area (screen coordinates).</summary>
    private readonly record struct FenceSlots(int X, int Y, int Cols, RectI Work);
    private POINT _spacing = new(76, 100);
    private bool _refreshing, _refreshAgain, _shutdown, _reattaching;
    private long _lastTick;
    private int _reattachTries;

    public Renderer Renderer { get; } = new();
    public LayoutDocument Document { get; private set; }
    public DesktopHandles Desktop { get; private set; }
    public IDropTargetHelper? DropHelper { get; }
    public int DesktopIconSize { get; private set; } = 48;
    public List<string>? InternalDrag { get; set; }
    public bool InternalDropHandled { get; set; }
    /// <summary>--bench: show every desktop item in the first fence, never park, never touch Explorer settings.</summary>
    public bool BenchMode { get; init; }
    public PerfRecorder? Perf { get; init; }
    public IReadOnlyList<FenceWindow> Fences => _fences;
    public bool FencesVisible { get; private set; } = true;
    public ChangeWatcher? Watcher { get; set; }
    public ChangeWatcher? StorageWatcher { get; private set; }
    public Func<NameConflict, ConflictChoice> ConflictPrompt { get; set; } = ConflictDialog.Show;

    public FenceManager(nint host, SynchronizationContext ui)
    {
        _host = host;
        _ui = ui;
        // Pass 0 as owner so Explorer's native Replace/Skip dialog on external drops is a proper
        // foreground top-level dialog rather than owned by our hidden 0x0 host window.
        _extDrop = new DesktopDropForwarder(0);
        _icons = new IconLoader(ui);
        Document = _store.Load();
        try { DropHelper = ComHelper.Create<IDropTargetHelper>(ShellGuids.CLSID_DragDropHelper, Native.CLSCTX_INPROC_SERVER); }
        catch (COMException ex) { Log.Error("Drag image helper unavailable", ex); }
    }

    // ---- startup --------------------------------------------------------------------------

    /// <summary>Milliseconds since this process started (startup timing in the log).</summary>
    private static readonly DateTime s_processStart = Process.GetCurrentProcess().StartTime;
    private static long SinceProcessStart() => (long)(DateTime.Now - s_processStart).TotalMilliseconds;

    private string _startupTiming = "";
    private bool _iconsReadyLogged, _desktopRead, _snapshotOk;
    private int _iconsOutstanding, _iconsRequested, _iconsFromCache;
    private long _lastCacheHitAt, _startedAt = Environment.TickCount64;
    private IconCache? _iconCache;

    /// <summary>One log line per start: when the fences were complete (desktop read, every icon loaded).</summary>
    private void LogStartupIfComplete()
    {
        if (_iconsReadyLogged || !_desktopRead || _iconsOutstanding > 0) return;
        bool anyItems = _fences.Any(f => ItemsOf(f.Model).Count > 0);
        if (anyItems && _iconsRequested == 0) return; // first render hasn't asked for icons yet
        _iconsReadyLogged = true; // also ends first paint: from now on the icon cache is not consulted
        string cached = _iconsFromCache > 0 ? $"{_iconsFromCache} icons from cache +{_lastCacheHitAt} ms, " : "";
        Log.Info($"Startup: {_startupTiming}, {cached}all {_iconsRequested} icons fresh +{SinceProcessStart()} ms.");
        if (anyItems) SaveIconCache(background: true); // never replace a good cache with an empty one
    }

    /// <summary>Persists the icons the fences show now (first paint of the next start).</summary>
    private void SaveIconCache(bool background)
    {
        if (_iconCache is null) return;
        var fenced = new HashSet<string>(Document.Fences.SelectMany(m => m.Items), StringComparer.OrdinalIgnoreCase);
        var icons = Renderer.IconPixels(fenced.Contains);
        if (icons.Count == 0) return;
        var cache = _iconCache;
        if (background) _ = Task.Run(() => cache.Save(icons));
        else cache.Save(icons);
    }

    public async Task StartAsync()
    {
        _startupTiming = $"main +{SinceProcessStart()} ms";
        // Storage first: it needs no desktop, and a sign-out during the waits below must find it.
        if (!BenchMode)
        {
            _iconCache = IconCache.Load(AppPaths.File("iconcache.bin"));
            _storage = DesktopStorage.Create();
            if (_storage is not null)
            {
                _storage.IsClaimed = IsFenced;
                _storage.OnInternalRename = (from, to) => _renameGuard.Suppress(from, to, Environment.TickCount64);
                ReconcileStorage();
                _extDrop.TargetDir = _storage.Dir;
                if (Watcher is not null) StorageWatcher = new ChangeWatcher(_host, Watcher.Message, _storage.Dir);
            }
        }

        // Started by the sign-in task, OpenFences can be up before Explorer has created the desktop.
        Desktop = DesktopWindows.Find();
        var waited = Stopwatch.StartNew();
        while (!Desktop.IsValid && waited.ElapsedMilliseconds < 90_000 && !_shutdown)
        {
            await Task.Delay(250);
            Desktop = DesktopWindows.Find();
        }
        if (_shutdown) return; // signed out (or exited) while waiting
        if (waited.ElapsedMilliseconds > 300) _startupTiming += $", waited {waited.ElapsedMilliseconds} ms for the desktop";
        if (!Desktop.IsValid) Log.Error("Desktop view not found; fences will run as standalone windows.");

        if (Document.Fences.Count == 0) Document.Fences.Add(DefaultFence());
        var monitors = Monitors();
        foreach (var m in Document.Fences) _fences.Add(new FenceWindow(this, m, RestoreBody(m, monitors)));
        _startupTiming += $", fence windows +{SinceProcessStart()} ms";

        // Stored items need no answer from Explorer: show them (with cached icons) right away.
        RescanStorage();
        foreach (var f in _fences) f.OnItemsChanged();
        if (_stored.Count > 0) _startupTiming += $", {_stored.Count} stored items shown +{SinceProcessStart()} ms";

        _ = UpdateWallpaperAsync();
        var sw = Stopwatch.StartNew();
        // Right after sign-in Explorer may not answer yet (its shell windows register late): retry.
        await RefreshAsync();
        while (!_snapshotOk && sw.ElapsedMilliseconds < 60_000 && !_shutdown)
        {
            await Task.Delay(500);
            await RefreshAsync();
        }
        if (_shutdown) return;
        if (!_snapshotOk) Log.Error("Explorer's desktop did not answer within 60 s; retrying on the next change.");
        _startupTiming += $", desktop read +{SinceProcessStart()} ms (Explorer answered in {sw.ElapsedMilliseconds} ms, {_index.Count} desktop + {_stored.Count} stored items)";
        _desktopRead = true;
        if (!BenchMode)
        {
            Native.SetTimer(_host, TimerAudit, AuditIntervalMs, 0);
            HookDesktopChanges();
        }
        LogStartupIfComplete();
        if (Environment.GetEnvironmentVariable("OPENFENCES_TEST_DROP") is { Length: > 0 } testPath)
            _ = SelfTestDropAsync(testPath);
    }

    /// <summary>
    /// Integration test hook (OPENFENCES_TEST_DROP=&lt;path&gt;): drops a real shell data object onto
    /// the last fence through the very same IDropHandler path a mouse drop uses, then logs what the
    /// fence adopted. Lets the drop → shell move → adoption chain be verified end to end.
    /// </summary>
    private async Task SelfTestDropAsync(string path)
    {
        await Task.Delay(1500);
        var f = _fences[^1];
        nint data = ShellOps.DataObjectForPath(path);
        if (data == 0) { Log.Error($"SELFTEST: no data object for {path}"); return; }
        // Without a real DoDragDrop the shell never starts its asynchronous move; run it synchronously.
        // The drop target still reports DROPEFFECT_NONE for the optimized move, exactly like a real drag.
        if (Marshal.QueryInterface(data, typeof(IDataObjectAsyncCapability).GUID, out nint pAsync) >= 0)
        {
            var asyncCap = ComHelper.Wrap<IDataObjectAsyncCapability>(pAsync);
            asyncCap.SetAsyncMode(0);
            ComHelper.Dispose(asyncCap);
        }
        IDropHandler h = f;
        var pt = new POINT(f.Body.CenterX, f.Body.CenterY);
        const uint all = DropEffect.Copy | DropEffect.Move | DropEffect.Link;
        // Key state of a left-button drag (as OLE reports it). Without MK_LBUTTON a folder's drop
        // target treats the drag as a right-button drag and shows its "Copy here / Move here" menu.
        const uint MK_LBUTTON = 1;
        uint e1 = h.DragEnter(data, MK_LBUTTON, pt, all), e2 = h.DragOver(MK_LBUTTON, pt, all), e3 = h.Drop(data, 0, pt, all);
        Marshal.Release(data);
        Log.Info($"SELFTEST drop onto '{f.Model.Title}': DragEnter={e1} DragOver={e2} Drop={e3}");
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 15_000 && f.Model.Items.Count == 0) await Task.Delay(100);
        await Task.Delay(1500); // let parking finish
        Log.Info($"SELFTEST after {sw.ElapsedMilliseconds} ms: fence items = [{string.Join(" | ", f.Model.Items)}], " +
                 $"positions = [{string.Join(" | ", ItemsOf(f.Model).Select(i => $"{Path.GetFileName(i.ParsingName)}@{i.Position}"))}]");
    }

    private static FenceModel DefaultFence()
    {
        var primary = Monitors().First(m => m.Primary);
        float s = primary.Dpi / 96f;
        var wa = primary.WorkArea;
        int w = (int)(380 * s), h = (int)(280 * s);
        // Top-right: Explorer fills icons from the top-left, so a new fence never covers them.
        return new FenceModel
        {
            Title = "Fence",
            Bounds = new RectI(wa.Right - w - (int)(24 * s), wa.Y + (int)(24 * s), w, h),
            Monitor = primary.Device, MonitorWorkArea = wa, Dpi = primary.Dpi,
        };
    }

    private static RectI RestoreBody(FenceModel m, IReadOnlyList<MonitorDesc> monitors)
    {
        var mon = Placement.PickMonitor(m.Monitor, m.Bounds, monitors);
        var body = Placement.Restore(m.Bounds, m.MonitorWorkArea, m.Dpi, mon);
        m.Dpi = mon.Dpi;
        return body;
    }

    public async Task UpdateWallpaperAsync()
    {
        try
        {
            var img = await WallpaperComposer.ComposeAsync();
            Renderer.SetWallpaper(img);
            InvalidateAll();
        }
        catch (Exception ex) { Log.Error("Wallpaper composition failed; using solid tint", ex); }
    }

    public void OnThemeChanged()
    {
        Renderer.Theme = Theme.Current();
        InvalidateAll();
    }

    // ---- desktop sync ----------------------------------------------------------------------

    public void RequestRefresh() => Native.SetTimer(_host, TimerRefresh, 200, 0);

    public async Task RefreshAsync()
    {
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                DesktopSnapshot snap;
                try { snap = await _bridge.SnapshotAsync(); _snapshotOk = true; }
                catch (Exception ex)
                {
                    if (_desktopRead) Log.Error("Desktop snapshot failed", ex); // during start-up: retried
                    return;
                }

                var index = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in snap.Items) index.TryAdd(it.ParsingName, it);
                _index = index;
                if (snap.Spacing.X > 0) _spacing = snap.Spacing;
                DesktopIconSize = snap.IconSize is >= 16 and <= 256 ? snap.IconSize : 48;
                RescanStorage();

                long now = Environment.TickCount64;
                foreach (var a in _arrivals.ToList())
                {
                    bool WasReplaced(string p) => a.PreExisting.TryGetValue(p, out var old)
                        && (!CaptureStamp(p).Equals(old)
                            || (_lastShellEvent.TryGetValue(p, out long seq) && seq > a.StartedSeq));
                    var arrived = a.Matcher.Match(ArrivalPool(), IsFenced, now, WasReplaced);
                    if (arrived.Count > 0 && _fences.Contains(a.Fence))
                    {
                        var toAdopt = new List<string>();
                        bool anyReplaced = false;
                        foreach (var p in arrived)
                        {
                            if (a.PreExisting.ContainsKey(p))
                            {
                                anyReplaced = true;
                                _stored.Remove(p);
                                Renderer.ForgetIcon(p);
                                _iconPending.RemoveWhere(k => k.Item1.Equals(p, StringComparison.OrdinalIgnoreCase));
                                if (!a.Fence.Model.Items.Contains(p, StringComparer.OrdinalIgnoreCase))
                                    toAdopt.Add(p);
                            }
                            else toAdopt.Add(p);
                        }
                        if (anyReplaced) { RescanStorage(); MembershipChanged(); }
                        if (toAdopt.Count > 0) AdoptCore(toAdopt, a.Fence, a.Index);
                    }
                    if (a.Matcher.IsDone(now)) _arrivals.Remove(a);
                }
                // Shell moves/copies complete asynchronously, and file-change notifications can be
                // unreliable: keep looking while a drop is still expecting items.
                if (_arrivals.Count > 0) Native.SetTimer(_host, TimerRefresh, 500, 0);

                // Follow up on async shell drag-outs (e.g. dropped onto Recycle Bin or a desktop folder)
                // so items disappear promptly even if file-system notifications are delayed or broken.
                if (_dragOutWatch is { Count: > 0 } watch)
                {
                    if (now < _dragOutWatchUntil && watch.Any(p => _stored.ContainsKey(p) || _index.ContainsKey(p)))
                        Native.SetTimer(_host, TimerRefresh, 500, 0);
                    else _dragOutWatch = null;
                }

                var lockedShortcuts = AbsorbUpdatedShortcuts();
                StoreFencedDesktopItems(); // newly fenced files, a layout from an older version, retries
                RefreshModifiedFencedIcons();
                foreach (var f in _fences) f.OnItemsChanged();
                RecoverOrphans(snap.Items.Where(i => _index.ContainsKey(i.ParsingName)));
                ApplyPlacements();

                foreach (var p in _index.Keys)
                    if (lockedShortcuts is null || !lockedShortcuts.Contains(p)) _seenDesktop.Add(p);
                _seenDesktop.IntersectWith(_index.Keys);

                // Fenced items that could not be stored and that Explorer shows somewhere else
                // (new item, Explorer restart, display change re-layout) get parked again.
                var stray = FencedOnDesktop()
                    .Where(x => !_parkedAt.TryGetValue(x.Item.ParsingName, out var at) || !Same(at, x.Item.Position))
                    .ToList();
                if (stray.Count > 0) await ParkAsync(stray);
                else await RestoreFlagsIfUnneededAsync();
            } while (_refreshAgain);
        }
        finally { _refreshing = false; }
    }

    private static bool Same(POINT a, POINT b) => Math.Abs(a.X - b.X) <= 2 && Math.Abs(a.Y - b.Y) <= 2;

    public void OnShellChange(ShellChange c)
    {
        switch (c.Event)
        {
            case ChangeWatcher.SHCNE_RENAMEITEM or ChangeWatcher.SHCNE_RENAMEFOLDER when c.Name1 is not null && c.Name2 is not null:
                if (_renameGuard.ShouldFollow(c.Name1, c.Name2, DesktopStorage.Exists, Environment.TickCount64))
                {
                    foreach (var m in Document.Fences)
                    {
                        int i = m.Items.FindIndex(n => n.Equals(c.Name1, StringComparison.OrdinalIgnoreCase));
                        if (i < 0) continue;
                        // Avoid duplicating if another entry already points to the destination name.
                        for (int j = m.Items.Count - 1; j >= 0; j--)
                            if (j != i && m.Items[j].Equals(c.Name2, StringComparison.OrdinalIgnoreCase))
                            {
                                m.Items.RemoveAt(j);
                                if (j < i) i--;
                            }
                        m.Items[i] = c.Name2;
                        ScheduleSave();
                    }
                    if (_parkedAt.Remove(c.Name1, out var at)) _parkedAt[c.Name2] = at;
                    ForgetItemIcon(c.Name1);
                }
                _lastShellEvent[c.Name2] = ++_shellEventSeq;
                break;
            case ChangeWatcher.SHCNE_CREATE or ChangeWatcher.SHCNE_MKDIR when c.Name1 is not null:
                _lastShellEvent[c.Name1] = ++_shellEventSeq;
                break;
            case ChangeWatcher.SHCNE_UPDATEITEM when c.Name1 is not null:
                ForgetItemIcon(c.Name1);
                _lastShellEvent[c.Name1] = ++_shellEventSeq;
                break;
            case ChangeWatcher.SHCNE_UPDATEIMAGE:
                // SHCNE_UPDATEIMAGE passes a system image-list index (Name1 is null); when an item
                // name is present forget that item, otherwise re-extract all fenced icons.
                if (c.Name1 is not null)
                {
                    ForgetItemIcon(c.Name1);
                    _lastShellEvent[c.Name1] = ++_shellEventSeq;
                }
                else ForgetAllIcons();
                break;
            case ChangeWatcher.SHCNE_ASSOCCHANGED:
                ForgetAllIcons();
                break;
        }
        // Deleted items are intentionally *not* dropped from their fence: many apps save via
        // delete + rename, and the item should come back into the same fence. Missing items
        // simply aren't shown.
        RequestRefresh();
    }

    public IReadOnlyList<DesktopItem> ItemsOf(FenceModel m)
    {
        if (_itemsCache.TryGetValue(m.Id, out var list)) return list;
        if (BenchMode) return _itemsCache[m.Id] = m == Document.Fences[0] ? _index.Values.ToList() : [];
        list = new List<DesktopItem>(m.Items.Count);
        foreach (var n in m.Items) if (Lookup(n) is { } it) list.Add(it);
        _itemsCache[m.Id] = list;
        return list;
    }

    private DesktopItem? Lookup(string name) =>
        _stored.TryGetValue(name, out var s) ? s : _index.TryGetValue(name, out var d) ? d : null;

    /// <summary>A desktop icon or a stored fence item (drags between fences carry storage paths).</summary>
    public bool IsDesktopItem(string name) => _index.ContainsKey(name) || _stored.ContainsKey(name);

    /// <summary>Fenced items still in Explorer's desktop view (not stored): these need parking.</summary>
    private List<(DesktopItem Item, FenceWindow Fence)> FencedOnDesktop() =>
        _fences.SelectMany(f => ItemsOf(f.Model).Where(i => !i.Stored).Select(i => (i, f))).ToList();

    // ---- storage ----------------------------------------------------------------------------

    private IEnumerable<string> ArrivalPool() => _storage is not null ? _stored.Keys : _index.Keys;

    private void RescanStorage()
    {
        _itemsCache.Clear();
        if (_storage is null) { _stored.Clear(); return; }
        var now = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _storage.List())
            if (_stored.TryGetValue(p, out var it) || (it = DesktopStorage.Resolve(p)) is not null) now[p] = it;
        _stored = now;
    }

    /// <summary>
    /// Serialises every change to storage + fence entries between the UI thread and
    /// <see cref="EmergencyRestore"/>, which can run on any thread.
    /// </summary>
    private readonly object _storageLock = new();

    /// <summary>
    /// Moves every fenced item that is still a file in the user's Desktop folder into storage, keeping
    /// its place in the fence. Items in use stay on the desktop (parked) and are retried by the audit.
    /// </summary>
    private bool StoreFencedDesktopItems()
    {
        if (_storage is null) return false;
        bool moved = false;
        lock (_storageLock)
        {
            if (_shutdown) return false;
            foreach (var m in Document.Fences)
            {
                for (int i = 0; i < m.Items.Count; i++)
                {
                    string n = m.Items[i];
                    if (!_storage.IsMovable(n)) continue;
                    if (_storage.MoveIn(n, out string stored) == DesktopStorage.Outcome.Moved)
                    {
                        m.Items[i] = stored;
                        _parkedAt.Remove(n);
                        _index.Remove(n);
                        _moveFailLogged.Remove(n);
                        ForgetItemIcon(n);
                        ForgetItemIcon(stored);
                        moved = true;
                    }
                    else if (_moveFailLogged.Add(n))
                        Log.Info($"'{Path.GetFileName(n)}' can't be moved into storage right now (in use?); it stays parked off-screen and is retried.");
                }
            }
            // The layout is the only record of which stored file belongs to which fence: persist now.
            if (moved) SaveNow();
        }
        if (moved) { RescanStorage(); MembershipChanged(); }
        return moved;
    }

    /// <summary>
    /// Installers and updaters recreate their desktop shortcut on every update (in either the user's
    /// Desktop or Public Desktop, sometimes with identical bytes, a bumped version number, or while
    /// the old shortcut was renamed or deleted). Matches each unfenced desktop shortcut against fenced
    /// shortcuts and replaces it in place, recycling the old stored copy instead of leaving duplicates.
    /// Returns the set of incoming desktop paths that were temporarily locked (so the caller avoids
    /// marking them as seen and retries shortly).
    /// </summary>
    private HashSet<string>? AbsorbUpdatedShortcuts()
    {
        if (_shutdown) return null;
        var candidates = _index.Values
            .Where(d => DesktopStorage.IsShortcut(d.ParsingName) && !IsFenced(d.ParsingName))
            .ToList();
        if (candidates.Count == 0) { _shortcutRetryCount = 0; return null; }

        bool changed = false, modelMutated = false;
        var replaced = new List<string>();
        var parkedToSwap = new List<(int FenceIdx, int ItemIdx, string OldPath, string NewPath)>();
        HashSet<string>? lockedPaths = null;

        lock (_storageLock)
        {
            if (_shutdown) return null;
            var fencedEntries = BuildFencedShortcutEntries();
            if (fencedEntries.Count == 0) { _shortcutRetryCount = 0; return null; }

            var claimedSlots = new HashSet<(int, int)>();
            foreach (var d in candidates)
            {
                if (!DesktopStorage.Exists(d.ParsingName)) continue;
                bool isMovable = _storage is not null && _storage.IsMovable(d.ParsingName);
                DateTime inWrite = SafeLastWriteUtc(d.ParsingName);
                bool newlyAppeared = _desktopRead && !_seenDesktop.Contains(d.ParsingName);
                var target = CachedShortcutTarget(d.ParsingName, inWrite, out bool targetLocked);
                if (targetLocked)
                {
                    (lockedPaths ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(d.ParsingName);
                    continue;
                }
                var incoming = new IncomingShortcut(d.ParsingName, isMovable, inWrite, newlyAppeared, target);

                var available = claimedSlots.Count == 0
                    ? fencedEntries
                    : fencedEntries.Where(e => !claimedSlots.Contains((e.FenceIndex, e.ItemIndex))).ToList();
                var match = ShortcutMatcher.FindMatch(incoming, available, CompareShortcutContent, out bool locked);
                if (locked)
                {
                    (lockedPaths ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(d.ParsingName);
                    continue;
                }
                if (match is not { } m) continue;

                var existing = m.Existing;
                var fenceModel = Document.Fences[existing.FenceIndex];
                if (existing.ItemIndex >= fenceModel.Items.Count
                    || !fenceModel.Items[existing.ItemIndex].Equals(existing.Path, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (existing.Stored && existing.Exists && _storage is not null)
                {
                    if (isMovable && m.Kind == ShortcutMatchKind.VersionUpgrade)
                    {
                        var setAside = _storage.SetAside(existing.Path, out string aside);
                        if (setAside == DesktopStorage.Outcome.InUse) { (lockedPaths ??= new(StringComparer.OrdinalIgnoreCase)).Add(d.ParsingName); continue; }
                        if (setAside != DesktopStorage.Outcome.Moved) continue;

                        var moveIn = _storage.MoveInAs(d.ParsingName, Path.GetFileName(d.ParsingName), out string newStored);
                        if (moveIn == DesktopStorage.Outcome.Moved)
                        {
                            fenceModel.Items[existing.ItemIndex] = newStored;
                            replaced.Add(aside);
                            Log.Info($"Updated shortcut '{Path.GetFileName(d.ParsingName)}' replaced '{Path.GetFileName(existing.Path)}' in the fence.");
                            _index.Remove(d.ParsingName);
                            _stored.Remove(existing.Path);
                            ForgetItemIcon(existing.Path);
                            ForgetItemIcon(newStored);
                            claimedSlots.Add((existing.FenceIndex, existing.ItemIndex));
                            changed = true;
                            modelMutated = true;
                        }
                        else
                        {
                            _storage.RestoreAside(aside, existing.Path);
                            if (moveIn == DesktopStorage.Outcome.InUse)
                                (lockedPaths ??= new(StringComparer.OrdinalIgnoreCase)).Add(d.ParsingName);
                        }
                    }
                    else if (isMovable)
                    {
                        var outcome = _storage.ReplaceItem(existing.Path, d.ParsingName, out string aside);
                        if (outcome == DesktopStorage.Outcome.Moved)
                        {
                            replaced.Add(aside);
                            Log.Info($"Updated shortcut '{Path.GetFileName(d.ParsingName)}' replaced the fenced '{Path.GetFileName(existing.Path)}'.");
                            _index.Remove(d.ParsingName);
                            _stored.Remove(existing.Path);
                            ForgetItemIcon(existing.Path);
                            claimedSlots.Add((existing.FenceIndex, existing.ItemIndex));
                            changed = true;
                        }
                        else if (outcome == DesktopStorage.Outcome.InUse)
                            (lockedPaths ??= new(StringComparer.OrdinalIgnoreCase)).Add(d.ParsingName);
                    }
                    else
                    {
                        // Updater created a Public Desktop shortcut while the old one was stored:
                        // adopt & park the Public Desktop shortcut in place and recycle the old stored copy.
                        var setAside = _storage.SetAside(existing.Path, out string aside);
                        if (setAside == DesktopStorage.Outcome.Moved)
                        {
                            fenceModel.Items[existing.ItemIndex] = d.ParsingName;
                            replaced.Add(aside);
                            Log.Info($"Updated Public Desktop shortcut '{Path.GetFileName(d.ParsingName)}' replaced the fenced '{Path.GetFileName(existing.Path)}'.");
                            _stored.Remove(existing.Path);
                            ForgetItemIcon(existing.Path);
                            ForgetItemIcon(d.ParsingName);
                            claimedSlots.Add((existing.FenceIndex, existing.ItemIndex));
                            changed = true;
                            modelMutated = true;
                        }
                        else if (setAside == DesktopStorage.Outcome.InUse)
                            (lockedPaths ??= new(StringComparer.OrdinalIgnoreCase)).Add(d.ParsingName);
                    }
                }
                else if (!existing.Exists)
                {
                    // Old fenced shortcut (Public Desktop or Storage) was deleted by the installer:
                    // take over its slot in the fence; StoreFencedDesktopItems or ParkAsync hides it right after.
                    fenceModel.Items[existing.ItemIndex] = d.ParsingName;
                    _parkedAt.Remove(existing.Path);
                    ForgetItemIcon(existing.Path);
                    ForgetItemIcon(d.ParsingName);
                    Log.Info($"Recreated shortcut '{Path.GetFileName(d.ParsingName)}' took the slot of removed '{Path.GetFileName(existing.Path)}'.");
                    claimedSlots.Add((existing.FenceIndex, existing.ItemIndex));
                    changed = true;
                    modelMutated = true;
                }
                else if (DesktopStorage.CanModify(existing.Path))
                {
                    // Live parked shortcut that we can recycle without UAC: handle outside _storageLock.
                    parkedToSwap.Add((existing.FenceIndex, existing.ItemIndex, existing.Path, d.ParsingName));
                    claimedSlots.Add((existing.FenceIndex, existing.ItemIndex));
                }
            }
            if (modelMutated) SaveNow();
        }

        // Outside the lock: recycling can show a confirmation (Recycle Bin disabled) that pumps messages.
        foreach (var aside in replaced)
            if (!ShellOps.Recycle(aside) && DesktopStorage.Exists(aside))
            {
                Log.Error($"Could not recycle the replaced shortcut {aside}; returning it to the desktop.");
                if (_storage is not null) lock (_storageLock) _storage.MoveOut(aside);
            }

        if (parkedToSwap.Count > 0)
        {
            bool swappedAny = false;
            foreach (var (fi, ii, oldPath, newPath) in parkedToSwap)
            {
                if (!ShellOps.Recycle(oldPath) && DesktopStorage.Exists(oldPath)) continue;
                lock (_storageLock)
                {
                    if (_shutdown || fi >= Document.Fences.Count) continue;
                    var fm = Document.Fences[fi];
                    if (ii < fm.Items.Count && fm.Items[ii].Equals(oldPath, StringComparison.OrdinalIgnoreCase))
                    {
                        fm.Items[ii] = newPath;
                        _parkedAt.Remove(oldPath);
                        ForgetItemIcon(oldPath);
                        ForgetItemIcon(newPath);
                        Log.Info($"Updated shortcut '{Path.GetFileName(newPath)}' replaced parked '{Path.GetFileName(oldPath)}'.");
                        swappedAny = true;
                        changed = true;
                    }
                }
            }
            if (swappedAny) SaveNow();
        }

        if (changed) { RescanStorage(); MembershipChanged(); }
        if (lockedPaths is { Count: > 0 } && _shortcutRetryCount < 10)
        {
            _shortcutRetryCount++;
            Native.SetTimer(_host, TimerRefresh, 1000, 0);
        }
        else if (lockedPaths is null)
        {
            _shortcutRetryCount = 0;
        }
        return lockedPaths;
    }

    private List<FencedShortcutEntry> BuildFencedShortcutEntries()
    {
        var entries = new List<FencedShortcutEntry>();
        for (int fi = 0; fi < Document.Fences.Count; fi++)
        {
            var items = Document.Fences[fi].Items;
            for (int ii = 0; ii < items.Count; ii++)
            {
                string path = items[ii];
                if (!DesktopStorage.IsShortcut(path)) continue;
                bool exists = DesktopStorage.Exists(path);
                bool stored = _storage is not null && _storage.IsStored(path);
                DateTime writeUtc = exists ? SafeLastWriteUtc(path) : default;
                ShortcutTarget? target = exists ? CachedShortcutTarget(path, writeUtc, out _) : null;
                bool targetExists = target is not { TargetPath.Length: > 0 } t
                    || !Path.IsPathRooted(t.TargetPath)
                    || DesktopStorage.Exists(t.TargetPath);
                entries.Add(new FencedShortcutEntry(fi, ii, path, exists, stored, writeUtc, target, targetExists));
            }
        }
        return entries;
    }

    private ShortcutTarget? CachedShortcutTarget(string path, DateTime writeUtc, out bool locked)
    {
        locked = false;
        long ticks = writeUtc.Ticks;
        if (_shortcutTargetCache.TryGetValue(path, out var hit) && hit.WriteTicks == ticks) return hit.Target;
        var target = ShellOps.ReadShortcutTarget(path, out locked);
        if (!locked) _shortcutTargetCache[path] = (ticks, target);
        return target;
    }

    private static (bool Differs, bool Locked) CompareShortcutContent(string a, string b)
    {
        bool differs = DesktopStorage.TryContentDiffers(a, b, out bool locked);
        return (differs, locked);
    }

    private void RefreshModifiedFencedIcons()
    {
        bool forgot = false;
        foreach (var m in Document.Fences)
        {
            foreach (var p in m.Items)
            {
                if (!DesktopStorage.Exists(p)) continue;
                long stamp = FencedIconStamp(p);
                if (_fencedWriteTicks.TryGetValue(p, out long prev) && prev != stamp)
                {
                    ForgetItemIcon(p);
                    forgot = true;
                }
                _fencedWriteTicks[p] = stamp;
            }
        }
        if (forgot) InvalidateAll();
    }

    /// <summary>
    /// Tracks changes to the item itself AND, for shortcuts (.lnk/.url), to the shortcut's target
    /// executable and custom icon file (so updating an app's .exe in place refreshes its icon even
    /// when the .lnk file itself was not rewritten).
    /// </summary>
    private long FencedIconStamp(string path)
    {
        DateTime writeUtc = SafeLastWriteUtc(path);
        long stamp = writeUtc.Ticks;
        if (DesktopStorage.IsShortcut(path) && CachedShortcutTarget(path, writeUtc, out _) is { } target)
        {
            if (target.IconPath.Length > 0)
                stamp ^= IconCache.RawFileStamp(target.IconPath) << 13;
            if (target.TargetPath.Length > 0)
                stamp ^= IconCache.RawFileStamp(target.TargetPath) * 31L;
        }
        return stamp;
    }

    private void ForgetItemIcon(string path)
    {
        Renderer.ForgetIcon(path);
        _iconPending.RemoveWhere(k => k.Item1.Equals(path, StringComparison.OrdinalIgnoreCase));
        _fencedWriteTicks.Remove(path);
        _shortcutTargetCache.Remove(path);
    }

    private void ForgetAllIcons()
    {
        Renderer.ForgetAllIcons();
        _iconPending.Clear();
        _fencedWriteTicks.Clear();
        _shortcutTargetCache.Clear();
        InvalidateAll();
    }

    /// <summary>Explicit user refresh (F5 / tray "Refresh desktop icons"): re-reads desktop and re-extracts icons.</summary>
    public void RefreshAllIcons()
    {
        ForgetAllIcons();
        RequestRefresh();
    }

    private static DateTime SafeLastWriteUtc(string path)
    {
        try
        {
            if (File.Exists(path)) return File.GetLastWriteTimeUtc(path);
            if (Directory.Exists(path)) return Directory.GetLastWriteTimeUtc(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return default;
    }

    private static FileStamp CaptureStamp(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var di = new DirectoryInfo(path);
                return new FileStamp(true, true, 0, di.LastWriteTimeUtc.Ticks);
            }
            if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                return new FileStamp(true, false, fi.Length, fi.LastWriteTimeUtc.Ticks);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return default;
    }

    /// <summary>Startup: anything in storage that no fence claims (e.g. after a crash) goes back to the desktop.</summary>
    private void ReconcileStorage()
    {
        if (_storage is null) return;
        lock (_storageLock)
        {
            int repaired = _storage.RepairCorruptedAsideEntries(Document.Fences.Select(m => m.Items));
            var claimed = new HashSet<string>(Document.Fences.SelectMany(m => m.Items), StringComparer.OrdinalIgnoreCase);
            int n = 0, resumed = 0;
            foreach (var p in _storage.List())
            {
                if (claimed.Contains(p)) continue;
                // Crash between the move into storage and saving the layout: the fence entry still
                // names the desktop path, which no longer exists. Re-attach the file to that entry.
                string was = Path.Combine(_storage.DesktopDir, Path.GetFileName(p));
                var owner = DesktopStorage.Exists(was) ? null : Document.Fences.FirstOrDefault(m => m.Items.Contains(was, StringComparer.OrdinalIgnoreCase));
                if (owner is not null)
                {
                    owner.Items[owner.Items.FindIndex(x => x.Equals(was, StringComparison.OrdinalIgnoreCase))] = p;
                    resumed++;
                }
                else if (_storage.MoveOut(p) is not null) n++;
            }
            if (repaired > 0) Log.Info($"Repaired {repaired} corrupted '(old)' fence entry/entries.");
            if (resumed > 0) Log.Info($"Re-attached {resumed} stored item(s) to their fence after an interrupted move.");
            if (repaired > 0 || resumed > 0) SaveNow();
            if (n > 0) Log.Info($"Moved {n} unclaimed item(s) from the storage folder back to the desktop.");
        }
    }

    /// <summary>
    /// <c>--restore-storage</c>: moves every stored item back to the desktop without starting the UI.
    /// Scheduled via RunOnce when files were still open at log-off and OpenFences won't start again.
    /// </summary>
    public static int RestoreStorageOffline()
    {
        var store = new LayoutStore(LayoutStore.DefaultPath);
        var doc = store.Load();
        var storage = DesktopStorage.Create();
        if (storage is null) return 1;
        storage.IsClaimed = n => doc.Fences.Any(m => m.Items.Contains(n, StringComparer.OrdinalIgnoreCase));
        int moved = 0, stuck = 0;
        foreach (var m in doc.Fences)
            for (int i = 0; i < m.Items.Count; i++)
            {
                if (!storage.IsStored(m.Items[i]) || !DesktopStorage.Exists(m.Items[i])) continue;
                if (storage.MoveOut(m.Items[i]) is { } back) { m.Items[i] = back; moved++; } else stuck++;
            }
        foreach (var p in storage.List())
            if (!doc.Fences.Any(m => m.Items.Contains(p, StringComparer.OrdinalIgnoreCase)) && storage.MoveOut(p) is not null) moved++;
        store.Save(doc);
        Log.Info($"--restore-storage: moved {moved} item(s) back to the desktop; {stuck} still in use.");
        return stuck == 0 ? 0 : 2;
    }

    /// <summary>
    /// Moves every stored item back to the desktop; fence entries become desktop paths again. Files
    /// that are open in another program can't be moved: they are retried for a moment, then stay in
    /// storage under their fence entry (and are picked up again on the next start). Returns those.
    /// </summary>
    private List<string> UnstoreAll()
    {
        var stuck = new List<string>();
        if (_storage is null) return stuck;
        lock (_storageLock)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                stuck.Clear();
                foreach (var m in Document.Fences.ToArray())
                {
                    var items = m.Items.ToArray(); // EmergencyRestore may run while the UI thread edits a fence
                    foreach (var n in items)
                    {
                        if (!_storage.IsStored(n) || !DesktopStorage.Exists(n)) continue;
                        if (_storage.MoveOut(n) is { } back)
                        {
                            int i = m.Items.FindIndex(x => x.Equals(n, StringComparison.OrdinalIgnoreCase));
                            if (i >= 0) m.Items[i] = back;
                        }
                        else stuck.Add(n);
                    }
                }
                if (stuck.Count == 0) break;
                Thread.Sleep(200);
            }
            var claimed = new HashSet<string>(Document.Fences.ToArray().SelectMany(m => m.Items.ToArray()), StringComparer.OrdinalIgnoreCase);
            foreach (var p in _storage.List())
                if (!claimed.Contains(p)) _storage.MoveOut(p); // nothing unclaimed may stay behind
            if (stuck.Count > 0) Log.Error($"{stuck.Count} fenced item(s) are in use and stay in {_storage.Dir} until the next start: {string.Join(", ", stuck.Select(Path.GetFileName))}");
        }
        return stuck;
    }

    /// <summary>
    /// Moves items back to the desktop and positions them once Explorer lists them. Returns the items
    /// that could not be moved (open in another program); the caller keeps those in their fence.
    /// </summary>
    private List<string> ReturnToDesktop(IEnumerable<string> names, FenceSlots slots)
    {
        var back = new List<string>();
        var stuck = new List<string>();
        lock (_storageLock)
        {
            foreach (var n in names)
            {
                _parkedAt.Remove(n);
                if (_storage is not null && _storage.IsStored(n))
                {
                    if (!DesktopStorage.Exists(n)) continue; // deleted meanwhile: nothing to bring back
                    if (_storage.MoveOut(n) is { } d) { ForgetItemIcon(n); back.Add(d); }
                    else stuck.Add(n);
                }
                else if (_index.ContainsKey(n)) { ForgetItemIcon(n); back.Add(n); } // parked desktop icon
            }
        }
        RescanStorage();
        if (back.Count > 0)
        {
            _placements.Add(new PendingPlacement(back, slots, Environment.TickCount64 + 5000));
            ApplyPlacements();
        }
        return stuck;
    }

    private static void ReportInUse(IReadOnlyList<string> stuck, nint owner) =>
        Native.MessageBoxW(owner,
            $"{stuck.Count} item(s) are open in another program and stay in the fence for now:\n\n" +
            string.Join("\n", stuck.Select(Path.GetFileName)) + "\n\nClose them, then try again.",
            "OpenFences", 0x40 /*MB_ICONINFORMATION*/);

    private void ApplyPlacements()
    {
        if (_placements.Count == 0) return;
        long now = Environment.TickCount64;
        foreach (var p in _placements.ToList())
        {
            var present = p.Names.Where(_index.ContainsKey).Select(n => _index[n]).ToList();
            if (present.Count < p.Names.Count && now < p.Deadline) continue;
            _placements.Remove(p);
            if (present.Count > 0 && Desktop.IsValid)
                _ = PositionLoggedAsync(ToDesktopMoves(present, p.Slots.X, p.Slots.Y, p.Slots.Cols, p.Slots.Work), "return to desktop");
        }
        if (_placements.Count > 0) Native.SetTimer(_host, TimerRefresh, 150, 0);
    }

    /// <summary>
    /// Auto-arrange / align-to-grid only have to be off while something is parked. Once every fenced
    /// item is in storage, the user's own setting comes back.
    /// </summary>
    private async Task RestoreFlagsIfUnneededAsync()
    {
        if (Document.OriginalFolderFlags is not uint flags || _parking || _restoringFlags || _shutdown || BenchMode || !Desktop.IsValid) return;
        if (Environment.TickCount64 - _startedAt < 15_000) return; // the first desktop snapshots after sign-in can be incomplete
        if (FencedOnDesktop().Count > 0) return;
        _restoringFlags = true;
        try
        {
            await _bridge.SetFolderFlagsAsync(DesktopBridge.FWF_AUTOARRANGE | DesktopBridge.FWF_SNAPTOGRID, flags);
            if (FencedOnDesktop().Count == 0 && !_parking)
            {
                Document.OriginalFolderFlags = null;
                SaveNow();
                Log.Info("Nothing is parked any more: restored the desktop's auto-arrange/align-to-grid setting.");
            }
        }
        catch (Exception ex) { Log.Error("Restoring auto-arrange/align-to-grid failed", ex); }
        finally { _restoringFlags = false; }
    }

    // ---- parking --------------------------------------------------------------------------

    /// <summary>
    /// Where fenced icons are parked (list-view coordinates). Measured on Windows 11: with
    /// auto-arrange and align-to-grid off, Explorer keeps any off-screen position indefinitely; with
    /// align-to-grid on it snaps the icon to the nearest free cell (the bottom-right corner). So the
    /// park point is only safe while those flags stay off, and <see cref="AuditAsync"/> enforces that.
    /// </summary>
    private POINT ParkPoint()
    {
        Native.GetClientRect(Desktop.ListView, out var rc);
        return new POINT(rc.Right + 4000, rc.Bottom + 4000);
    }

    private async Task ParkAsync(IReadOnlyList<(DesktopItem Item, FenceWindow Fence)> items)
    {
        if (BenchMode || _shutdown || !Desktop.IsValid || items.Count == 0) return;
        if (_parking) { _parkAgain = true; return; } // the running pass re-audits when it finishes
        _parking = true;
        try
        {
            for (int attempt = 1; attempt <= 3 && items.Count > 0; attempt++)
            {
                try { await EnsureFreeLayoutAsync(); }
                catch (Exception ex) { Log.Error("Could not switch off auto-arrange/align; not parking", ex); return; }

                // Membership may have changed while we awaited (fence removed, icon dragged out):
                // only park what is still fenced, or a released icon could end up hidden.
                items = items.Where(x => _fences.Contains(x.Fence) && IsFenced(x.Item.ParsingName)).ToList();
                if (items.Count == 0 || _shutdown) return;

                var park = ParkPoint();
                var moves = items.Select(x => (x.Item.Pidl, park)).ToList();
                POINT?[] actual;
                try { actual = await _bridge.PositionAsync(moves); }
                catch (Exception ex) { Log.Error("Parking failed", ex); return; }

                var rejected = new List<(DesktopItem, FenceWindow)>();
                for (int i = 0; i < items.Count; i++)
                {
                    if (actual[i] is not { } got) continue; // item vanished meanwhile
                    if (Same(got, park)) _parkedAt[items[i].Item.ParsingName] = got;
                    else rejected.Add(items[i]);
                }
                if (rejected.Count == 0) return;
                // Almost always: something switched align-to-grid back on between our flag change and
                // the move. Re-assert the flags and try again; never fall back to a visible position.
                Log.Info($"Parking attempt {attempt}: Explorer moved {rejected.Count} icon(s) back; retrying.");
                items = rejected;
            }
            if (items.Count > 0) Log.Error($"{items.Count} fenced icon(s) could not be hidden; the next audit will retry.");
        }
        finally
        {
            _parking = false;
            if (_parkAgain) { _parkAgain = false; RequestAudit(); }
        }
    }

    // ---- desktop refresh detection ------------------------------------------------------------

    public const nuint TimerDesktopChanged = 7;
    private const int DesktopChangedSettleMs = 120;
    private nint _winEventHook;
    private static nint s_hookedListView, s_hookHost;

    /// <summary>
    /// A desktop refresh (F5, or one Explorer performs itself) moves every off-screen icon back into
    /// view, whatever the alignment settings (measured with --probe-park). While rebuilding, the
    /// desktop list view raises a burst of accessibility events (CREATE ×n, DESTROY, REORDER).
    /// An out-of-context WinEvent hook (nothing is injected into Explorer) turns that burst into an
    /// immediate refresh + re-park, so escaped icons are hidden again within a fraction of a second.
    /// </summary>
    private unsafe void HookDesktopChanges()
    {
        if (_winEventHook != 0) { Native.UnhookWinEvent(_winEventHook); _winEventHook = 0; }
        if (!Desktop.IsValid) return;
        uint tid = Native.GetWindowThreadProcessId(Desktop.ListView, out uint pid);
        s_hookedListView = Desktop.ListView;
        s_hookHost = _host;
        _winEventHook = Native.SetWinEventHook(Native.EVENT_OBJECT_CREATE, Native.EVENT_OBJECT_REORDER, 0,
            &OnDesktopWinEvent, pid, tid, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        if (_winEventHook == 0) Log.Error("Could not watch the desktop for refreshes; relying on the periodic check.");
    }

    [UnmanagedCallersOnly]
    private static void OnDesktopWinEvent(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Runs on our UI thread (out-of-context hooks are delivered through our message loop).
        // Re-arming the same timer id debounces the whole burst into one refresh.
        if (hwnd == s_hookedListView) Native.SetTimer(s_hookHost, TimerDesktopChanged, DesktopChangedSettleMs, 0);
    }

    // ---- audit: keep parked icons parked --------------------------------------------------

    public const nuint TimerAudit = 6;
    private const int AuditIntervalMs = 3000;
    private bool _parking, _parkAgain, _auditing;
    private bool _warnedFlags;

    public void RequestAudit() => Native.SetTimer(_host, TimerAudit, 50, 0);

    /// <summary>
    /// Every few seconds, verify that Explorer still has every fenced icon at the park point and that
    /// auto-arrange/align are still off. The desktop list view raises no event when icons move
    /// (measured), and other programs or the user can switch alignment back on, which pulls parked
    /// icons into view. Cost: one cross-process call per fenced icon plus one for the flags.
    /// </summary>
    private async Task AuditAsync()
    {
        if (_auditing || _parking || _shutdown || BenchMode || !Desktop.IsValid) return;
        var fenced = FencedOnDesktop();
        if (fenced.Count > 0 && StoreFencedDesktopItems()) fenced = FencedOnDesktop(); // files no longer in use
        if (fenced.Count == 0) { await RestoreFlagsIfUnneededAsync(); return; }
        _auditing = true;
        try
        {
            var (flags, positions) = await _bridge.AuditAsync(fenced.Select(x => x.Item.Pidl).ToList());
            const uint mask = DesktopBridge.FWF_AUTOARRANGE | DesktopBridge.FWF_SNAPTOGRID;
            if ((flags & mask) != 0 && !_warnedFlags)
            {
                _warnedFlags = true; // log once per session; still re-asserted every time
                Log.Info("Explorer's auto-arrange/align-to-grid was switched on while fences are active; switching it off again (restored on exit).");
            }
            var park = ParkPoint();
            var escaped = new List<(DesktopItem, FenceWindow)>();
            for (int i = 0; i < fenced.Count; i++)
                if (positions[i] is { } p && !Same(p, park)) { _parkedAt.Remove(fenced[i].Item.ParsingName); escaped.Add(fenced[i]); }
            if (escaped.Count > 0)
            {
                Log.Info($"Audit: {escaped.Count} fenced icon(s) were visible on the desktop; hiding them again.");
                await ParkAsync(escaped);
            }
            else if ((flags & mask) != 0) await EnsureFreeLayoutAsync();
        }
        catch (Exception ex) { Log.Error("Audit failed", ex); }
        finally { _auditing = false; }
    }

    private async Task EnsureFreeLayoutAsync()
    {
        const uint mask = DesktopBridge.FWF_AUTOARRANGE | DesktopBridge.FWF_SNAPTOGRID;
        uint old = await _bridge.SetFolderFlagsAsync(mask, 0);
        if (Document.OriginalFolderFlags is null && (old & mask) != 0)
        {
            Document.OriginalFolderFlags = old & mask;
            SaveNow(); // the only record of the user's setting: persist before anything can crash
        }
    }

    private bool IsFenced(string name) =>
        Document.Fences.Any(m => m.Items.Contains(name, StringComparer.OrdinalIgnoreCase));

    private RectI WorkAreaFor(RectI r) =>
        WorkAreas.FirstOrDefault(w => w.Contains(r.CenterX, r.CenterY), WorkAreas[0]);

    /// <summary>
    /// Screen slots → desktop list-view coordinates, always inside the work area and never on top of
    /// an icon that is already visible on the desktop.
    /// </summary>
    private List<(Pidl, POINT)> ToDesktopMoves(IReadOnlyList<DesktopItem> items, int originX, int originY, int cols, RectI work)
    {
        // Visible, unmoved icons in screen coordinates (parked and fenced icons don't occupy anything).
        var origin = new POINT(0, 0);
        Native.ClientToScreen(Desktop.ListView, ref origin);
        var moving = new HashSet<string>(items.Select(i => i.ParsingName), StringComparer.OrdinalIgnoreCase);
        Native.GetClientRect(Desktop.ListView, out var rc);
        var occupied = _index.Values
            .Where(i => !moving.Contains(i.ParsingName) && !IsFenced(i.ParsingName)
                        && i.Position.X < rc.Right && i.Position.Y < rc.Bottom && i.Position.X > -_spacing.X && i.Position.Y > -_spacing.Y)
            .Select(i => (X: i.Position.X + origin.X, Y: i.Position.Y + origin.Y)).ToList();
        int halfX = _spacing.X / 2, halfY = _spacing.Y / 2;
        bool IsFree(int x, int y) => !occupied.Any(o => Math.Abs(o.X - x) < halfX && Math.Abs(o.Y - y) < halfY);

        var slots = IconSlots.Layout(originX, originY, items.Count, cols, _spacing.X, _spacing.Y, work, IsFree);
        var result = new List<(Pidl, POINT)>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var p = new POINT(slots[i].X, slots[i].Y);
            Native.ScreenToClient(Desktop.ListView, ref p);
            result.Add((items[i].Pidl, p));
        }
        return result;
    }

    /// <summary>Desktop slots that reproduce the fence's layout (used on exit / fence removal).</summary>
    private FenceSlots SlotsOf(FenceWindow f)
    {
        float s = f.Model.Dpi / 96f;
        int cols = Math.Max(1, (f.Body.W - (int)(12 * s)) / Math.Max(1, _spacing.X));
        return new FenceSlots(f.Body.X + (int)(6 * s), f.Body.Y + (int)(36 * s), cols, WorkAreaFor(f.Body));
    }

    // ---- membership -----------------------------------------------------------------------

    public void Adopt(IReadOnlyList<string> names, FenceWindow fence, int index) => AdoptCore(names, fence, index);

    /// <summary>
    /// Adopts items dragged from the desktop into a fence. When any dropped file or folder shares a
    /// name with a live stored item, prompts the user (Replace / Keep both / Skip) right after OLE
    /// Drop returns so Explorer's drag loop is never stalled by a modal dialog.
    /// </summary>
    public void AdoptFromDesktop(IReadOnlyList<string> names, FenceWindow fence, int index)
    {
        if (_storage is null) { AdoptCore(names, fence, index); return; }
        bool hasLiveConflict = false;
        foreach (var n in names)
        {
            if (!IsFileSystemPath(n)) continue;
            string fileName = Path.GetFileName(n);
            if (string.IsNullOrEmpty(fileName)) continue;
            string storedTarget = Path.Combine(_storage.Dir, fileName);
            if (!storedTarget.Equals(n, StringComparison.OrdinalIgnoreCase) && DesktopStorage.Exists(storedTarget))
            {
                hasLiveConflict = true;
                break;
            }
        }
        if (!hasLiveConflict)
        {
            ClearDeadStoredClaims(names);
            AdoptCore(names, fence, index);
            return;
        }
        var copy = names.ToList();
        _ui.Post(_ => ResolveDesktopConflictsAndAdopt(copy, fence, index), null);
    }

    private static bool IsFileSystemPath(string path)
    {
        try { return Path.IsPathRooted(path); }
        catch (ArgumentException) { return false; }
    }

    private void ClearDeadStoredClaims(IEnumerable<string> incomingNames)
    {
        if (_storage is null) return;
        foreach (var n in incomingNames)
        {
            if (!IsFileSystemPath(n)) continue;
            string fileName = Path.GetFileName(n);
            if (string.IsNullOrEmpty(fileName)) continue;
            string storedTarget = Path.Combine(_storage.Dir, fileName);
            if (DesktopStorage.Exists(storedTarget)) continue;
            foreach (var m in Document.Fences)
                m.Items.RemoveAll(x => x.Equals(storedTarget, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void ResolveDesktopConflictsAndAdopt(List<string> names, FenceWindow fence, int index)
    {
        if (_shutdown || _storage is null || !_fences.Contains(fence)) return;

        int remainingConflicts = 0;
        foreach (var n in names)
        {
            if (!IsFileSystemPath(n)) continue;
            string fn = Path.GetFileName(n);
            if (string.IsNullOrEmpty(fn)) continue;
            string st = Path.Combine(_storage.Dir, fn);
            if (!st.Equals(n, StringComparison.OrdinalIgnoreCase) && DesktopStorage.Exists(st))
                remainingConflicts++;
        }

        ConflictAction? batchAction = null;
        var toAdopt = new List<string>();
        var asidesToRecycle = new List<string>();
        var inUse = new List<string>();
        bool replacedAny = false;

        foreach (var n in names)
        {
            if (_shutdown || !_fences.Contains(fence)) return;
            string fileName = IsFileSystemPath(n) ? Path.GetFileName(n) : "";
            string storedTarget = string.IsNullOrEmpty(fileName) ? "" : Path.Combine(_storage.Dir, fileName);

            if (storedTarget.Length > 0 && !storedTarget.Equals(n, StringComparison.OrdinalIgnoreCase) && DesktopStorage.Exists(storedTarget))
            {
                if (!DesktopStorage.Exists(n)) continue;
                var owner = Document.Fences.FirstOrDefault(m => m.Items.Contains(storedTarget, StringComparer.OrdinalIgnoreCase));
                ConflictAction action;
                if (batchAction is { } cached) action = cached;
                else
                {
                    string uniqueName = Path.GetFileName(_storage.UniqueName(_storage.Dir, fileName));
                    var choice = ConflictPrompt(new NameConflict(n, storedTarget, owner?.Title, fence.Model.Title, uniqueName, remainingConflicts));
                    action = choice.Action;
                    if (choice.ApplyToAll) batchAction = action;
                }
                remainingConflicts = Math.Max(0, remainingConflicts - 1);

                switch (action)
                {
                    case ConflictAction.Replace:
                        if (_storage.IsMovable(n))
                        {
                            lock (_storageLock)
                            {
                                if (_shutdown) return;
                                var outcome = _storage.ReplaceItem(storedTarget, n, out string aside);
                                if (outcome == DesktopStorage.Outcome.Moved)
                                {
                                    asidesToRecycle.Add(aside);
                                    _index.Remove(n);
                                    _parkedAt.Remove(n);
                                    _stored.Remove(storedTarget);
                                    ForgetItemIcon(storedTarget);
                                    replacedAny = true;
                                    if (!fence.Model.Items.Contains(storedTarget, StringComparer.OrdinalIgnoreCase))
                                        toAdopt.Add(storedTarget);
                                }
                                else inUse.Add(n);
                            }
                        }
                        else
                        {
                            lock (_storageLock)
                            {
                                if (_shutdown) return;
                                var outcome = _storage.SetAside(storedTarget, out string aside);
                                if (outcome == DesktopStorage.Outcome.Moved)
                                {
                                    asidesToRecycle.Add(aside);
                                    int sameIdx = fence.Model.Items.FindIndex(x => x.Equals(storedTarget, StringComparison.OrdinalIgnoreCase));
                                    if (sameIdx >= 0)
                                    {
                                        fence.Model.Items[sameIdx] = n;
                                        foreach (var m in Document.Fences)
                                            if (m != fence.Model) m.Items.RemoveAll(x => x.Equals(storedTarget, StringComparison.OrdinalIgnoreCase));
                                    }
                                    else
                                    {
                                        foreach (var m in Document.Fences)
                                            m.Items.RemoveAll(x => x.Equals(storedTarget, StringComparison.OrdinalIgnoreCase));
                                        toAdopt.Add(n);
                                    }
                                    _stored.Remove(storedTarget);
                                    ForgetItemIcon(storedTarget);
                                    ForgetItemIcon(n);
                                    replacedAny = true;
                                }
                                else inUse.Add(storedTarget);
                            }
                        }
                        break;
                    case ConflictAction.KeepBoth:
                        toAdopt.Add(n);
                        break;
                    case ConflictAction.Skip:
                        break;
                }
            }
            else
            {
                ClearDeadStoredClaims([n]);
                toAdopt.Add(n);
            }
        }

        foreach (var aside in asidesToRecycle)
            if (!ShellOps.Recycle(aside) && DesktopStorage.Exists(aside))
            {
                Log.Error($"Could not recycle the replaced item {aside}; returning it to the desktop.");
                lock (_storageLock) _storage.MoveOut(aside);
            }

        if (replacedAny)
        {
            SaveNow();
            RescanStorage();
            MembershipChanged();
            var stray = FencedOnDesktop()
                .Where(x => !_parkedAt.TryGetValue(x.Item.ParsingName, out var at) || !Same(at, x.Item.Position))
                .ToList();
            if (stray.Count > 0) _ = ParkAsync(stray);
        }
        if (toAdopt.Count > 0) AdoptCore(toAdopt, fence, index);
        if (inUse.Count > 0) ReportInUse(inUse, fence.Hwnd);
    }

    public void OnExternalDragOut(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return;
        _dragOutWatch = names.ToList();
        _dragOutWatchUntil = Environment.TickCount64 + 3000;
        RequestRefresh();
    }

    private void AdoptCore(IReadOnlyList<string> names, FenceWindow fence, int index)
    {
        var target = fence.Model;
        // Translate the visual index (which skips missing items) to a model index.
        var visible = ItemsOf(target);
        int modelIndex = index >= visible.Count ? target.Items.Count
            : target.Items.FindIndex(n => n.Equals(visible[index].ParsingName, StringComparison.OrdinalIgnoreCase));
        if (modelIndex < 0) modelIndex = target.Items.Count;

        foreach (var name in names)
        {
            bool wasFenced = false;
            foreach (var m in Document.Fences)
            {
                int i = m.Items.FindIndex(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (i < 0) continue;
                wasFenced = true;
                m.Items.RemoveAt(i);
                if (m == target && i < modelIndex) modelIndex--;
            }
            if (!wasFenced) ForgetItemIcon(name);
        }
        target.Items.InsertRange(Math.Clamp(modelIndex, 0, target.Items.Count), names);
        MembershipChanged();

        StoreFencedDesktopItems(); // desktop files leave the desktop right away
        var toPark = names.Where(n => _index.ContainsKey(n) && IsFenced(n) && !_parkedAt.ContainsKey(n)).Select(n => (_index[n], fence)).ToList();
        _ = ParkAsync(toPark);
    }

    public void ReleaseToDesktop(IReadOnlyList<string> names, POINT? screenAt, FenceWindow from)
    {
        // Drop point, or just beside the fence (never underneath it, where it would be hidden).
        var wa = WorkAreaFor(from.Body);
        POINT origin = screenAt is { } at
            ? new POINT(at.X - _spacing.X / 2, at.Y - _spacing.Y / 3)
            : from.Body.Right + _spacing.X < wa.Right
                ? new POINT(from.Body.Right + 12, from.Body.Y)
                : new POINT(from.Body.X - _spacing.X - 12, from.Body.Y);
        // Membership changes only for what actually left storage: a file that is open elsewhere
        // stays in its fence rather than becoming an invisible, unclaimed stored file.
        var stuck = ReturnToDesktop(names, new FenceSlots(origin.X, origin.Y, 1, wa));
        var left = names.Except(stuck, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var m in Document.Fences) m.Items.RemoveAll(left.Contains);
        MembershipChanged();
        if (stuck.Count > 0) ReportInUse(stuck, from.Hwnd);
    }

    private async Task PositionLoggedAsync(List<(Pidl, POINT)> moves, string what)
    {
        try { await _bridge.PositionAsync(moves); }
        catch (Exception ex) { Log.Error($"Moving icons ({what}) failed", ex); }
    }

    /// <summary>
    /// Safety net: an icon in no fence that sits outside the visible desktop (crash while parked,
    /// corrupt layout, an interrupted release) is brought back on-screen.
    /// </summary>
    private void RecoverOrphans(IEnumerable<DesktopItem> items)
    {
        if (BenchMode || !Desktop.IsValid) return;
        Native.GetClientRect(Desktop.ListView, out var rc);
        var orphans = items.Where(i => (i.Position.X >= rc.Right || i.Position.Y >= rc.Bottom || i.Position.X < -_spacing.X || i.Position.Y < -_spacing.Y)
                                       && !IsFenced(i.ParsingName)).ToList();
        if (orphans.Count == 0) return;
        Log.Info($"Recovering {orphans.Count} off-screen desktop icon(s).");
        var wa = Monitors().First(m => m.Primary).WorkArea;
        _ = PositionLoggedAsync(ToDesktopMoves(orphans, wa.Right - _spacing.X * 2, wa.Y + 8, 1, wa), "recover");
    }

    public void SortByName(FenceWindow f)
    {
        f.Model.Items.Sort((a, b) => string.Compare(Lookup(a)?.DisplayName ?? a, Lookup(b)?.DisplayName ?? b, StringComparison.CurrentCultureIgnoreCase));
        MembershipChanged();
    }

    private void MembershipChanged()
    {
        _itemsCache.Clear();
        foreach (var f in _fences) f.OnItemsChanged();
        ScheduleSave();
    }

    public void RenameItem(DesktopItem item, string newName, nint hwnd)
    {
        var renamed = ShellOps.Rename(item.Pidl, newName, hwnd);
        if (renamed is null) { Log.Info($"Rename of '{item.DisplayName}' was rejected by the shell."); return; }
        // Desktop items: the resulting SHCNE_RENAMEITEM keeps fence membership in sync. Stored items are
        // updated right away (file-system notifications are not reliable on every machine).
        if (item.Stored && ShellOps.ParsingName(renamed) is { } now && !now.Equals(item.ParsingName, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var m in Document.Fences)
            {
                // An entry for a deleted file that had the new name would now point at this item too.
                m.Items.RemoveAll(n => n.Equals(now, StringComparison.OrdinalIgnoreCase));
                int i = m.Items.FindIndex(n => n.Equals(item.ParsingName, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) m.Items[i] = now;
            }
            Renderer.ForgetIcon(item.ParsingName);
            SaveNow();
            RescanStorage();
            MembershipChanged();
        }
    }

    // ---- fence lifecycle ---------------------------------------------------------------------

    public FenceWindow CreateFence(RectI? at = null)
    {
        var model = DefaultFence();
        if (at is { } r) model.Bounds = r;
        else
        {
            // Cascade new fences so they don't stack exactly on top of each other.
            int step = (int)(28 * model.Dpi / 96f) * (_fences.Count % 8);
            model.Bounds = model.Bounds.Offset(step, step);
        }
        model.Title = $"Fence {Document.Fences.Count + 1}";
        Document.Fences.Add(model);
        var f = new FenceWindow(this, model, model.Bounds);
        _fences.Add(f);
        ScheduleSave();
        f.BeginRenameFence();
        return f;
    }

    public void CreateFenceNear(FenceWindow f)
    {
        var b = f.Body;
        var wa = WorkAreas.FirstOrDefault(w => w.Contains(b.CenterX, b.CenterY), WorkAreas[0]);
        int gap = (int)(8 * f.Model.Dpi / 96f);
        var r = b.Right + gap + b.W <= wa.Right ? b with { X = b.Right + gap } : b with { Y = Math.Min(b.Bottom + gap, wa.Bottom - b.H) };
        CreateFence(r);
    }

    public void RemoveFence(FenceWindow f)
    {
        var slots = SlotsOf(f);
        var stuck = ReturnToDesktop(f.Model.Items.ToList(), slots);
        if (stuck.Count > 0)
        {
            // Keep the fence with what is still in use, so nothing is left stored without an owner.
            var keep = stuck.ToHashSet(StringComparer.OrdinalIgnoreCase);
            f.Model.Items.RemoveAll(n => !keep.Contains(n));
            MembershipChanged();
            ReportInUse(stuck, f.Hwnd);
            return;
        }
        Document.Fences.Remove(f.Model);
        _fences.Remove(f);
        _animating.Remove(f);
        f.Dispose();
        MembershipChanged();
    }

    public void ApplyTransparencyToAll(int percent)
    {
        foreach (var f in _fences) f.SetTransparency(percent);
    }

    public void SetFencesVisible(bool visible)
    {
        FencesVisible = visible;
        foreach (var f in _fences) Native.ShowWindow(f.Hwnd, visible ? Native.SW_SHOWNOACTIVATE : Native.SW_HIDE);
    }

    public void OnFenceWindowLost(FenceWindow f)
    {
        if (_shutdown || _reattaching || !_fences.Contains(f)) return;
        // Our parent (Explorer's desktop) is gone. Wait for it to come back.
        Native.SetTimer(_host, TimerReattach, 1000, 0);
    }

    public void Reattach()
    {
        Desktop = DesktopWindows.Find();
        if (!Desktop.IsValid)
        {
            if (++_reattachTries < 30) Native.SetTimer(_host, TimerReattach, 1000, 0);
            return;
        }
        _reattachTries = 0;
        bool any = false;
        _reattaching = true; // our own DestroyWindow must not be mistaken for losing the desktop
        try
        {
            foreach (var f in _fences)
            {
                if (f.Hwnd != 0 && Native.GetParent(f.Hwnd) == Desktop.DefView) continue; // already home
                f.Reattach();
                any = true;
            }
        }
        finally { _reattaching = false; }
        Native.KillTimer(_host, TimerReattach);
        if (!BenchMode && Desktop.ListView != s_hookedListView) HookDesktopChanges(); // new Explorer, new list view
        if (!any) return;
        _parkedAt.Clear(); // a fresh Explorer re-lays out icons
        RequestRefresh();
    }

    public void OnDisplayChange()
    {
        var monitors = Monitors();
        foreach (var f in _fences) f.SetBody(RestoreBody(f.Model, monitors), persist: false);
        _ = UpdateWallpaperAsync();
        _parkedAt.Clear();
        RequestRefresh();
    }

    public void CapturePlacement(FenceWindow f)
    {
        var rc = new RECT(f.Body.X, f.Body.Y, f.Body.Right, f.Body.Bottom);
        var mon = Native.MonitorFromRect(rc, Native.MONITOR_DEFAULTTONEAREST);
        MONITORINFOEXW mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFOEXW);
        Native.GetMonitorInfoW(mon, &mi);
        f.Model.Bounds = f.Body;
        f.Model.Monitor = new string(mi.szDevice);
        f.Model.MonitorWorkArea = RectI.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
        uint dpi = Native.GetDpiForMonitor(mon, Native.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 ? dx : 96;
        if (dpi != f.Model.Dpi) { f.Model.Dpi = dpi; f.Render(); }
    }

    // ---- geometry helpers ---------------------------------------------------------------------

    public POINT ToParent(POINT screen)
    {
        if (Desktop.DefView != 0) Native.ScreenToClient(Desktop.DefView, ref screen);
        return screen;
    }

    public IReadOnlyList<RectI> WorkAreas => Monitors().Select(m => m.WorkArea).ToList();

    public IReadOnlyList<RectI> OtherRects(FenceWindow self) => _fences.Where(f => f != self).Select(f => f.VisibleRect).ToList();

    [ThreadStatic] private static List<MonitorDesc>? s_monitors;

    public static List<MonitorDesc> Monitors()
    {
        s_monitors = [];
        Native.EnumDisplayMonitors(0, 0, &MonitorProc, 0);
        if (s_monitors.Count == 0)
        {
            var vs = Native.VirtualScreen();
            var r = RectI.FromLTRB(vs.Left, vs.Top, vs.Right, vs.Bottom);
            s_monitors.Add(new MonitorDesc("", r, r, 96, true));
        }
        return s_monitors;
    }

    [UnmanagedCallersOnly]
    private static int MonitorProc(nint mon, nint hdc, RECT* rc, nint data)
    {
        MONITORINFOEXW mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (Native.GetMonitorInfoW(mon, &mi))
        {
            uint dpi = Native.GetDpiForMonitor(mon, Native.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 ? dx : 96;
            s_monitors!.Add(new MonitorDesc(new string(mi.szDevice),
                RectI.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
                RectI.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom),
                dpi, (mi.dwFlags & 1) != 0));
        }
        return 1;
    }

    public bool IsCursorOverBareDesktop(nint dataObject, uint lastDropEffect)
    {
        Native.GetCursorPos(out var pt);
        bool onSurface = DesktopWindows.IsDesktopSurface(Native.WindowFromPoint(pt), Desktop);
        if (!onSurface) return false;
        bool dropHighlighted = DesktopWindows.HasDropHighlightedItem(Desktop.ListView);
        int imgType = -1;
        string? insert = null;
        if (ShellOps.TryReadDropDescription(dataObject, out int t, out string ins))
        {
            imgType = t;
            insert = ins;
        }
        return DropTargetClassifier.IsBareDesktopRelease(
            onSurface, dropHighlighted, lastDropEffect, imgType, insert, ShellOps.DesktopDisplayName());
    }

    // ---- icons & rendering -----------------------------------------------------------------

    public ID2D1Bitmap? Icon(DesktopItem item, int size)
    {
        var bmp = Renderer.Icon(item.ParsingName, size);
        if (bmp is not null || !_iconPending.Add((item.ParsingName, size))) return bmp;
        string key = item.ParsingName;
        // Paint last session's icon right away; the fresh extraction below replaces it.
        if (!_iconsReadyLogged && _iconCache?.Get(key, size) is { } cached)
        {
            Renderer.AddIcon(key, size, cached);
            bmp = Renderer.Icon(key, size);
            _iconsFromCache++;
            _lastCacheHitAt = SinceProcessStart();
        }
        _iconsOutstanding++; _iconsRequested++;
        _icons.Request(item.Pidl, size, px =>
        {
            if (px is not null) Renderer.AddIcon(key, size, px);
            _iconsOutstanding--;
            InvalidateAll();
            LogStartupIfComplete();
        });
        return bmp;
    }

    public void InvalidateAll() => Native.SetTimer(_host, TimerRender, 10, 0);

    public void StartAnimating(FenceWindow f)
    {
        if (_animating.Count == 0) { _lastTick = Stopwatch.GetTimestamp(); Native.SetTimer(_host, TimerAnimate, 8, 0); }
        _animating.Add(f);
    }

    public void OnTimer(nuint id)
    {
        switch (id)
        {
            case TimerAnimate:
            {
                long now = Stopwatch.GetTimestamp();
                float dt = Math.Min(0.05f, (now - _lastTick) / (float)Stopwatch.Frequency);
                _lastTick = now;
                _animating.RemoveWhere(f => !f.Tick(dt));
                if (_animating.Count == 0) Native.KillTimer(_host, TimerAnimate);
                break;
            }
            case TimerSave:
                Native.KillTimer(_host, TimerSave);
                SaveNow();
                break;
            case TimerRefresh:
                Native.KillTimer(_host, TimerRefresh);
                _ = RefreshAsync();
                break;
            case TimerRender:
                Native.KillTimer(_host, TimerRender);
                foreach (var f in _fences) f.Render();
                break;
            case TimerReattach:
                Native.KillTimer(_host, TimerReattach);
                Reattach();
                break;
            case TimerAudit:
                Native.SetTimer(_host, TimerAudit, AuditIntervalMs, 0); // (re)arm the periodic cadence
                _ = AuditAsync();
                break;
            case TimerDesktopChanged:
                // Explorer rebuilt the desktop view: pick up new/removed items and re-park escapees.
                Native.KillTimer(_host, TimerDesktopChanged);
                _ = RefreshAsync();
                break;
        }
    }

    public void ScheduleSave() => Native.SetTimer(_host, TimerSave, 600, 0);

    private void SaveNow()
    {
        if (BenchMode) return; // benchmarks may run next to a real instance: never write its layout
        try { _store.Save(Document); }
        catch (Exception ex) { Log.Error("Saving layout failed", ex); }
    }

    // ---- external drops (files from other folders / apps) ------------------------------------

    public uint ExternalDragEnter(nint data, uint keys, POINT pt, uint allowed) => _extDrop.DragEnter(data, keys, pt, allowed);

    public uint ExternalDragOver(uint keys, POINT pt, uint allowed) => _extDrop.DragOver(keys, pt, allowed);

    public void ExternalDragLeave() => _extDrop.DragLeave();

    /// <summary>
    /// Lets the shell copy/move/link the items onto the desktop exactly as a desktop drop would,
    /// then adopts what actually *arrives* (see <see cref="ArrivalMatcher"/>). Predicting the
    /// resulting name is not enough: choosing "Keep both" on a name collision produces "x (2)", linking a special folder creates
    /// "This PC - Shortcut.lnk", and virtual sources (zip viewers, browsers, mail) report no paths.
    /// </summary>
    public uint ExternalDrop(nint data, uint keys, POINT pt, uint allowed, FenceWindow fence, int index)
    {
        var names = ShellOps.NamesFromDataObject(data);
        RescanStorage();
        var before = ArrivalPool().ToList();
        var expected = _extDrop.ExpectedNames(names).ToList();
        var preExisting = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in expected)
        {
            if (before.Contains(p, StringComparer.OrdinalIgnoreCase)) preExisting[p] = CaptureStamp(p);
            else if (!DesktopStorage.Exists(p))
            {
                // Drop dead ghost entries for this path so another fence doesn't hijack a newly dropped file.
                foreach (var m in Document.Fences)
                    m.Items.RemoveAll(x => x.Equals(p, StringComparison.OrdinalIgnoreCase));
            }
        }
        long startedSeq = _shellEventSeq;

        uint eff = _extDrop.Drop(data, keys, pt, allowed);
        // Do NOT gate on the returned effect: for an optimized move (same drive, the usual case when
        // dragging from an Explorer folder) the shell performs the move itself, asynchronously, and
        // reports DROPEFFECT_NONE so the source won't delete anything. Watching for arrivals is
        // always safe: only items that actually appear on the desktop, at most as many as were
        // dropped, within the time window, are adopted.
        _arrivals.Add(new PendingArrival(
            new ArrivalMatcher(before, expected, names.Count > 0 ? names.Count : null, Environment.TickCount64),
            fence, index, preExisting, startedSeq));
        RequestRefresh();
        return eff;
    }

    // ---- shutdown ----------------------------------------------------------------------------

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
        if (_shutdown) return;
        _shutdown = true;
        if (_winEventHook != 0) { Native.UnhookWinEvent(_winEventHook); _winEventHook = 0; }
        SaveNow();

        var slots = _fences.Select(f => (f.Model, SlotsOf(f))).ToList();
        List<string> stuck = [];
        if (keepStored)
        {
            Log.Info("Session ending: fenced items stay in the storage folder until the next start.");
            if (_storage is not null && _storage.List().Count > 0) AutoStart.ScheduleStorageRestore("fenced files kept in storage over sign-out");
        }
        else stuck = UnstoreAll();
        _stuckAtSessionEnd = sessionEnding && stuck.Count > 0;
        SaveNow(); // fence entries now name desktop paths again: persist before anything else can fail

        // Destroy our child windows *before* blocking on Explorer, so Explorer can never be
        // waiting on a window owned by this (blocked) thread.
        foreach (var f in _fences) f.Dispose();
        _fences.Clear();

        RestoreDesktop(slots);
        SaveNow();
        try { SaveIconCache(background: false); } catch (Exception ex) { Log.Error("Saving the icon cache failed", ex); }

        if (stuck.Count > 0 && !sessionEnding && _storage is not null)
            Native.MessageBoxW(0,
                $"{stuck.Count} fenced item(s) are open in another program and could not be moved back to the desktop:\n\n" +
                string.Join("\n", stuck.Select(Path.GetFileName)) +
                $"\n\nThey are safe in \"{_storage.Dir}\" and stay in their fence. They return to the desktop the next time OpenFences exits.",
                "OpenFences", 0x40 /*MB_ICONINFORMATION*/);
    }

    /// <summary>
    /// Blocking restore through the bridge thread. Each step is independent: a failed icon move
    /// never skips the flag restore, and the saved original flags are only forgotten once the
    /// restore has been verified, so a failure is retried on the next start/exit.
    /// </summary>
    private void RestoreDesktop(List<(FenceModel Model, FenceSlots Slots)> slots)
    {
        // A benchmark may run next to a live instance; restoring flags would un-hide that instance's icons.
        if (BenchMode) return;
        try
        {
            if (Desktop.IsValid && slots.Count > 0)
            {
                // Items that just came back from storage appear in Explorer's view asynchronously:
                // wait (briefly) until it lists them, so they can be laid out where their fence was.
                var wanted = slots.SelectMany(s => s.Model.Items)
                    .Where(n => _index.ContainsKey(n) || File.Exists(n) || Directory.Exists(n))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var sw = Stopwatch.StartNew();
                while (true)
                {
                    var t = _bridge.SnapshotAsync();
                    if (!t.Wait(TimeSpan.FromSeconds(2))) break;
                    var idx = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
                    foreach (var it in t.Result.Items) idx.TryAdd(it.ParsingName, it);
                    _index = idx;
                    if (wanted.All(idx.ContainsKey) || sw.ElapsedMilliseconds > 3000) break;
                    Thread.Sleep(60);
                }
                var moves = new List<(Pidl, POINT)>();
                foreach (var (m, s) in slots)
                    moves.AddRange(ToDesktopMoves(m.Items.Where(_index.ContainsKey).Select(n => _index[n]).ToList(), s.X, s.Y, s.Cols, s.Work));
                if (moves.Count > 0 && !_bridge.PositionAsync(moves).Wait(TimeSpan.FromSeconds(5)))
                    Log.Error("Restoring icon positions timed out.");
            }
        }
        catch (Exception ex) { Log.Error("Restoring icon positions failed", ex); }

        try
        {
            if (Document.OriginalFolderFlags is uint flags)
            {
                var t = _bridge.SetFolderFlagsAsync(DesktopBridge.FWF_AUTOARRANGE | DesktopBridge.FWF_SNAPTOGRID, flags);
                if (t.Wait(TimeSpan.FromSeconds(5))) Document.OriginalFolderFlags = null; // verified inside SetFolderFlagsAsync
                else Log.Error("Restoring auto-arrange/snap timed out; will retry next time.");
            }
        }
        catch (Exception ex) { Log.Error("Restoring auto-arrange/snap failed; will retry next time", ex); }
    }

    /// <summary>Puts stored items back on the desktop after <see cref="Shutdown"/> kept them (log-off cancelled).</summary>
    public void ReleaseStorage()
    {
        var stuck = UnstoreAll();
        SaveNow();
        if (stuck.Count > 0) ReportInUse(stuck, 0);
    }

    private bool _stuckAtSessionEnd;

    /// <summary>
    /// WM_ENDSESSION(TRUE): editors that still held fenced documents at WM_QUERYENDSESSION have closed
    /// them by now, so retry. Anything still stuck is moved back by a RunOnce entry at the next sign-in.
    /// </summary>
    public void FinishSessionEnd()
    {
        if (!_stuckAtSessionEnd) return;
        var stuck = UnstoreAll();
        SaveNow();
        if (stuck.Count > 0) AutoStart.ScheduleStorageRestore("files still in use at sign-out");
    }


    /// <summary>
    /// Last-chance restore from an unhandled exception on an arbitrary thread: touches no windows,
    /// moves stored files back and asks Explorer (via the bridge thread) to restore icons and flags.
    /// </summary>
    public void EmergencyRestore()
    {
        if (_shutdown) return;
        lock (_storageLock) _shutdown = true; // waits for an in-flight store on the UI thread; stops any further one
        // Independent steps: a failure in one never skips the next.
        List<(FenceModel, FenceSlots)> slots = [];
        try { slots = _fences.ToArray().Select(f => (f.Model, SlotsOf(f))).ToList(); }
        catch (Exception ex) { Log.Error("Emergency restore: reading fence geometry failed", ex); }
        try
        {
            if (UnstoreAll().Count > 0) AutoStart.ScheduleStorageRestore("files still in use after a crash");
        }
        catch (Exception ex) { Log.Error("Emergency restore: moving stored items back failed", ex); }
        try { SaveNow(); } catch (Exception ex) { Log.Error("Emergency restore: saving failed", ex); }
        try { RestoreDesktop(slots); } catch (Exception ex) { Log.Error("Emergency restore: restoring the desktop failed", ex); }
        try { SaveNow(); } catch (Exception ex) { Log.Error("Emergency restore: saving failed", ex); }
    }

    public void Dispose()
    {
        Shutdown();
        Watcher?.Dispose();
        StorageWatcher?.Dispose();
        _icons.Dispose();
        _bridge.Dispose();
        Renderer.Dispose();
    }
}
