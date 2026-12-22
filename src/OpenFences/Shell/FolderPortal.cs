using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;

namespace OpenFences.Shell;

internal enum PortalState { Loading, Ready, Unavailable, NotAllowed }

/// <summary>
/// Live contents of one folder for a portal fence. Only ever reads the folder: items belong to it,
/// never to OpenFences, so nothing here knows about storage or the layout.
///
/// Listing, resolving and watching run on this portal's own STA thread, because every one of those
/// calls can hang for half a minute on an unreachable server. Icons have their own loader for the
/// same reason. Results are posted to the UI thread; once disposed, late results are dropped.
/// All public members are for the UI thread.
///
/// The folder still belongs to the user: this process never keeps a handle inside it, so it can be
/// renamed, moved or ejected in Explorer while the portal is open (see <see cref="ChangeWatcher"/>).
/// </summary>
internal sealed class FolderPortal : IDisposable
{
    public const int MaxItems = 2_000;
    /// <summary>Guard for absurd folders: beyond this, entries aren't even considered for sorting.</summary>
    private const int MaxListed = 50_000;
    private const int NameDelayMs = 200, QuietMs = 1_000, RetryMs = 15_000;

    private sealed record Entry(DesktopItem Item, ItemSortKey Key, long Length);

    private readonly SynchronizationContext _ui;
    private readonly Func<string, bool> _isForbidden;
    private readonly Action<IReadOnlyList<string>> _changed;
    private readonly int _retryMs;
    private readonly IReadOnlyList<string> _storageFolders;
    private List<Entry> _entries = [];
    private IconLoader? _icons;
    private volatile bool _disposed;
    private volatile SortMode _sort;

    public string Folder { get; }
    public PortalState State { get; private set; }
    /// <summary>Sorted, folders first; at most <see cref="MaxItems"/>.</summary>
    public IReadOnlyList<DesktopItem> Items { get; private set; } = [];
    /// <summary>Visible entries in the folder, including those beyond <see cref="MaxItems"/>.</summary>
    public int TotalCount { get; private set; }
    public Pidl? FolderPidl { get; private set; }
    public IconLoader Icons => _icons ??= new IconLoader(_ui, threads: 2);
    /// <summary>Changed files whose old icon is still shown until the next draw asks for a fresh one.</summary>
    public HashSet<string> StaleIcons { get; } = new(StringComparer.OrdinalIgnoreCase);
    public RecentIcons IconUse { get; } = new();

    /// <summary>
    /// The shell can be asked about this folder on the UI thread. False for a server that hasn't answered
    /// for a while: every such call would hang until Windows gives up.
    /// </summary>
    public bool IsReachable => State == PortalState.Ready && (!_remote || Environment.TickCount64 - Volatile.Read(ref _reachedAt) < _retryMs + 5_000);

    /// <param name="isForbidden">Called on the worker thread (it may touch the disk).</param>
    /// <param name="changed">Called on the UI thread with the paths that disappeared since the last call.</param>
    /// <param name="storageFolders">Not listed if they are in this folder: they are only reached through their fences.</param>
    public FolderPortal(string folder, SortMode sort, SynchronizationContext ui, Func<string, bool> isForbidden,
        Action<IReadOnlyList<string>> changed, IReadOnlyList<string>? storageFolders = null, int retryMs = RetryMs)
    {
        Folder = Path.TrimEndingDirectorySeparator(folder);
        _sort = sort;
        _ui = ui;
        _isForbidden = isForbidden;
        _changed = changed;
        _retryMs = retryMs;
        _storageFolders = storageFolders ?? [];
        var t = new Thread(Run) { IsBackground = true, Name = "OpenFences.Portal" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    // ---- UI thread --------------------------------------------------------------------------

    /// <summary>True for a path directly in this folder.</summary>
    public bool Contains(string path)
    {
        try { return Path.IsPathRooted(path) && Folder.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)), StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }

    public void SetSort(SortMode mode)
    {
        _sort = mode;
        Show(Sorted(_entries, mode));
        _changed([]);
        if (TotalCount > Items.Count) RequestList(0); // the first 2000 are now other ones
    }

    /// <summary>
    /// Looks again soon, and once more a little later: after our own shell command or a drop, for
    /// folders whose change notifications are late or missing (some network drives).
    /// </summary>
    public void Poke()
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            _compareAll = true;
            _listDue = Math.Min(_listDue, now + NameDelayMs);
            _secondLookDue = now + 2_000;
        }
        _wake.Set();
    }

    /// <summary>Explorer restarted: ask it for notifications again.</summary>
    public void Reconnect() => StartOver(0);

    public void Dispose()
    {
        _disposed = true;
        _icons?.Dispose();
        _wake.Set(); // the thread ends as soon as its current call returns
    }

    private void Show(List<Entry> sorted)
    {
        _entries = sorted;
        Items = sorted.Select(e => e.Item).ToList();
    }

    private void Apply(PortalState state, List<Entry> entries, SortMode sortedBy, int total, Pidl? folder, List<string> stale)
    {
        if (_disposed) return;
        var gone = Items.Select(i => i.ParsingName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        gone.ExceptWith(entries.Select(e => e.Item.ParsingName));
        State = state;
        TotalCount = total;
        FolderPidl = folder ?? FolderPidl;
        StaleIcons.UnionWith(stale);
        StaleIcons.ExceptWith(gone);
        Show(sortedBy == _sort ? entries : Sorted(entries, _sort)); // the user may have re-sorted meanwhile
        _changed(gone.ToList());
    }

    private static List<Entry> Sorted(IEnumerable<Entry> entries, SortMode mode) =>
        ItemSorter.Sort(entries, e => e.Key, mode, foldersFirst: true);

    // ---- worker thread ------------------------------------------------------------------------

    private const uint WM_CHANGED = Native.WM_APP + 1;
    private const int WatchedEvents = ChangeWatcher.SHCNE_RENAMEITEM | ChangeWatcher.SHCNE_RENAMEFOLDER | ChangeWatcher.SHCNE_CREATE
        | ChangeWatcher.SHCNE_MKDIR | ChangeWatcher.SHCNE_DELETE | ChangeWatcher.SHCNE_RMDIR | ChangeWatcher.SHCNE_ATTRIBUTES
        | ChangeWatcher.SHCNE_UPDATEDIR | ChangeWatcher.SHCNE_UPDATEITEM;

    private readonly AutoResetEvent _wake = new(false);
    private readonly object _lock = new();
    // Guarded by _lock: what to do next, and when (Environment.TickCount64).
    private long _listDue, _checkDue = long.MaxValue, _secondLookDue = long.MaxValue, _writtenDue = long.MaxValue, _notBefore;
    private readonly Dictionary<string, long> _written = new(StringComparer.OrdinalIgnoreCase); // path → last write seen
    private bool _rewatch = true, _compareAll;
    private long _reachedAt;
    private volatile bool _remote;

    // Worker thread only.
    private Dictionary<string, Entry> _known = new(StringComparer.OrdinalIgnoreCase);
    private NotifyWindow? _window;
    private ChangeWatcher? _watcher;
    private HashSet<string> _storageNames = [];
    private DateTime _listedAt;
    private PortalState _reported = PortalState.Loading;
    private bool _capLogged;

    private void Run()
    {
        try
        {
            _window = new NotifyWindow(this);
            int wait = 0;
            var quiet = new List<string>(); // files whose writer has finished, for the next listing
            while (true)
            {
                Native.WaitAndPump(_wake, wait);
                wait = 0;
                bool list = false, check = false, rewatch = false, compareAll = false;
                lock (_lock)
                {
                    if (_disposed) return;
                    long now = Environment.TickCount64;
                    if (_writtenDue <= now)
                    {
                        // Only files that have been quiet long enough; one that is written all the time doesn't hold up the others.
                        var finished = _written.Where(w => w.Value + QuietMs <= now).Select(w => w.Key).ToList();
                        foreach (var p in finished) _written.Remove(p);
                        _writtenDue = _written.Count > 0 ? now + QuietMs : long.MaxValue;
                        if (finished.Count > 0) _listDue = Math.Min(_listDue, now);
                        quiet.AddRange(finished);
                    }
                    if (_secondLookDue <= now)
                    {
                        _secondLookDue = long.MaxValue;
                        _listDue = Math.Min(_listDue, now);
                        _compareAll = true;
                    }
                    if (_listDue <= now && _notBefore <= now)
                    {
                        list = true;
                        _listDue = _checkDue = long.MaxValue;
                        (rewatch, compareAll) = (_rewatch, _compareAll);
                        _rewatch = _compareAll = false;
                    }
                    else if (_checkDue <= now)
                    {
                        check = true;
                        _checkDue = long.MaxValue;
                    }
                    else
                    {
                        long due = Math.Min(Math.Max(_listDue, _notBefore), Math.Min(_checkDue, Math.Min(_writtenDue, _secondLookDue)));
                        wait = due == long.MaxValue ? Timeout.Infinite : (int)Math.Clamp(due - now, 1, int.MaxValue);
                    }
                }
                if (check) CheckFolder();
                if (!list) continue;

                long started = Environment.TickCount64;
                Refresh(rewatch, compareAll, quiet);
                quiet.Clear();
                // A folder that takes long to list (slow server, thousands of files) isn't listed back to back.
                long ended = Environment.TickCount64;
                lock (_lock) _notBefore = ended + (ended - started);
            }
        }
        catch (Exception ex) { Log.Error($"Folder portal {Folder} stopped", ex); }
        finally
        {
            StopWatching();
            _window?.Dispose();
        }
    }

    private void Refresh(bool rewatch, bool compareAll, List<string> quiet)
    {
        try
        {
            rewatch |= _watcher is null;
            if (rewatch)
            {
                StopWatching();
                if (!Directory.Exists(Folder)) throw new DirectoryNotFoundException(Folder);
                if (_isForbidden(Folder)) { Report(PortalState.NotAllowed, [], 0, null, []); return; }
                string real = RealPath.Resolve(Folder);
                _storageNames = _storageFolders.Select(RealPath.Resolve).Where(s => real.Equals(Path.GetDirectoryName(s), StringComparison.OrdinalIgnoreCase))
                    .Select(s => Path.GetFileName(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Watch();
            }

            var writtenAt = Directory.GetLastWriteTimeUtc(Folder); // before listing, so nothing slips in between
            var listed = List(out int total);
            if (_disposed) return;
            var next = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            var stale = new List<string>();
            using var folder = listed.All(e => _known.ContainsKey(e.Path)) ? null : FolderParser.Open(Folder);
            foreach (var (path, key, length) in listed)
            {
                if (_disposed) return;
                // An unchanged file keeps its resolved item. (The shell stores size and time in the item id,
                // so a changed one needs a new id to get a new thumbnail.)
                bool same = _known.TryGetValue(path, out var old) && old.Item.ParsingName == path
                    && old.Key.IsDirectory == key.IsDirectory && old.Key.ModifiedUtc == key.ModifiedUtc && old.Length == length;
                var item = same ? old!.Item : DesktopStorage.Resolve(path, folder) is { } r ? r with { Stored = false } : null;
                if (item is null) continue; // gone again
                if (compareAll && old is not null && !same) stale.Add(path);
                next[path] = new Entry(item, key with { Name = item.DisplayName }, length);
            }
            _known = next;
            stale.AddRange(quiet.Where(next.ContainsKey));
            var sort = _sort;
            _listedAt = writtenAt;
            Volatile.Write(ref _reachedAt, Environment.TickCount64);
            Report(PortalState.Ready, Sorted(next.Values, sort), total, sort, stale);
            if (_watcher is not null)
            {
                CheckLater();
                // Explorer starts watching some milliseconds after it says so (measured), and what the old
                // registration had not delivered yet is lost.
                if (rewatch) lock (_lock) _secondLookDue = Environment.TickCount64 + 2_000;
            }
            else lock (_lock)
            {
                // No notifications from here: list everything again now and then.
                _compareAll = true;
                RequestList(_retryMs);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            StopWatching();
            _known.Clear();
            if (_reported != PortalState.Unavailable) Log.Info($"Folder portal: {Folder} is unavailable ({ex.GetType().Name}); retrying every {_retryMs / 1000} s.");
            Report(PortalState.Unavailable, [], 0, null, []);
            lock (_lock)
            {
                _rewatch = true;
                _listDue = Environment.TickCount64 + _retryMs;
                _secondLookDue = _writtenDue = long.MaxValue;
                _written.Clear();
            }
        }
    }

    private void Report(PortalState state, List<Entry> entries, int total, SortMode? sortedBy, List<string> stale)
    {
        if (state != PortalState.Ready && _reported == state) return; // still unavailable: nothing to redraw
        var folder = state == PortalState.Ready && _reported != state ? Pidl.FromPath(Folder) : null;
        _reported = state;
        _ui.Post(_ => Apply(state, entries, sortedBy ?? _sort, total, folder, stale), null);
    }

    /// <summary>Entries Explorer would show (hidden and system ones skipped), at most <see cref="MaxItems"/>.</summary>
    private List<(string Path, ItemSortKey Key, long Length)> List(out int total)
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            IgnoreInaccessible = false, // "access denied" must not look like an empty folder
        };
        var found = new List<(string Path, ItemSortKey Key, long Length)>();
        foreach (var fi in new DirectoryInfo(Folder).EnumerateFileSystemInfos("*", options))
        {
            bool dir = (fi.Attributes & FileAttributes.Directory) != 0;
            if (dir && _storageNames.Contains(fi.Name)) continue;
            found.Add((fi.FullName, new ItemSortKey(fi.Name, dir, dir ? "" : fi.Extension, fi.LastWriteTimeUtc), fi is FileInfo f ? f.Length : 0));
            if (found.Count >= MaxListed || _disposed) break;
        }
        total = found.Count;
        if (total <= MaxItems) return found;
        if (!_capLogged)
        {
            _capLogged = true;
            Log.Info($"Folder portal: {Folder} has {total} items; showing the first {MaxItems}.");
        }
        return ItemSorter.Sort(found, e => e.Key, _sort, foldersFirst: true).Take(MaxItems).ToList();
    }

    // ---- change notifications -----------------------------------------------------------------

    /// <summary>
    /// Message-only, because a broadcast from another program must never wait for this thread while it
    /// hangs on a server.
    /// </summary>
    private sealed class NotifyWindow : Win32Window
    {
        private readonly FolderPortal _portal;

        public NotifyWindow(FolderPortal portal)
        {
            _portal = portal;
            Create(0, 0, 0, 0, 0, 0, Native.HWND_MESSAGE);
        }

        protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
        {
            handled = msg == WM_CHANGED;
            if (handled) _portal.OnShellChange(ChangeWatcher.Decode(w, l));
            return 0;
        }
    }

    private void Watch()
    {
        var drive = Path.GetPathRoot(Folder) is { Length: > 1 } root && root[1] == ':' ? new DriveInfo(root).DriveType : DriveType.Network;
        _remote = drive == DriveType.Network;
        if (drive is DriveType.Removable or DriveType.CDRom) return; // never in the way of "Safely remove"
        _watcher = new ChangeWatcher(_window!.Hwnd, WM_CHANGED, Folder, WatchedEvents);
        if (!_watcher.IsRegistered) _watcher = null;
    }

    private void StopWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private void CheckLater() { lock (_lock) _checkDue = Environment.TickCount64 + _retryMs; }

    /// <summary>
    /// Nobody tells when a folder above this one is renamed or a drive disappears, Explorer forgets its
    /// notifications when it restarts, and some servers send none. The time of the last change of the
    /// folder is a single cheap question, and shows all of that.
    /// </summary>
    private void CheckFolder()
    {
        DateTime writtenAt = default;
        try { writtenAt = Directory.GetLastWriteTimeUtc(Folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (writtenAt == _listedAt)
        {
            Volatile.Write(ref _reachedAt, Environment.TickCount64);
            CheckLater();
        }
        else StartOver(0);
    }

    private void StartOver(int delayMs)
    {
        lock (_lock)
        {
            _rewatch = _compareAll = true;
            RequestList(delayMs);
        }
    }

    private void RequestList(int delayMs)
    {
        lock (_lock)
        {
            _listDue = Math.Min(_listDue, Environment.TickCount64 + delayMs);
        }
        _wake.Set();
    }

    private void OnShellChange(ShellChange c)
    {
        bool renamed = c.Event is ChangeWatcher.SHCNE_RENAMEITEM or ChangeWatcher.SHCNE_RENAMEFOLDER;
        if ((renamed || c.Event == ChangeWatcher.SHCNE_RMDIR) && Folder.Equals(c.Name1, StringComparison.OrdinalIgnoreCase))
        {
            StartOver(NameDelayMs); // the folder itself: gone, or already a new one of that name
            return;
        }
        if (c.Event == ChangeWatcher.SHCNE_UPDATEDIR)
            lock (_lock) _compareAll = true; // too many changes at once to name them all
        // A rename may have replaced a file of the new name.
        else if ((renamed ? c.Name2 : c.Name1) is { } path) OnWritten(Path.Combine(Folder, Path.GetFileName(path)));
        if (c.Event != ChangeWatcher.SHCNE_UPDATEITEM) RequestList(NameDelayMs);
    }

    private void OnWritten(string path)
    {
        lock (_lock)
        {
            _written[path] = Environment.TickCount64; // every further write starts the quiet time again
            if (_writtenDue != long.MaxValue) return; // the worker already looks once a second
            _writtenDue = _written[path] + QuietMs;
        }
    }
}

/// <summary>
/// Remembers when each icon of a portal was drawn last. A few screens of icons stay in memory, for
/// scrolling back; the 2,000 of a big folder would take 150 MB.
/// </summary>
internal sealed class RecentIcons
{
    public const int Minimum = 100;
    private const int Screens = 4;

    private readonly Dictionary<(string Path, int Size), long> _drawn = new(Rendering.Renderer.IconKeyComparer.Instance);
    private long _frame;
    private int _onScreen, _counting;

    public void NextFrame()
    {
        _onScreen = _counting;
        _counting = 0;
        _frame++;
    }

    public void Touch((string Path, int Size) icon)
    {
        if (!_drawn.TryGetValue(icon, out long last) || last != _frame) _counting++;
        _drawn[icon] = _frame;
    }

    /// <summary>False once the icon has been given up: a late result isn't wanted any more.</summary>
    public bool Contains((string Path, int Size) icon) => _drawn.ContainsKey(icon);

    /// <summary>The icons to free now; empty most of the time.</summary>
    public List<(string Path, int Size)> TakeOldest()
    {
        int limit = Math.Max(Minimum, Screens * Math.Max(_onScreen, _counting));
        if (_drawn.Count <= limit) return [];
        // Some more than necessary, so this doesn't run for every single icon while scrolling.
        var oldest = _drawn.OrderBy(d => d.Value).Take(_drawn.Count - limit * 3 / 4).Select(d => d.Key).ToList();
        foreach (var icon in oldest) _drawn.Remove(icon);
        return oldest;
    }
}
