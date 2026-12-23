using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Rendering;

namespace OpenFences.Shell;

/// <summary>
/// The icons of everything the fences show, and what is known about the files behind them. An icon is
/// extracted when it is first painted. One that is out of date stays up until its successor is there.
/// UI thread.
/// </summary>
/// <param name="load">Extracts an icon in the background and answers on the UI thread; null = there is none.</param>
/// <param name="changed">Another icon for this path: paint the fences that show it.</param>
internal sealed class ItemIcons(Action<Pidl, int, Action<Picture?>> load, Action<string> changed)
{
    private sealed class Icon
    {
        public Picture? Pixels;
        /// <summary>To be extracted (again) when it is painted next.</summary>
        public bool Wanted = true;
        /// <summary>The pixels are what the file looks like, as far as anyone knows.</summary>
        public bool Current;
        /// <summary>The extraction whose answer counts.</summary>
        public object? Request;
    }

    private readonly Dictionary<string, Dictionary<int, Icon>> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ItemFacts> _facts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Where shortcuts lead that have no <see cref="_facts"/>, such as those on the desktop.</summary>
    private readonly Dictionary<string, (long Written, ShortcutTarget? Target)> _targets = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Items that changed since the start: what was read ahead about them doesn't count. Null = that is over.</summary>
    private HashSet<string>? _changedSinceStart = new(StringComparer.OrdinalIgnoreCase);
    private bool _checking, _checkAgain, _ended;

    /// <summary>Icons asked for, not here yet, and taken over from the last session: for the start-up log. Without portals.</summary>
    public int Requested { get; private set; }
    public int Outstanding { get; private set; }
    public int FromLastSession { get; private set; }

    // ---- painting ---------------------------------------------------------------------------

    /// <summary>What to paint now; null while there is nothing yet.</summary>
    /// <param name="portal">Its icons have their own loader, so a slow folder can't hold up other fences, and a limit.</param>
    public Picture? Get(DesktopItem item, int size, FolderPortal? portal = null)
    {
        string path = item.ParsingName;
        portal?.IconUse.Touch((path, size));
        var icon = Entry(path, size);
        if (icon.Wanted) Request(item.Pidl, path, size, icon, portal);
        return icon.Pixels;
    }

    private Icon Entry(string path, int size)
    {
        if (!_icons.TryGetValue(path, out var sizes)) _icons[path] = sizes = [];
        if (!sizes.TryGetValue(size, out var icon)) sizes[size] = icon = new Icon();
        return icon;
    }

    private void Request(Pidl pidl, string path, int size, Icon icon, FolderPortal? portal)
    {
        var request = icon.Request = new object();
        icon.Wanted = false;
        if (portal is null) { Requested++; Outstanding++; }
        (portal is null ? load : portal.Icons.Request)(pidl, size, px =>
        {
            if (portal is null) Outstanding--;
            if (_ended) return;
            if (icon.Request == request && px is not null)
            {
                icon.Pixels = px;
                icon.Current = !icon.Wanted; // or it changed once more meanwhile
                foreach (var old in portal?.IconUse.TakeOldest() ?? []) Remove(old.Path, old.Size); // extracted again when it is scrolled back into view
            }
            changed(path);
        });
    }

    // ---- changes ----------------------------------------------------------------------------

    /// <summary>It isn't shown any more, or is another file now.</summary>
    public void Forget(string path)
    {
        _changedSinceStart?.Add(path);
        _facts.Remove(path);
        _targets.Remove(path);
        if (_icons.Remove(path, out var sizes)) foreach (var icon in sizes.Values) icon.Request = null;
    }

    public void Remove(string path, int size)
    {
        if (_icons.TryGetValue(path, out var sizes) && sizes.Remove(size, out var icon)) icon.Request = null;
    }

    /// <summary>The file has changed.</summary>
    public void Renew(string path)
    {
        _changedSinceStart?.Add(path);
        _facts.Remove(path);
        _targets.Remove(path);
        if (!_icons.TryGetValue(path, out var sizes)) return;
        foreach (var icon in sizes.Values) (icon.Wanted, icon.Current) = (true, false);
        changed(path);
    }

    /// <summary>Every icon may look different now: file associations changed, or the user asked for it.</summary>
    public void RenewAll()
    {
        foreach (var path in _icons.Keys.ToList()) Renew(path);
        _facts.Clear();
    }

    /// <param name="keep">It only changed its name or place, so its icon can stay up.</param>
    public void Renamed(string from, string to, bool keep)
    {
        var facts = _facts.GetValueOrDefault(from);
        if (!keep || !_icons.Remove(from, out var sizes)) { Forget(from); return; }
        Forget(to);
        _icons[to] = sizes;
        foreach (var icon in sizes.Values) icon.Wanted = true;
        if (facts.Path is not null) _facts[to] = facts with { Path = to };
        Forget(from);
    }

    // ---- files -------------------------------------------------------------------------------

    /// <summary>Where a shortcut leads. Reads the file only if it was written since the last time.</summary>
    public (ShortcutTarget? Target, bool Locked) ReadTarget(string path, DateTime written)
    {
        if (_facts.TryGetValue(path, out var known) && known.WriteTicks == written.Ticks) return (known.Target, false);
        if (_targets.TryGetValue(path, out var read) && read.Written == written.Ticks) return (read.Target, false);
        var target = ShellOps.ReadShortcutTarget(path, out bool locked);
        if (target is not null) _targets[path] = (written.Ticks, target); // it may only have failed this once
        return (target, locked);
    }

    /// <summary>
    /// Finds items whose icon may look different: the file itself changed or, for shortcuts, the target
    /// executable or custom icon file (an app updated in place doesn't rewrite its .lnk). The files are looked
    /// at on a worker thread: a shortcut's target can be on a server that isn't there.
    /// </summary>
    /// <param name="files">Asked again for a second round, if something came up during the first.</param>
    public async Task CheckFilesAsync(Func<List<string>> files)
    {
        if (_checking) { _checkAgain = true; return; }
        _checking = true;
        try
        {
            do
            {
                _checkAgain = false;
                var known = files().ConvertAll(p => _facts.TryGetValue(p, out var f) ? f : new ItemFacts(p, 0, null, false, 0));
                var facts = await Task.Run(() => known.ConvertAll(k => ItemFacts.Read(k.Path, k)));
                if (_ended) return;
                foreach (var f in facts)
                {
                    if (f.Stamp == 0 || f.Locked) continue;
                    if (_facts.TryGetValue(f.Path, out var before) && before.Stamp != f.Stamp) Renew(f.Path);
                    _facts[f.Path] = f;
                }
            } while (_checkAgain);
        }
        catch (Exception ex) { Log.Error("Checking for changed icons failed", ex); }
        finally { _checking = false; }
    }

    /// <summary>
    /// Takes over what was read about an item in the background during start-up, with last session's icons:
    /// they are shown right away and still extracted afresh.
    /// </summary>
    public void TakePrefetched(ItemFacts facts, List<(int Size, Picture Px)> icons)
    {
        if (_changedSinceStart is not { } outdated || facts.Locked || outdated.Contains(facts.Path)) return;
        _facts.TryAdd(facts.Path, facts);
        foreach (var (size, px) in icons)
        {
            var icon = Entry(facts.Path, size);
            if (icon.Pixels is not null) continue;
            icon.Pixels = px;
            icon.Current = true;
            FromLastSession++;
            changed(facts.Path);
        }
    }

    public void PrefetchIsOver() => _changedSinceStart = null;

    /// <summary>The icons of these items, for the next start. Null stamp = the file has to be asked.</summary>
    public List<CachedIcon> ForCache(Func<string, bool> wanted)
    {
        var list = new List<CachedIcon>();
        foreach (var (path, sizes) in _icons)
        {
            if (!wanted(path)) continue;
            long? stamp = _facts.TryGetValue(path, out var f) ? f.Stamp : null;
            foreach (var (size, icon) in sizes)
                if (icon is { Current: true, Pixels: { } px }) list.Add(new CachedIcon(path, size, px, stamp));
        }
        return list;
    }

    /// <summary>Late answers are ignored from now on.</summary>
    public void End() => _ended = true;
}
