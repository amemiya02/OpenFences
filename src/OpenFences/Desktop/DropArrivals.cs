using OpenFences.Core;
using OpenFences.Model;
using OpenFences.Shell;

namespace OpenFences.Desktop;

/// <summary>
/// Files from outside: the shell copies, moves or links them into the storage folder exactly as it would
/// into any folder, and the fence takes what really <em>arrives</em> (see <see cref="ArrivalMatcher"/>).
/// Predicting the names is not enough: "Keep both" makes "x (2)", linking a special folder creates "This PC -
/// Shortcut.lnk", and virtual sources (zip viewers, browsers, mail) report no paths. UI thread.
/// </summary>
/// <param name="targetDir">Where the shell puts the files: storage, or the desktop when there is none.</param>
/// <param name="adopt">Puts items into a fence at an index of what it shows.</param>
internal sealed class DropArrivals(Workspace space, Func<string?> targetDir, Action<IReadOnlyList<string>, FenceModel, int> adopt)
{
    private readonly record struct Stamp(bool Exists, long Length, long Written)
    {
        public static Stamp Of(string path)
        {
            try
            {
                if (new FileInfo(path) is { Exists: true } f) return new Stamp(true, f.Length, f.LastWriteTimeUtc.Ticks);
                if (new DirectoryInfo(path) is { Exists: true } d) return new Stamp(true, -1, d.LastWriteTimeUtc.Ticks);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return default;
        }
    }

    /// <param name="Before">Files that had one of the expected names already.</param>
    private sealed record Drop(ArrivalMatcher Matcher, FenceModel Fence, int Index, Dictionary<string, Stamp> Before, long Since)
    {
        public DesktopProbe Probe { get; } = new();
    }

    private readonly List<Drop> _waiting = [];
    /// <summary>The last few drops, waiting or not, for <see cref="OwnerOf"/>.</summary>
    private readonly List<Drop> _recent = [];
    /// <summary>The shell is working on this drop right now, possibly showing a question: not in <see cref="_waiting"/> yet.</summary>
    private ArrivalMatcher? _current;
    private readonly Dictionary<string, long> _announced = new(StringComparer.OrdinalIgnoreCase);
    private long _announcements;

    /// <summary>Files are on their way: what is in no fence yet will be in a moment.</summary>
    public bool InMotion => _current is not null || _waiting.Exists(d => !d.Matcher.IsSlow(Environment.TickCount64));

    /// <summary>
    /// When to look again, in ms (0 = no need to). The shell copies asynchronously, and change notifications
    /// can be unreliable. A drop that takes long gets no full refresh every moment, see <see cref="NeedsRefresh"/>.
    /// </summary>
    public (int FullMs, int SlowMs) LookAgain =>
        _waiting.Exists(d => !d.Matcher.IsSlow(Environment.TickCount64)) ? (500, 0) : (0, _waiting.Count > 0 ? 10_000 : 0);

    /// <summary>The shell reports a new or changed file. A replaced one can look the same as before.</summary>
    public void Announced(string path)
    {
        if (_current is null && _waiting.Count == 0) { _announced.Clear(); return; }
        _announced[path] = ++_announcements;
    }

    /// <param name="letShellDoIt">Runs the drop (or paste) and returns its effect. It can show questions.</param>
    public uint Start(nint data, FenceModel fence, int index, Func<uint> letShellDoIt)
    {
        var names = ShellOps.NamesFromDataObject(data);
        space.Rescan();
        var there = new HashSet<string>(Pool, StringComparer.OrdinalIgnoreCase);
        var expected = ExpectedNames(names).ToList();
        var before = new Dictionary<string, Stamp>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in expected)
        {
            if (there.Contains(p)) before[p] = Stamp.Of(p);
            else if (!DesktopStorage.Exists(p)) space.Document.Release(p); // the entry of a deleted file must not take the new one
        }
        long since = _announcements;

        var matcher = new ArrivalMatcher(there, expected, names.Count > 0 ? names.Count : null, startedAt: long.MaxValue / 2); // see Restart below
        var outer = _current;
        _current = matcher;
        uint effect;
        try { effect = letShellDoIt(); }
        finally { _current = outer; }
        matcher.Restart(Environment.TickCount64);
        // Do NOT gate on the returned effect: for an optimized move (same drive, the usual case when
        // dragging from an Explorer folder) the shell performs the move itself, asynchronously, and
        // reports DROPEFFECT_NONE so the source won't delete anything. Watching for arrivals is
        // always safe: only items that actually appear, at most as many as were dropped, are taken.
        var drop = new Drop(matcher, fence, index, before, since);
        _waiting.Add(drop);
        _recent.Add(drop);
        if (_recent.Count > 10) _recent.RemoveAt(0);
        return effect;
    }

    private IEnumerable<string> Pool => (space.Storage is not null ? space.InStorage : space.OnDesktop).Keys;

    private IEnumerable<string> ExpectedNames(IEnumerable<string> sources) =>
        targetDir() is { } dir
            ? sources.Select(n => Path.GetFileName(n.TrimEnd('\\'))).Where(n => n.Length > 0).Select(n => Path.Combine(dir, n))
            : [];

    /// <summary>Oldest first.</summary>
    private List<ArrivalMatcher> Matchers()
    {
        List<ArrivalMatcher> all = [.. _waiting.Select(d => d.Matcher)];
        if (_current is not null) all.Add(_current);
        return all;
    }

    /// <summary>Gives the fences what has arrived since the last look.</summary>
    public void Take()
    {
        long now = Environment.TickCount64;
        var matchers = Matchers();
        foreach (var d in _waiting.ToList())
        {
            d.Matcher.KeepWaiting(now, d.Probe.IsInUse);
            bool WasReplaced(string p) => d.Before.TryGetValue(p, out var old)
                && (Stamp.Of(p) != old || _announced.GetValueOrDefault(p) > d.Since);
            var arrived = d.Matcher.Match(Pool.Where(p => d.Matcher.MayTake(p, matchers, now)).ToList(), space.Document.IsFenced, now, WasReplaced);
            if (d.Matcher.IsDone(now)) _waiting.Remove(d);
            if (arrived.Count == 0 || !space.Document.Fences.Contains(d.Fence)) continue;

            var replaced = arrived.Where(d.Before.ContainsKey).ToList();
            foreach (var p in replaced) space.MarkReplaced(p);
            if (replaced.Count > 0) { space.Rescan(); space.NotifyChanged(); }
            var others = arrived.Where(p => !d.Before.ContainsKey(p) || !d.Fence.Items.Contains(p)).ToList();
            if (others.Count > 0) adopt(others, d.Fence, d.Index);
        }
    }

    /// <summary>
    /// For slow drops: the shell announces new files, so this only has to notice the end of the wait and
    /// what the shell didn't announce.
    /// </summary>
    public bool NeedsRefresh()
    {
        long now = Environment.TickCount64;
        foreach (var d in _waiting) d.Matcher.KeepWaiting(now, d.Probe.IsInUse);
        var matchers = Matchers();
        return space.Storage is null || _waiting.Exists(d => d.Matcher.IsDone(now))
            || space.Storage.List().Exists(p => !space.InStorage.ContainsKey(p) && matchers.Exists(m => m.MayTake(p, matchers, now)));
    }

    /// <summary>The recent drop that a file nobody took came from, and whether that one is still waiting.</summary>
    public (FenceModel? Fence, bool Waiting) OwnerOf(string path)
    {
        var owner = ArrivalMatcher.OwnerOf(path, _recent.ConvertAll(d => d.Matcher), Environment.TickCount64);
        return _recent.Find(d => d.Matcher == owner) is { } drop ? (drop.Fence, _waiting.Contains(drop)) : (null, false);
    }
}
