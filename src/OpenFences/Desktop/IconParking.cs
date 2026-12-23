using System.Diagnostics;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Interop;
using OpenFences.Shell;

namespace OpenFences.Desktop;

/// <summary>Where icons laid out "like the fence" go: first slot, columns, work area (screen coordinates).</summary>
internal readonly record struct FenceSlots(int X, int Y, int Cols, RectI Work);

/// <summary>
/// Hides fenced icons that can't be moved into storage (Public Desktop, This PC, files in use) by placing
/// them off-screen, and lays icons out again that leave a fence. Everything that moves an icon in Explorer
/// or changes its settings is here; a sandbox does none of it, because the desktop belongs to another instance.
/// UI thread, except <see cref="RestoreDesktop"/>.
/// </summary>
/// <param name="refresh">Asks for a new list of desktop icons in so many milliseconds.</param>
internal sealed class IconParking(Workspace space, DesktopBridge bridge, Action<int> refresh)
{
    private const uint LayoutFlags = DesktopBridge.FWF_AUTOARRANGE | DesktopBridge.FWF_SNAPTOGRID;

    /// <summary>Items that just left storage, to be positioned once Explorer shows them.</summary>
    private sealed record Placement(List<string> Names, FenceSlots Slots, long Deadline);

    private readonly Dictionary<string, POINT> _parkedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Placement> _placements = [];
    private readonly long _startedAt = Environment.TickCount64;
    private bool _parking, _parkAgain, _auditing, _restoringFlags, _warnedFlags;

    private bool Active => !AppPaths.Sandbox && !space.Ended && space.Explorer.IsValid;

    /// <summary>It has moved, or is another file now.</summary>
    public void Forget(string path) => _parkedAt.Remove(path);

    /// <summary>Explorer has laid out its icons again.</summary>
    public void ForgetAll() => _parkedAt.Clear();

    public void Renamed(string from, string to)
    {
        if (_parkedAt.Remove(from, out var at) && space.Storage?.IsStored(to) != true) _parkedAt[to] = at;
    }

    private static bool Same(POINT a, POINT b) => Math.Abs(a.X - b.X) <= 2 && Math.Abs(a.Y - b.Y) <= 2;

    /// <summary>
    /// Where fenced icons are parked (list-view coordinates). Measured on Windows 11: with
    /// auto-arrange and align-to-grid off, Explorer keeps any off-screen position indefinitely; with
    /// align-to-grid on it snaps the icon to the nearest free cell (the bottom-right corner). So the
    /// park point is only safe while those flags stay off, and <see cref="AuditAsync"/> enforces that.
    /// </summary>
    private POINT ParkPoint()
    {
        Native.GetClientRect(space.Explorer.ListView, out var rc);
        return new POINT(rc.Right + 4000, rc.Bottom + 4000);
    }

    /// <summary>
    /// Parks fenced items that could not be stored and that Explorer shows somewhere else (new item,
    /// Explorer restart, display change). With nothing to park, the user's own settings come back.
    /// </summary>
    public async Task ParkUnstoredAsync()
    {
        if (!Active) return;
        var stray = space.Unstored().Where(i => !_parkedAt.TryGetValue(i.ParsingName, out var at) || !Same(at, i.Position)).ToList();
        if (stray.Count > 0) await ParkAsync(stray);
        else await RestoreFlagsIfUnneededAsync();
    }

    private async Task ParkAsync(IReadOnlyList<DesktopItem> items)
    {
        if (_parking) { _parkAgain = true; return; }
        _parking = true;
        try
        {
            for (int attempt = 1; attempt <= 3 && items.Count > 0; attempt++)
            {
                try { await FreeLayoutAsync(); }
                catch (Exception ex) { Log.Error("Could not switch off auto-arrange/align; not parking", ex); return; }

                // Membership may have changed while we awaited (fence removed, icon dragged out):
                // only park what is still fenced, or a released icon could end up hidden.
                items = items.Where(x => space.Document.IsFenced(x.ParsingName)).ToList();
                if (items.Count == 0 || !Active) return;

                var park = ParkPoint();
                POINT?[] actual;
                try { actual = await bridge.PositionAsync(items.Select(x => (x.Pidl, park)).ToList()); }
                catch (Exception ex) { Log.Error("Parking failed", ex); return; }

                var rejected = new List<DesktopItem>();
                for (int i = 0; i < items.Count; i++)
                {
                    if (actual[i] is not { } got) continue; // item vanished meanwhile
                    if (Same(got, park)) _parkedAt[items[i].ParsingName] = got;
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
            if (_parkAgain) { _parkAgain = false; _ = AuditAsync(); }
        }
    }

    /// <summary>
    /// Call every few seconds: verifies that Explorer still has every fenced icon at the park point and that
    /// auto-arrange/align are still off. The desktop list view raises no event when icons move (measured),
    /// and other programs or the user can switch alignment back on, which pulls parked icons into view.
    /// Cost: one cross-process call per parked icon plus one for the flags; none when all items are stored.
    /// </summary>
    public async Task AuditAsync()
    {
        if (_auditing || _parking || space.Ended || !space.Explorer.IsValid) return;
        var fenced = space.Unstored();
        if (fenced.Count > 0 && space.StoreFenced()) fenced = space.Unstored(); // files no longer in use
        if (!Active) return;
        _auditing = true;
        try
        {
            if (fenced.Count == 0) { await RestoreFlagsIfUnneededAsync(); return; }
            var (flags, positions) = await bridge.AuditAsync(fenced.Select(x => x.Pidl).ToList());
            bool arranged = (flags & LayoutFlags) != 0;
            if (arranged && !_warnedFlags)
            {
                _warnedFlags = true; // log once per session; still re-asserted every time
                Log.Info("Explorer's auto-arrange/align-to-grid was switched on while fences are active; switching it off again (restored on exit).");
            }
            var park = ParkPoint();
            var escaped = fenced.Where((_, i) => positions[i] is { } p && !Same(p, park)).ToList();
            foreach (var item in escaped) Forget(item.ParsingName);
            if (escaped.Count > 0)
            {
                Log.Info($"Audit: {escaped.Count} fenced icon(s) were visible on the desktop; hiding them again.");
                await ParkAsync(escaped);
            }
            else if (arranged) await FreeLayoutAsync();
        }
        catch (Exception ex) { Log.Error("Audit failed", ex); }
        finally { _auditing = false; }
    }

    private async Task FreeLayoutAsync()
    {
        uint old = await bridge.SetFolderFlagsAsync(LayoutFlags, 0);
        if (space.Document.OriginalFolderFlags is null && (old & LayoutFlags) != 0)
        {
            space.Document.OriginalFolderFlags = old & LayoutFlags;
            space.Save(); // the only record of the user's setting: persist before anything can crash
        }
    }

    /// <summary>
    /// Auto-arrange / align-to-grid only have to be off while something is parked. Once every fenced
    /// item is in storage, the user's own setting comes back.
    /// </summary>
    private async Task RestoreFlagsIfUnneededAsync()
    {
        if (space.Document.OriginalFolderFlags is not uint flags || _parking || _restoringFlags) return;
        if (Environment.TickCount64 - _startedAt < 15_000) return; // the first desktop snapshots after sign-in can be incomplete
        if (space.Unstored().Count > 0) return;
        _restoringFlags = true;
        try
        {
            await bridge.SetFolderFlagsAsync(LayoutFlags, flags);
            if (space.Unstored().Count == 0 && !_parking)
            {
                space.Document.OriginalFolderFlags = null;
                space.Save();
                Log.Info("Nothing is parked any more: restored the desktop's auto-arrange/align-to-grid setting.");
            }
        }
        catch (Exception ex) { Log.Error("Restoring auto-arrange/align-to-grid failed", ex); }
        finally { _restoringFlags = false; }
    }

    // ---- laying out icons on the desktop ---------------------------------------------------------

    /// <summary>These are on their way back to the desktop: lays them out as soon as Explorer lists them.</summary>
    public void PlaceWhenListed(List<string> names, FenceSlots slots)
    {
        if (names.Count == 0 || !Active) return;
        _placements.Add(new Placement(names, slots, Environment.TickCount64 + 5000));
        PlaceListed();
    }

    public void PlaceListed()
    {
        if (_placements.Count == 0) return;
        if (!Active) { _placements.Clear(); return; }
        long now = Environment.TickCount64;
        foreach (var p in _placements.ToList())
        {
            p.Names.RemoveAll(space.Document.IsFenced); // back in a fence already
            var present = p.Names.Where(space.OnDesktop.ContainsKey).Select(n => space.OnDesktop[n]).ToList();
            if (present.Count < p.Names.Count && now < p.Deadline) continue;
            _placements.Remove(p);
            if (present.Count > 0) _ = PositionAsync(ToMoves(present, p.Slots), "return to desktop");
        }
        if (_placements.Count > 0) refresh(150);
    }

    /// <summary>
    /// Safety net: an icon in no fence that sits outside the visible desktop (crash while parked,
    /// corrupt layout, an interrupted release) is brought back on-screen.
    /// </summary>
    public void RecoverOrphans()
    {
        if (!Active) return;
        var orphans = space.OnDesktop.Values.Where(i => !IsOnScreen(i) && !space.Document.IsFenced(i.ParsingName)).ToList();
        if (orphans.Count == 0) return;
        Log.Info($"Recovering {orphans.Count} off-screen desktop icon(s).");
        var wa = Monitors.Primary.WorkArea;
        _ = PositionAsync(ToMoves(orphans, new FenceSlots(wa.Right - space.Spacing.X * 2, wa.Y + 8, 1, wa)), "recover");
    }

    private bool IsOnScreen(DesktopItem i)
    {
        Native.GetClientRect(space.Explorer.ListView, out var rc);
        return i.Position.X < rc.Right && i.Position.Y < rc.Bottom && i.Position.X >= -space.Spacing.X && i.Position.Y >= -space.Spacing.Y;
    }

    private async Task PositionAsync(List<(Pidl, POINT)> moves, string what)
    {
        try { await bridge.PositionAsync(moves); }
        catch (Exception ex) { Log.Error($"Moving icons ({what}) failed", ex); }
    }

    /// <summary>
    /// Screen slots → desktop list-view coordinates, always inside the work area and never on top of
    /// an icon that is already visible on the desktop.
    /// </summary>
    private List<(Pidl, POINT)> ToMoves(IReadOnlyList<DesktopItem> items, FenceSlots at)
    {
        var origin = new POINT(0, 0);
        Native.ClientToScreen(space.Explorer.ListView, ref origin);
        var moving = new HashSet<string>(items.Select(i => i.ParsingName), StringComparer.OrdinalIgnoreCase);
        var (spX, spY) = (space.Spacing.X, space.Spacing.Y);
        // Parked and fenced icons don't occupy anything.
        var occupied = space.OnDesktop.Values
            .Where(i => !moving.Contains(i.ParsingName) && !space.Document.IsFenced(i.ParsingName) && IsOnScreen(i))
            .Select(i => (X: i.Position.X + origin.X, Y: i.Position.Y + origin.Y)).ToList();
        bool IsFree(int x, int y) => !occupied.Exists(o => Math.Abs(o.X - x) < spX / 2 && Math.Abs(o.Y - y) < spY / 2);

        return IconSlots.Layout(at.X, at.Y, items.Count, at.Cols, spX, spY, at.Work, IsFree).Select((slot, i) =>
        {
            var p = new POINT(slot.X, slot.Y);
            Native.ScreenToClient(space.Explorer.ListView, ref p);
            return (items[i].Pidl, p);
        }).ToList();
    }

    /// <summary>
    /// The end, on any thread: lays icons out where their fence was and gives the user's folder flags back.
    /// Blocks on the bridge thread. The steps are independent: a failed icon move never skips the flag
    /// restore, and the saved flags are only forgotten once the restore has been verified, so a failure is
    /// retried on the next start/exit.
    /// </summary>
    public void RestoreDesktop(IReadOnlyList<(string[] Items, FenceSlots Slots)> fences)
    {
        // Not in a sandbox: restoring flags would un-hide the icons of a live instance next to it.
        if (AppPaths.Sandbox) return;
        try { if (space.Explorer.IsValid && fences.Count > 0) LayOut(fences); }
        catch (Exception ex) { Log.Error("Restoring icon positions failed", ex); }
        try
        {
            if (space.Document.OriginalFolderFlags is not uint flags) return;
            if (bridge.SetFolderFlagsAsync(LayoutFlags, flags).Wait(TimeSpan.FromSeconds(5))) space.Document.OriginalFolderFlags = null;
            else Log.Error("Restoring auto-arrange/snap timed out; will retry next time.");
        }
        catch (Exception ex) { Log.Error("Restoring auto-arrange/snap failed; will retry next time", ex); }
    }

    private void LayOut(IReadOnlyList<(string[] Items, FenceSlots Slots)> fences)
    {
        // Items that just came back from storage appear in Explorer's view asynchronously: wait (briefly)
        // until it lists them.
        var wanted = fences.SelectMany(f => f.Items)
            .Where(n => space.OnDesktop.ContainsKey(n) || (space.Storage?.IsStored(n) != true && DesktopStorage.Exists(n))).ToList();
        if (wanted.Count == 0) return;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var t = bridge.SnapshotAsync();
            if (!t.Wait(TimeSpan.FromSeconds(2))) break;
            space.TakeDesktop(t.Result);
            if (wanted.TrueForAll(space.OnDesktop.ContainsKey) || sw.ElapsedMilliseconds > 3000) break;
            Thread.Sleep(60);
        }
        var moves = fences.SelectMany(f => ToMoves(f.Items.Where(space.OnDesktop.ContainsKey).Select(n => space.OnDesktop[n]).ToList(), f.Slots)).ToList();
        if (moves.Count > 0 && !bridge.PositionAsync(moves).Wait(TimeSpan.FromSeconds(5))) Log.Error("Restoring icon positions timed out.");
    }
}
