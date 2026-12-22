namespace OpenFences.Core;

public static class DropEffects
{
    public const uint None = 0, Copy = 1, Move = 2, Link = 4;

    /// <summary>
    /// Feedback effect for drops the fence handles itself (desktop items, fence-to-fence). Any
    /// effect the source allows will do, because the fence only re-files the icon. Special shell
    /// folders (Recycle Bin, This PC, Network, Control Panel) allow only LINK, and the user folder
    /// allows only COPY|LINK, so insisting on MOVE made them impossible to drop.
    /// </summary>
    public static uint ForAdoption(uint allowed) =>
        (allowed & Move) != 0 ? Move : (allowed & Link) != 0 ? Link : (allowed & Copy) != 0 ? Copy : None;
}

/// <summary>
/// Distinguishes a release over the bare desktop (where OpenFences cancels the OLE drop and
/// repositions the icon itself) from a release over a desktop drop target such as the Recycle Bin,
/// a desktop folder, or an executable/shortcut icon (where Explorer must perform the OLE drop).
/// </summary>
public static class DropTargetClassifier
{
    public static bool IsBareDesktopRelease(
        bool isDesktopSurface,
        bool listViewDropHighlighted,
        uint lastDropEffect,
        int dropImageType,
        string? dropInsert,
        string? desktopDisplayName)
    {
        if (!isDesktopSurface) return false;
        if (listViewDropHighlighted) return false;
        if (lastDropEffect != DropEffects.None
            && dropImageType > 0
            && !string.IsNullOrWhiteSpace(dropInsert)
            && !string.Equals(dropInsert.Trim(), desktopDisplayName?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }
}

public enum ConflictAction { Replace, KeepBoth, Skip }

public readonly record struct ConflictChoice(ConflictAction Action, bool ApplyToAll);

public sealed record NameConflict(
    string IncomingPath,
    string ExistingPath,
    string? ExistingFenceTitle,
    string TargetFenceTitle,
    string UniqueKeepBothName,
    int RemainingConflicts);

/// <summary>
/// Filters shell rename notifications (SHCNE_RENAMEITEM / SHCNE_RENAMEFOLDER) so internal
/// set-aside renames (used while replacing a stored item), cross-folder moves, and stale atomic
/// save-backup renames never overwrite a fence entry with a deleted temporary path.
/// </summary>
public sealed class ShellRenameGuard
{
    private readonly List<(string From, string To, long ExpiresMs)> _suppressed = [], _followed = [];

    public void Suppress(string from, string to, long nowMs, long ttlMs = 30_000)
    {
        Prune(nowMs);
        _suppressed.Add((from, to, nowMs + ttlMs));
    }

    public bool ShouldFollow(string oldPath, string newPath, Func<string, bool> exists, long nowMs)
    {
        Prune(nowMs);
        // Keep entries until expiry: ChangeWatcher receives both InterruptLevel and ShellLevel
        // notifications, so the same internal rename can be delivered twice.
        for (int i = 0; i < _suppressed.Count; i++)
        {
            var s = _suppressed[i];
            if (string.Equals(s.From, oldPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.To, newPath, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        // Only follow renames within the same folder; a cross-folder move is not a rename.
        if (!string.Equals(DirOf(oldPath), DirOf(newPath), StringComparison.OrdinalIgnoreCase))
            return false;
        // The original name is still alive: set-aside + recycle, or a program that keeps the previous version
        // as a backup ("x.blend" to "x.blend1", then "x.blend@" to "x.blend"). Only the case may have changed.
        return string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) || !exists(oldPath);
    }

    /// <summary>An entry got the new name, see <see cref="TakeReappeared"/>.</summary>
    public void Followed(string from, string to, long nowMs)
    {
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) _followed.Add((from, to, nowMs + 3_000));
    }

    /// <summary>
    /// Followed renames whose old name is back a moment later: that was a backup too, only the notification
    /// was handled before the program had put the new version in place. Each is returned once.
    /// </summary>
    public List<(string From, string To)> TakeReappeared(Func<string, bool> exists, long nowMs)
    {
        _followed.RemoveAll(f => f.ExpiresMs <= nowMs);
        var back = _followed.FindAll(f => exists(f.From));
        _followed.RemoveAll(back.Contains);
        return back.ConvertAll(f => (f.From, f.To));
    }

    private void Prune(long nowMs) => _suppressed.RemoveAll(s => s.ExpiresMs <= nowMs);

    private static string DirOf(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(path) ?? ""); }
        catch (ArgumentException) { return ""; }
    }
}

/// <summary>
/// After an external drop, decides which newly appeared desktop items came from that drop.
/// Expected names (predicted from the source) are taken first. Then any other item that appeared
/// since the drop and is in no fence is taken, up to the number of dropped items: that covers
/// "Keep both" name collisions ("x (2).txt") and shortcuts the shell creates. When the source didn't report its
/// items (virtual files), everything new within the time window is taken.
/// </summary>
public sealed class ArrivalMatcher
{
    private readonly HashSet<string> _before;
    private readonly List<string> _expected;
    private readonly int? _count;
    private readonly int _timeoutMs, _graceMs;
    private long _started, _graceUntil, _expires;
    private string? _latest; // null once it is complete
    private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="startedAt">Tick count at the drop.</param>
    /// <param name="timeoutMs">Stop matching when nothing has arrived for this long.</param>
    /// <param name="graceMs">
    /// How long a predicted name that *already existed* must wait before it counts ("Replace").
    /// Until then a genuinely new arrival (e.g. "x (2).txt" after "Keep both") takes precedence.
    /// </param>
    public ArrivalMatcher(IEnumerable<string> before, IEnumerable<string> expected, int? count, long startedAt,
        int timeoutMs = 30_000, int graceMs = 3_000)
    {
        _before = new HashSet<string>(before, StringComparer.OrdinalIgnoreCase);
        _expected = expected.ToList();
        _count = count;
        _timeoutMs = timeoutMs;
        _graceMs = graceMs;
        Restart(startedAt);
    }

    /// <summary>The time counts from here: the shell can keep a drop waiting for as long as it copies or asks.</summary>
    public void Restart(long now)
    {
        _started = now;
        _expires = now + _timeoutMs;
        _graceUntil = now + _graceMs;
    }

    /// <summary>
    /// The shell copies one file after the other: while the latest one is still being written, more may
    /// follow. Call before <see cref="Match"/>. Ends after an hour (the user may just have that file open).
    /// </summary>
    /// <param name="isInUse">Only asked in the second half of the wait: asking opens the file.</param>
    public void KeepWaiting(long now, Func<string, bool> isInUse)
    {
        if (_latest is null || now <= _expires - _timeoutMs / 2 || now - _started >= 3_600_000 || (_count is int c && _taken.Count >= c)) return;
        if (isInUse(_latest)) _expires = now + _timeoutMs;
        else _latest = null; // from now on it can only be open because the user opened it
    }

    /// <summary>Still waiting when most drops are long finished.</summary>
    public bool IsSlow(long now) => now - _started > _timeoutMs;

    private bool Expects(string path) => _expected.Contains(path, StringComparer.OrdinalIgnoreCase);

    /// <summary>Explorer's "Keep both" name for something this drop predicted: "x (2).ext" for "x.ext".</summary>
    private bool ExpectsCopy(string path) => _expected.Exists(e =>
        IsNumbered(path, Path.ChangeExtension(e, null), Path.GetExtension(e)) || IsNumbered(path, e, "")); // folders have no extension

    private static bool IsNumbered(string path, string stem, string extension)
    {
        string end = ")" + extension;
        if (path.Length <= stem.Length + 2 + end.Length
            || !path.StartsWith(stem + " (", StringComparison.OrdinalIgnoreCase)
            || !path.EndsWith(end, StringComparison.OrdinalIgnoreCase)) return false;
        return path.AsSpan(stem.Length + 2, path.Length - stem.Length - 2 - end.Length).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>Wasn't there at the time of this drop, and isn't one of its files already.</summary>
    private bool IsNew(string path) => !_before.Contains(path) && !_taken.Contains(path);

    /// <summary>
    /// Which of several drops a new file belongs to: the latest one that predicted its name, or else its
    /// "Keep both" name, or else the latest one that may have made it. Null: none of them.
    /// </summary>
    /// <param name="drops">Waiting or finished ones, oldest first.</param>
    public static ArrivalMatcher? OwnerOf(string path, IReadOnlyList<ArrivalMatcher> drops, long now) =>
        drops.LastOrDefault(d => d.IsNew(path) && d.Expects(path))
        ?? drops.LastOrDefault(d => d.IsNew(path) && d.ExpectsCopy(path))
        ?? (ItemClassifier.IsIncomplete(path) ? null : drops.LastOrDefault(d => d.IsNew(path) && d.MayHaveMade(now)));

    /// <summary>
    /// A name that nobody predicted (a mail attachment, a shortcut) appears soon after its drop. Later it is
    /// from something else, like a program that saves a file next to a fenced document.
    /// </summary>
    private bool MayHaveMade(long now) => _expected.Count == 0 ? now <= _expires + 180_000 : !IsSlow(now) && !IsDone(now);

    /// <summary>
    /// Whether <see cref="Match"/> may look at this file while <paramref name="waiting"/> drops wait at the
    /// same time.
    /// </summary>
    public bool MayTake(string path, IReadOnlyList<ArrivalMatcher> waiting, long now) =>
        Expects(path) && _before.Contains(path) // may have been replaced
        || OwnerOf(path, waiting, now) == this;

    public bool IsDone(long now) => now > _expires || (_count is int c && _taken.Count >= c);

    public List<string> Match(IEnumerable<string> current, Func<string, bool> isFenced, long now,
        Func<string, bool>? wasReplaced = null)
    {
        var result = new List<string>();
        if (IsDone(now)) return result;
        var all = current.Where(n => !_taken.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var present = all.Where(n => !isFenced(n)).ToList();
        // If the shell replaced an existing expected item on disk (including one already in a fence),
        // detect it immediately so the target fence can refresh its icon and adopt it.
        var replaced = wasReplaced is null
            ? Enumerable.Empty<string>()
            : all.Where(n => Expects(n) && _before.Contains(n) && wasReplaced(n));

        // 1. predicted and new, 2. anything else new (renamed copies, created shortcuts),
        // 3. confirmed replaced expected items,
        // 4. after the grace period: an unfenced predicted name that already existed.
        var ordered = present.Where(n => Expects(n) && !_before.Contains(n))
            .Concat(present.Where(n => !Expects(n) && !_before.Contains(n)))
            .Concat(replaced)
            .Concat(now >= _graceUntil ? present.Where(n => Expects(n) && _before.Contains(n)) : [])
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var n in ordered)
        {
            if (_count is int c && _taken.Count >= c) break;
            _taken.Add(n);
            result.Add(n);
            _latest = n;
            _expires = Math.Max(_expires, now + _timeoutMs);
        }
        return result;
    }
}
