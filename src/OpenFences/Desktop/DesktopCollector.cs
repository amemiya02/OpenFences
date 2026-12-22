using OpenFences.Core;

namespace OpenFences.Desktop;

/// <summary>
/// Runs Core's <see cref="AutoCollector"/> away from the UI thread (it opens files) and feeds it what
/// it can't know from names alone: which "new" names are really older files that were renamed or came
/// out of a fence. In doubt an item counts as known and stays on the desktop.
/// Members are for the UI thread unless noted.
/// </summary>
internal sealed class DesktopCollector(int fileSettleMs = 2_000, int folderSettleMs = 10_000, int armDelayMs = 15_000)
{
    private const int RecheckMs = 1_000, MaxRecheckMs = 30_000;

    /// <param name="Found">New items and the index of the rule that wants them.</param>
    /// <param name="RecheckMs">Run again after this time; 0 = the next desktop change is soon enough.</param>
    /// <param name="Unlisted">See <see cref="TakeUnlisted"/>.</param>
    public readonly record struct Result(List<(string Path, int RuleIndex)> Found, long RecheckMs, List<string>? Unlisted = null);

    private readonly object _inboxLock = new();
    private readonly List<(string? From, string To)> _inbox = []; // From null = just mark To as known

    // Only touched by the running pass.
    private readonly AutoCollector _collector = new(fileSettleMs, folderSettleMs);
    private readonly DesktopProbe _probe = new();
    private ItemHistory? _history; // kept only while a rule is active: it opens every desktop file
    private int _recheckMs = RecheckMs;

    private long _armAt = long.MaxValue;
    private bool _baseline;
    private int _epoch;

    public bool Armed => _baseline;

    /// <summary>
    /// What was in the desktop folders before <see cref="Armed"/> although Explorer didn't list it (yet), or
    /// hidden: not new when it turns up. Each path is returned once, the last ones before Armed becomes true.
    /// </summary>
    public IReadOnlyCollection<string> TakeUnlisted()
    {
        var taken = _unlisted;
        _unlisted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return taken;
    }

    private HashSet<string> _unlisted = new(StringComparer.OrdinalIgnoreCase); // UI thread

    /// <summary>
    /// Explorer's first lists after a (re)start can be incomplete. Until the delay is over, and for one
    /// more complete pass after it, everything on the desktop just becomes known. Returns the delay.
    /// </summary>
    public int StartArming()
    {
        Disarm();
        _armAt = Environment.TickCount64 + armDelayMs;
        return armDelayMs;
    }

    public void Disarm() { _armAt = long.MaxValue; _baseline = false; _epoch++; }

    /// <summary>OpenFences itself put this item on the desktop: never collect it, under any name. Any thread.</summary>
    public void MarkKnown(string path) { lock (_inboxLock) _inbox.Add((null, path)); }

    public void Renamed(string from, string to) { lock (_inboxLock) _inbox.Add((from, to)); }

    /// <summary>Marked after the pass that found it had started.</summary>
    public bool WasMarked(string path)
    {
        lock (_inboxLock) return _inbox.Exists(x => x.From is null && x.To.Equals(path, StringComparison.OrdinalIgnoreCase));
    }

    /// <param name="folders">Where desktop files are: the user's Desktop folder first, then the Public Desktop.</param>
    /// <param name="desktop">Unfenced files and folders on the desktop, as Explorer lists them.</param>
    /// <param name="fenced">Files in fences.</param>
    /// <param name="hold">Worker thread: the user is busy with a desktop icon right now, so nothing may move.</param>
    public async Task<Result> RunAsync(IReadOnlyList<string> folders, IReadOnlyCollection<string> desktop, IReadOnlyCollection<string> fenced,
        IReadOnlyList<CollectRule> rules, Func<bool> hold)
    {
        long now = Environment.TickCount64;
        int epoch = _epoch;
        bool due = now >= _armAt, armed = _baseline;
        // Nothing that is missing on a network or external desktop that isn't there right now has been deleted.
        var r = await Task.Run(() => folders.Count > 0 && Directory.Exists(folders[0]) ? Step(folders, desktop, fenced, rules, hold, now, armed) : (Result?)null);
        if (epoch != _epoch) return new Result([], RecheckMs); // Explorer restarted meanwhile
        if (r is not { } result) return new Result([], MaxRecheckMs);
        if (result.Unlisted is { } unlisted) _unlisted.UnionWith(unlisted);
        if (due) _baseline = true;
        return due ? result : result with { RecheckMs = _armAt == long.MaxValue ? 0 : Math.Max(1, _armAt - now) };
    }

    private Result Step(IReadOnlyList<string> folders, IReadOnlyCollection<string> desktop, IReadOnlyCollection<string> fenced,
        IReadOnlyList<CollectRule> rules, Func<bool> hold, long now, bool armed)
    {
        List<(string? From, string To)> inbox;
        lock (_inboxLock) { inbox = [.. _inbox]; _inbox.Clear(); }

        List<string>? old = null;
        bool active = rules.Any(r => r.IsActive), primed = _history is not null;
        if (!active) _history = null;
        foreach (var (from, to) in inbox)
        {
            if (from is null) _history?.MarkOld(to, now);
            if (from is null || _history?.Renamed(from, to, now) == true) _collector.MarkKnown(to);
        }
        if (!armed || (active && !primed))
        {
            // Explorer may not list every file yet: what the folders hold right now isn't new either, hidden files included.
            var listed = new HashSet<string>(desktop.Concat(fenced), StringComparer.OrdinalIgnoreCase);
            var unlisted = folders.SelectMany(EntriesOf).Where(p => !listed.Contains(p)).ToList();
            foreach (var p in unlisted) _collector.MarkKnown(p);
            desktop = [.. desktop, .. unlisted];
            if (!armed) old = unlisted;
        }
        if (active)
        {
            _history ??= new ItemHistory(FileIdentity.Of, DesktopStorage.Exists);
            foreach (var older in _history.Update(desktop, fenced, now, armed && primed)) _collector.MarkKnown(older);
            if (armed && hold()) return new Result([], RecheckMs);
        }

        var found = _collector.Step(desktop, rules, _probe.Probe,
            p => DesktopStorage.Exists(p) || _history?.JustVanished(p, now) == true, now, armed, out bool pending);
        var present = new HashSet<string>(desktop, StringComparer.OrdinalIgnoreCase);
        _probe.Forget(p => !present.Contains(p));
        // A document that stays open all day isn't worth a look every second.
        _recheckMs = _collector.Stuck ? Math.Min(_recheckMs * 2, MaxRecheckMs) : RecheckMs;
        return new Result(found, pending ? _recheckMs : _history?.GraceLeft(now) ?? 0, old);
    }

    private static IEnumerable<string> EntriesOf(string folder)
    {
        try { return Directory.GetFileSystemEntries(folder, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}
