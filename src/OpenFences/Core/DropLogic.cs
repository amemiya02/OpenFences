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
    private readonly List<(string From, string To, long ExpiresMs)> _suppressed = [];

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
        // Stale rename (e.g. set-aside + recycle, or editor atomic backup rename): the original
        // path is still alive while the renamed destination is already gone.
        if (exists(oldPath) && !exists(newPath))
            return false;
        return true;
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
    private readonly long _started, _expires, _graceUntil;
    private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="startedAt">Tick count at the drop.</param>
    /// <param name="timeoutMs">Stop matching after this long.</param>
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
        _started = startedAt;
        _expires = startedAt + timeoutMs;
        _graceUntil = startedAt + graceMs;
    }

    public bool IsDone(long now) => now > _expires || (_count is int c && _taken.Count >= c);

    public List<string> Match(IEnumerable<string> current, Func<string, bool> isFenced, long now,
        Func<string, bool>? wasReplaced = null)
    {
        var result = new List<string>();
        if (IsDone(now)) return result;
        var all = current.Where(n => !_taken.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var present = all.Where(n => !isFenced(n)).ToList();
        bool Expected(string n) => _expected.Contains(n, StringComparer.OrdinalIgnoreCase);

        // If the shell replaced an existing expected item on disk (including one already in a fence),
        // detect it immediately so the target fence can refresh its icon and adopt it.
        var replaced = wasReplaced is null
            ? Enumerable.Empty<string>()
            : all.Where(n => Expected(n) && _before.Contains(n) && wasReplaced(n));

        // 1. predicted and new, 2. anything else new (renamed copies, created shortcuts),
        // 3. confirmed replaced expected items,
        // 4. after the grace period: an unfenced predicted name that already existed.
        var ordered = present.Where(n => Expected(n) && !_before.Contains(n))
            .Concat(present.Where(n => !Expected(n) && !_before.Contains(n)))
            .Concat(replaced)
            .Concat(now >= _graceUntil ? present.Where(n => Expected(n) && _before.Contains(n)) : [])
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var n in ordered)
        {
            if (_count is int c && _taken.Count >= c) break;
            _taken.Add(n);
            result.Add(n);
        }
        return result;
    }
}
