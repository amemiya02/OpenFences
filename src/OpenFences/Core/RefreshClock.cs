namespace OpenFences.Core;

/// <summary>
/// Decides when work is done that many events ask for. Every method returns how many milliseconds from now
/// that is. A later request never puts off an earlier one: with a single timer that anyone could set anew,
/// a steady stream of events kept the work from ever being done.
/// </summary>
public struct RefreshClock()
{
    public const int QuietMs = 200, LongestMs = 1000;

    private long _due = long.MaxValue, _quiet = long.MaxValue, _first = long.MaxValue;

    /// <summary>Something happened. Waits for the end of a burst of events, but not longer than <see cref="LongestMs"/>.</summary>
    public long Changed(long now)
    {
        _first = Math.Min(_first, now);
        _quiet = Math.Min(now + QuietMs, _first + LongestMs);
        return Left(now);
    }

    /// <summary>In so many milliseconds at the latest.</summary>
    public long Within(long now, long ms)
    {
        _due = Math.Min(_due, now + ms);
        return Left(now);
    }

    /// <summary>The work is being done now.</summary>
    public void Clear() => this = new();

    private readonly long Left(long now) => Math.Max(10, Math.Min(_due, _quiet) - now);
}
