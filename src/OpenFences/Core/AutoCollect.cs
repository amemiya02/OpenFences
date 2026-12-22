namespace OpenFences.Core;

[Flags]
public enum ItemKinds { None = 0, Apps = 1, Folders = 2, Documents = 4, Pictures = 8, Videos = 16, Music = 32, Archives = 64, Other = 128 }

public static class ItemClassifier
{
    private static readonly Dictionary<string, ItemKinds> ByExtension = Build();

    private static readonly string[] IncompleteExtensions =
        [".crdownload", ".part", ".partial", ".tmp", ".download", ".opdownload", ".!ut", ".aria2"];

    private static Dictionary<string, ItemKinds> Build()
    {
        var map = new Dictionary<string, ItemKinds>(StringComparer.OrdinalIgnoreCase);
        void Add(ItemKinds kind, string extensions)
        {
            foreach (var e in extensions.Split(' ')) map[e] = kind;
        }
        Add(ItemKinds.Apps, ".lnk .url .exe .appref-ms .website .msi .bat .cmd .ps1");
        Add(ItemKinds.Documents, ".txt .md .pdf .doc .docx .xls .xlsx .ppt .pptx .odt .ods .odp .rtf .csv .json .xml .log .epub .wps .et .dps");
        Add(ItemKinds.Pictures, ".jpg .jpeg .png .gif .bmp .webp .tif .tiff .svg .heic .heif .avif .ico .psd .raw");
        Add(ItemKinds.Videos, ".mp4 .mkv .avi .mov .wmv .flv .webm .m4v .mpg .mpeg .3gp");
        Add(ItemKinds.Music, ".mp3 .wav .flac .aac .ogg .m4a .wma .opus .mid .midi .ape");
        Add(ItemKinds.Archives, ".zip .rar .7z .tar .gz .bz2 .xz .tgz .zst .iso .cab");
        return map;
    }

    public static ItemKinds KindOf(string path, bool isDirectory)
    {
        if (isDirectory) return ItemKinds.Folders;
        return ByExtension.TryGetValue(Path.GetExtension(path), out var kind) ? kind : ItemKinds.Other;
    }

    /// <summary>Downloads in progress, Office lock files and shell metadata: never worth collecting.</summary>
    public static bool IsIncomplete(string path)
    {
        string name = Path.GetFileName(path);
        if (name.StartsWith("~$", StringComparison.Ordinal)
            || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase))
            return true;
        return IncompleteExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
    }
}

public static class NamePattern
{
    /// <summary>
    /// ';' or ',' separated terms matched against the file name, ignoring case. A term with '*' or '?'
    /// must match the whole name; any other term means "contains".
    /// </summary>
    public static bool IsMatch(string? pattern, string fileName)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        foreach (var term in pattern.Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            bool hit = term.AsSpan().IndexOfAny('*', '?') < 0
                ? fileName.Contains(term, StringComparison.OrdinalIgnoreCase)
                : Wildcard(term, fileName);
            if (hit) return true;
        }
        return false;
    }

    // Only ever backtracks to the latest '*', so the cost is bounded by pattern length x name length.
    private static bool Wildcard(string pattern, string name)
    {
        int p = 0, n = 0, star = -1, resume = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                resume = n;
            }
            else if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(name[n])))
            {
                p++;
                n++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                n = ++resume;
            }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

public readonly record struct CollectRule(ItemKinds Kinds, string? Pattern)
{
    public bool IsActive => Kinds != ItemKinds.None || Pattern.AsSpan().IndexOfAnyExcept(" \t;,") >= 0;

    /// <summary>2 = pattern match, 1 = kind match, 0 = no match.</summary>
    public int Rank(string path, bool isDirectory)
    {
        if (NamePattern.IsMatch(Pattern, Path.GetFileName(path))) return 2;
        return (Kinds & ItemClassifier.KindOf(path, isDirectory)) != 0 ? 1 : 0;
    }
}

/// <param name="Busy">Can't be opened exclusively right now (still being written).</param>
/// <param name="TooBig">A folder too big to check: it is never collected by itself.</param>
public readonly record struct CollectProbe(bool IsDirectory, long Stamp, bool Busy, bool TooBig = false);

/// <summary>
/// Decides which NEW desktop items go into which fence. Never returns an item that was already there:
/// a wrong answer here moves a user's file, so everything doubtful waits or is left alone.
/// </summary>
public sealed class AutoCollector
{
    private readonly int _fileSettleMs, _folderSettleMs;
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);
    // Marked before showing up on the desktop (a move out of a fence still in flight): must survive pruning.
    private readonly HashSet<string> _unseen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Stamp, long Since)> _pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The last <see cref="Step"/> found every pending item in use, or next to an unfinished download,
    /// exactly as in the step before: looking again soon is pointless.
    /// </summary>
    public bool Stuck { get; private set; }

    public AutoCollector(int fileSettleMs = 2_000, int folderSettleMs = 10_000)
    {
        _fileSettleMs = fileSettleMs;
        _folderSettleMs = folderSettleMs;
    }

    /// <summary>E.g. the user just took it out of a fence: never collect it (again).</summary>
    public void MarkKnown(string path)
    {
        _known.Add(path);
        _unseen.Add(path);
        _pending.Remove(path);
    }

    /// <param name="desktop">All current desktop file paths.</param>
    /// <param name="probe">Returns null when the item is gone.</param>
    /// <param name="exists">Prunes known paths, so a deleted and recreated name counts as new.</param>
    /// <param name="armed">False: everything present just becomes known (start-up, Explorer restart).</param>
    /// <param name="pending">Something still has to settle: call again in about a second.</param>
    public List<(string Path, int RuleIndex)> Step(IReadOnlyCollection<string> desktop, IReadOnlyList<CollectRule> rules,
        Func<string, CollectProbe?> probe, Func<string, bool> exists, long nowMs, bool armed, out bool pending)
    {
        var result = new List<(string Path, int RuleIndex)>();
        var present = new HashSet<string>(desktop, StringComparer.OrdinalIgnoreCase);
        Stuck = true;
        _unseen.ExceptWith(present);
        // A listing can be briefly incomplete, so only forget what is really gone.
        _known.RemoveWhere(p => !present.Contains(p) && !_unseen.Contains(p) && !exists(p));
        foreach (var gone in _pending.Keys.Where(p => !present.Contains(p)).ToList())
            _pending.Remove(gone);

        foreach (var path in present)
        {
            // Neither known nor pending: under its final name it is simply new.
            if (ItemClassifier.IsIncomplete(path) || _known.Contains(path)) continue;

            // Whether it is a folder isn't known before probing, so only skip the probe if neither could match.
            if (!armed || (BestRule(path, false, rules) < 0 && BestRule(path, true, rules) < 0))
            {
                Settle(path);
                continue;
            }

            if (probe(path) is not { } info)
            {
                _pending.Remove(path);
                continue;
            }
            int rule = BestRule(path, info.IsDirectory, rules);
            if (rule < 0 || info.TooBig)
            {
                Settle(path);
                continue;
            }

            bool changed = !_pending.TryGetValue(path, out var seen) || seen.Stamp != info.Stamp;
            bool blocked = info.Busy || HasPartialSibling(path, present);
            if (changed || blocked) _pending[path] = seen = (info.Stamp, nowMs);
            if (changed || !blocked) Stuck = false;

            if (!blocked && nowMs - seen.Since >= (info.IsDirectory ? _folderSettleMs : _fileSettleMs))
            {
                Settle(path);
                result.Add((path, rule));
            }
        }

        pending = _pending.Count > 0;
        Stuck &= pending;
        return result;
    }

    /// <summary>One-off "collect now": highest rank wins, then lowest index; -1 = none.</summary>
    public static int BestRule(string path, bool isDirectory, IReadOnlyList<CollectRule> rules)
    {
        if (ItemClassifier.IsIncomplete(path)) return -1;
        int best = -1, bestRank = 0;
        for (int i = 0; i < rules.Count; i++)
        {
            if (!rules[i].IsActive) continue;
            int rank = rules[i].Rank(path, isDirectory);
            if (rank > bestRank) (best, bestRank) = (i, rank);
        }
        return best;
    }

    private void Settle(string path)
    {
        _known.Add(path);
        _pending.Remove(path);
    }

    /// <summary>
    /// Firefox and aria2 put an idle file under the FINAL name next to the one still downloading
    /// ("x.zip" + "x.zip.part", "x.Ab12.zip.part" or "x.zip.aria2").
    /// </summary>
    public static bool HasPartialSibling(string path, IReadOnlyCollection<string> present)
    {
        var dir = Path.GetDirectoryName(path.AsSpan());
        string name = Path.GetFileName(path);
        string stem = Path.GetFileNameWithoutExtension(name) + ".", extension = Path.GetExtension(name);
        foreach (var other in present)
        {
            if (!ItemClassifier.IsIncomplete(other)
                || !Path.GetDirectoryName(other.AsSpan()).Equals(dir, StringComparison.OrdinalIgnoreCase))
                continue;
            string target = Path.GetFileNameWithoutExtension(other);
            if (target.Equals(name, StringComparison.OrdinalIgnoreCase)
                || (extension.Length > 0
                    && target.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                    && target.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }
}
