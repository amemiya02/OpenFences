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
/// and Explorer's real desktop icons (which are "parked" while they live inside a fence).
///
/// Core invariant: when OpenFences is not running the desktop is a normal desktop. On exit every
/// fenced icon is laid out where its fence was and Explorer's original folder flags are restored.
/// </summary>
internal sealed unsafe class FenceManager : IDisposable
{
    public const nuint TimerAnimate = 1, TimerSave = 2, TimerRefresh = 3, TimerRender = 4, TimerReattach = 5;

    private readonly nint _host;
    private readonly LayoutStore _store = new(LayoutStore.DefaultPath);
    private readonly DesktopBridge _bridge = new();
    private readonly IconLoader _icons;
    private readonly List<FenceWindow> _fences = [];
    private readonly HashSet<FenceWindow> _animating = [];
    private readonly HashSet<(string, int)> _iconPending = [];
    private readonly Dictionary<string, POINT> _parkedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, List<DesktopItem>> _itemsCache = [];
    private readonly List<(ArrivalMatcher Matcher, FenceWindow Fence, int Index)> _arrivals = [];
    private readonly DesktopDropForwarder _extDrop;
    private Dictionary<string, DesktopItem> _index = new(StringComparer.OrdinalIgnoreCase);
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
    /// <summary>--bench: show every desktop item in the first fence, never park, never touch Explorer settings.</summary>
    public bool BenchMode { get; init; }
    public PerfRecorder? Perf { get; init; }
    public IReadOnlyList<FenceWindow> Fences => _fences;
    public bool FencesVisible { get; private set; } = true;
    public ChangeWatcher? Watcher { get; set; }

    public FenceManager(nint host, SynchronizationContext ui)
    {
        _host = host;
        _extDrop = new DesktopDropForwarder(host);
        _icons = new IconLoader(ui);
        Document = _store.Load();
        try { DropHelper = ComHelper.Create<IDropTargetHelper>(ShellGuids.CLSID_DragDropHelper, Native.CLSCTX_INPROC_SERVER); }
        catch (COMException ex) { Log.Error("Drag image helper unavailable", ex); }
    }

    // ---- startup --------------------------------------------------------------------------

    public async Task StartAsync()
    {
        Desktop = DesktopWindows.Find();
        if (!Desktop.IsValid) Log.Error("Desktop view not found; fences will run as standalone windows.");

        if (Document.Fences.Count == 0) Document.Fences.Add(DefaultFence());
        var monitors = Monitors();
        foreach (var m in Document.Fences) _fences.Add(new FenceWindow(this, m, RestoreBody(m, monitors)));

        _ = UpdateWallpaperAsync();
        await RefreshAsync();
        if (!BenchMode)
        {
            Native.SetTimer(_host, TimerAudit, AuditIntervalMs, 0);
            HookDesktopChanges();
        }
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
        uint e1 = h.DragEnter(data, 0, pt, all), e2 = h.DragOver(0, pt, all), e3 = h.Drop(data, 0, pt, all);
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
                try { snap = await _bridge.SnapshotAsync(); }
                catch (Exception ex) { Log.Error("Desktop snapshot failed", ex); return; }

                var index = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in snap.Items) index.TryAdd(it.ParsingName, it);
                _index = index;
                if (snap.Spacing.X > 0) _spacing = snap.Spacing;
                DesktopIconSize = snap.IconSize is >= 16 and <= 256 ? snap.IconSize : 48;
                _itemsCache.Clear();

                long now = Environment.TickCount64;
                foreach (var a in _arrivals.ToList())
                {
                    var arrived = a.Matcher.Match(snap.Items.Select(i => i.ParsingName), IsFenced, now);
                    if (arrived.Count > 0 && _fences.Contains(a.Fence)) AdoptCore(arrived, a.Fence, a.Index);
                    if (a.Matcher.IsDone(now)) _arrivals.Remove(a);
                }
                // Shell moves/copies complete asynchronously, and file-change notifications can be
                // unreliable: keep looking while a drop is still expecting items.
                if (_arrivals.Count > 0) Native.SetTimer(_host, TimerRefresh, 500, 0);

                foreach (var f in _fences) f.OnItemsChanged();
                RecoverOrphans(snap.Items);

                // Anything fenced that Explorer shows somewhere else (new file, Explorer restart,
                // display change re-layout) gets parked again.
                var stray = _fences.SelectMany(f => ItemsOf(f.Model).Select(i => (i, f)))
                    .Where(x => !_parkedAt.TryGetValue(x.i.ParsingName, out var at) || !Same(at, x.i.Position))
                    .ToList();
                if (stray.Count > 0) await ParkAsync(stray);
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
                foreach (var m in Document.Fences)
                {
                    int i = m.Items.FindIndex(n => n.Equals(c.Name1, StringComparison.OrdinalIgnoreCase));
                    if (i >= 0) { m.Items[i] = c.Name2; ScheduleSave(); }
                }
                if (_parkedAt.Remove(c.Name1, out var at)) _parkedAt[c.Name2] = at;
                Renderer.ForgetIcon(c.Name1);
                break;
            case ChangeWatcher.SHCNE_UPDATEITEM or ChangeWatcher.SHCNE_UPDATEIMAGE when c.Name1 is not null:
                Renderer.ForgetIcon(c.Name1);
                _iconPending.RemoveWhere(k => k.Item1.Equals(c.Name1, StringComparison.OrdinalIgnoreCase));
                break;
            case ChangeWatcher.SHCNE_ASSOCCHANGED:
                foreach (var n in _index.Keys) Renderer.ForgetIcon(n);
                _iconPending.Clear();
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
        foreach (var n in m.Items) if (_index.TryGetValue(n, out var it)) list.Add(it);
        _itemsCache[m.Id] = list;
        return list;
    }

    public bool IsDesktopItem(string name) => _index.ContainsKey(name);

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
        var fenced = _fences.SelectMany(f => ItemsOf(f.Model).Select(i => (i, f))).ToList();
        if (fenced.Count == 0) return;
        _auditing = true;
        try
        {
            var (flags, positions) = await _bridge.AuditAsync(fenced.Select(x => x.i.Pidl).ToList());
            const uint mask = DesktopBridge.FWF_AUTOARRANGE | DesktopBridge.FWF_SNAPTOGRID;
            if ((flags & mask) != 0 && !_warnedFlags)
            {
                _warnedFlags = true; // log once per session; still re-asserted every time
                Log.Info("Explorer's auto-arrange/align-to-grid was switched on while fences are active; switching it off again (restored on exit).");
            }
            var park = ParkPoint();
            var escaped = new List<(DesktopItem, FenceWindow)>();
            for (int i = 0; i < fenced.Count; i++)
                if (positions[i] is { } p && !Same(p, park)) { _parkedAt.Remove(fenced[i].i.ParsingName); escaped.Add(fenced[i]); }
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

    /// <summary>Desktop icon positions that reproduce the fence's layout (used on exit / fence removal).</summary>
    private List<(Pidl, POINT)> LayoutInFence(FenceWindow f, IReadOnlyList<DesktopItem> items)
    {
        float s = f.Model.Dpi / 96f;
        int cols = Math.Max(1, (f.Body.W - (int)(12 * s)) / Math.Max(1, _spacing.X));
        return ToDesktopMoves(items, f.Body.X + (int)(6 * s), f.Body.Y + (int)(36 * s), cols, WorkAreaFor(f.Body));
    }

    // ---- membership -----------------------------------------------------------------------

    public void Adopt(IReadOnlyList<string> names, FenceWindow fence, int index) => AdoptCore(names, fence, index);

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
            foreach (var m in Document.Fences)
            {
                int i = m.Items.FindIndex(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (i < 0) continue;
                m.Items.RemoveAt(i);
                if (m == target && i < modelIndex) modelIndex--;
            }
        }
        target.Items.InsertRange(Math.Clamp(modelIndex, 0, target.Items.Count), names);
        MembershipChanged();

        var toPark = names.Where(n => _index.ContainsKey(n) && !_parkedAt.ContainsKey(n)).Select(n => (_index[n], fence)).ToList();
        _ = ParkAsync(toPark);
    }

    public void ReleaseToDesktop(IReadOnlyList<string> names, POINT? screenAt, FenceWindow from)
    {
        foreach (var m in Document.Fences) m.Items.RemoveAll(n => names.Contains(n, StringComparer.OrdinalIgnoreCase));
        MembershipChanged();

        // Drop point, or just beside the fence (never underneath it, where it would be hidden).
        var wa = WorkAreaFor(from.Body);
        POINT origin = screenAt is { } at
            ? new POINT(at.X - _spacing.X / 2, at.Y - _spacing.Y / 3)
            : from.Body.Right + _spacing.X < wa.Right
                ? new POINT(from.Body.Right + 12, from.Body.Y)
                : new POINT(from.Body.X - _spacing.X - 12, from.Body.Y);
        var items = names.Where(_index.ContainsKey).Select(n => _index[n]).ToList();
        foreach (var it in items) _parkedAt.Remove(it.ParsingName);
        _ = PositionLoggedAsync(ToDesktopMoves(items, origin.X, origin.Y, 1, wa), "release");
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
        f.Model.Items.Sort((a, b) => string.Compare(_index.GetValueOrDefault(a)?.DisplayName ?? a, _index.GetValueOrDefault(b)?.DisplayName ?? b, StringComparison.CurrentCultureIgnoreCase));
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
        if (ShellOps.Rename(item.Pidl, newName, hwnd) is null) Log.Info($"Rename of '{item.DisplayName}' was rejected by the shell.");
        // The resulting SHCNE_RENAMEITEM keeps fence membership in sync.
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
        var items = ItemsOf(f.Model);
        var moves = LayoutInFence(f, items);
        foreach (var it in items) _parkedAt.Remove(it.ParsingName);
        _ = PositionLoggedAsync(moves, "remove fence");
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

    public bool IsCursorOverBareDesktop()
    {
        Native.GetCursorPos(out var pt);
        return DesktopWindows.IsDesktopSurface(Native.WindowFromPoint(pt), Desktop);
    }

    // ---- icons & rendering -----------------------------------------------------------------

    public ID2D1Bitmap? Icon(DesktopItem item, int size)
    {
        var bmp = Renderer.Icon(item.ParsingName, size);
        if (bmp is not null || !_iconPending.Add((item.ParsingName, size))) return bmp;
        string key = item.ParsingName;
        _icons.Request(item.Pidl, size, px =>
        {
            if (px is not null) Renderer.AddIcon(key, size, px);
            InvalidateAll();
        });
        return null;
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
        var before = _index.Keys.ToList();
        uint eff = _extDrop.Drop(data, keys, pt, allowed);
        // Do NOT gate on the returned effect: for an optimized move (same drive, the usual case when
        // dragging from an Explorer folder) the shell performs the move itself, asynchronously, and
        // reports DROPEFFECT_NONE so the source won't delete anything. Watching for arrivals is
        // always safe: only items that actually appear on the desktop, at most as many as were
        // dropped, within the time window, are adopted.
        var expected = _extDrop.ExpectedDesktopNames(names).ToList();
        _arrivals.Add((new ArrivalMatcher(before, expected, names.Count > 0 ? names.Count : null,
            Environment.TickCount64), fence, index));
        RequestRefresh();
        return eff;
    }

    // ---- shutdown ----------------------------------------------------------------------------

    /// <summary>Restores a normal desktop: icons laid out where their fences were, original folder flags back.</summary>
    public void Shutdown()
    {
        if (_shutdown) return;
        _shutdown = true;
        if (_winEventHook != 0) { Native.UnhookWinEvent(_winEventHook); _winEventHook = 0; }
        SaveNow();

        var moves = new List<(Pidl, POINT)>();
        if (Desktop.IsValid && !BenchMode) foreach (var f in _fences) moves.AddRange(LayoutInFence(f, ItemsOf(f.Model)));

        // Destroy our child windows *before* blocking on Explorer, so Explorer can never be
        // waiting on a window owned by this (blocked) thread.
        foreach (var f in _fences) f.Dispose();
        _fences.Clear();

        RestoreDesktop(moves);
        SaveNow();
    }

    /// <summary>
    /// Blocking restore through the bridge thread. Each step is independent: a failed icon move
    /// never skips the flag restore, and the saved original flags are only forgotten once the
    /// restore has been verified, so a failure is retried on the next start/exit.
    /// </summary>
    private void RestoreDesktop(List<(Pidl, POINT)> moves)
    {
        // A benchmark may run next to a live instance; restoring flags would un-hide that instance's icons.
        if (BenchMode) return;
        try
        {
            if (moves.Count > 0 && !_bridge.PositionAsync(moves).Wait(TimeSpan.FromSeconds(5)))
                Log.Error("Restoring icon positions timed out.");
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

    /// <summary>
    /// Last-chance restore from an unhandled exception on an arbitrary thread: touches no windows,
    /// only asks Explorer (via the bridge thread) to bring icons back and restore its flags.
    /// </summary>
    public void EmergencyRestore()
    {
        if (_shutdown) return;
        _shutdown = true; // also stops any in-flight park from re-hiding icons
        try
        {
            var moves = new List<(Pidl, POINT)>();
            if (Desktop.IsValid && !BenchMode) foreach (var f in _fences.ToArray()) moves.AddRange(LayoutInFence(f, ItemsOf(f.Model)));
            RestoreDesktop(moves);
            SaveNow();
        }
        catch (Exception ex) { Log.Error("Emergency restore failed", ex); }
    }

    public void Dispose()
    {
        Shutdown();
        Watcher?.Dispose();
        _icons.Dispose();
        _bridge.Dispose();
        Renderer.Dispose();
    }
}
