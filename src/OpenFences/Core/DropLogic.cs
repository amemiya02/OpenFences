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

    public List<string> Match(IEnumerable<string> current, Func<string, bool> isFenced, long now)
    {
        var result = new List<string>();
        if (IsDone(now)) return result;
        var present = current.Where(n => !_taken.Contains(n) && !isFenced(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        bool Expected(string n) => _expected.Contains(n, StringComparer.OrdinalIgnoreCase);
        // 1. predicted and new, 2. anything else new (renamed copies, created shortcuts),
        // 3. after the grace period: a predicted name that already existed. That is "Replace" (or
        //    Explorer's view still listing a just-deleted file of the same name).
        var ordered = present.Where(n => Expected(n) && !_before.Contains(n))
            .Concat(present.Where(n => !Expected(n) && !_before.Contains(n)))
            .Concat(now >= _graceUntil ? present.Where(n => Expected(n) && _before.Contains(n)) : []);
        foreach (var n in ordered)
        {
            if (_count is int c && _taken.Count >= c) break;
            _taken.Add(n);
            result.Add(n);
        }
        return result;
    }
}
