using System.Globalization;

namespace OpenFences.Core;

/// <summary>Explorer-style type-to-select.</summary>
public sealed class TypeAhead
{
    private readonly int _resetMs;
    private string _text = "";
    private long _lastMs;

    public TypeAhead(int resetMs = 1_000) => _resetMs = resetMs;

    public void Reset() => _text = "";

    /// <summary>
    /// Index to select, or -1. Typing extends the prefix; the same letter repeated cycles through the
    /// matches after <paramref name="current"/>. Falls back to a word start, then "contains".
    /// </summary>
    public int Next(char c, long nowMs, IReadOnlyList<string> names, int current)
    {
        if (char.IsControl(c)) return -1;
        if (nowMs - _lastMs > _resetMs) _text = "";
        if (_text.Length == 0 && char.IsWhiteSpace(c)) return -1; // Space on its own is not a search
        _text += c;
        _lastMs = nowMs;
        if (names.Count == 0) return -1;

        bool cycling = _text.All(x => char.ToUpperInvariant(x) == char.ToUpperInvariant(_text[0]));
        string query = cycling ? _text[..1] : _text;
        // A longer prefix may keep the current item; a single letter moves on from it.
        int start = current < 0 || current >= names.Count ? 0 : cycling ? current + 1 : current;

        for (int tier = 0; tier < 3; tier++)
        {
            for (int i = 0; i < names.Count; i++)
            {
                int index = (start + i) % names.Count;
                if (Matches(names[index], query, tier)) return index;
            }
        }
        return -1;
    }

    private static bool Matches(string name, string query, int tier)
    {
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        const CompareOptions options = CompareOptions.IgnoreCase;
        if (tier == 0) return compare.IsPrefix(name, query, options);
        if (tier == 2) return compare.IndexOf(name, query, options) >= 0;
        for (int i = 1; i < name.Length; i++)
        {
            if (!char.IsLetterOrDigit(name[i - 1]) && compare.IsPrefix(name.AsSpan(i), query, options))
                return true;
        }
        return false;
    }
}
