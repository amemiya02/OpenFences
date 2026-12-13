namespace OpenFences.Core;

public readonly record struct ShortcutTarget(string TargetPath, string Arguments, string IconPath = "", int IconIndex = 0);

public readonly record struct FencedShortcutEntry(
    int FenceIndex,
    int ItemIndex,
    string Path,
    bool Exists,
    bool Stored,
    DateTime LastWriteUtc,
    ShortcutTarget? Target,
    bool TargetExists);

public readonly record struct IncomingShortcut(
    string Path,
    bool IsMovable,
    DateTime LastWriteUtc,
    bool IsNewlyAppeared,
    ShortcutTarget? Target);

public enum ShortcutMatchKind { None, SameName, VersionUpgrade, SameTarget }

public readonly record struct ShortcutMatch(FencedShortcutEntry Existing, ShortcutMatchKind Kind);

/// <summary>
/// Matches a newly created desktop shortcut (from an app installer or updater) to its
/// corresponding fenced shortcut, across User Desktop, Public Desktop, version-bumped names,
/// and renamed shortcuts that point to the same executable + arguments.
/// </summary>
public static class ShortcutMatcher
{
    /// <summary>
    /// True when an incoming same-named shortcut represents an update rather than a pasted copy.
    /// Explorer Ctrl+C / Ctrl+V preserves both file bytes and LastWriteTimeUtc; installers write
    /// a new file whose content differs and/or whose LastWriteTimeUtc is strictly newer (covering
    /// byte-identical .url shortcuts and launcher .lnk files).
    /// </summary>
    public static bool IsUpdated(bool contentDiffers, DateTime existingWriteUtc, DateTime incomingWriteUtc) =>
        contentDiffers || incomingWriteUtc > existingWriteUtc;

    /// <summary>
    /// Strips a trailing version or release-year token from a shortcut stem, e.g.
    /// "AOMEI Partition Assistant 11.0.0" -> "AOMEI Partition Assistant",
    /// "Blender 4.2" -> "Blender", "App v2.0" -> "App", "Photoshop 2026" -> "Photoshop".
    /// Returns null if no trailing version token is present (e.g. "PotPlayer 64 bit", "7-Zip", "Windows 11").
    /// </summary>
    public static string? StripVersionSuffix(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return null;
        string s = stem.TrimEnd();
        int sep = s.LastIndexOfAny([' ', '-', '_']);
        if (sep < 2 || sep >= s.Length - 1) return null;

        ReadOnlySpan<char> token = s.AsSpan(sep + 1);
        if (!IsVersionToken(token)) return null;

        string baseName = s[..sep].TrimEnd(' ', '-', '_');
        return baseName.Length >= 2 ? baseName : null;
    }

    private static bool IsVersionToken(ReadOnlySpan<char> token)
    {
        if (token.IsEmpty) return false;
        bool hasV = token[0] is 'v' or 'V';
        ReadOnlySpan<char> rest = hasV ? token[1..] : token;
        if (rest.IsEmpty) return false;

        // Dotted version: "4.2", "11.0.0", "2025.3.1", "v2.0"
        int dots = 0;
        bool prevDot = true;
        foreach (char c in rest)
        {
            if (c == '.')
            {
                if (prevDot) return false;
                dots++;
                prevDot = true;
            }
            else if (char.IsAsciiDigit(c))
            {
                prevDot = false;
            }
            else
            {
                return false;
            }
        }
        if (prevDot) return false;
        if (dots >= 1) return true;

        // Explicit "v<digits>" (e.g. "v2", "v10")
        if (hasV) return true;

        // 4-digit release year 2000..2099 (e.g. "Photoshop 2026")
        if (rest.Length == 4 && rest[0] == '2' && rest[1] == '0') return true;

        return false;
    }

    /// <summary>
    /// Strips a trailing " (2)", " (3)" duplicate counter from a shortcut stem, returning the base
    /// stem or null if no duplicate counter suffix is present.
    /// </summary>
    public static string? StripDuplicateCounter(string stem)
    {
        if (string.IsNullOrEmpty(stem) || stem[^1] != ')') return null;
        int open = stem.LastIndexOf(" (", StringComparison.Ordinal);
        if (open < 1) return null;
        ReadOnlySpan<char> num = stem.AsSpan(open + 2, stem.Length - open - 3);
        if (num.IsEmpty) return null;
        foreach (char c in num) if (!char.IsAsciiDigit(c)) return null;
        return stem[..open];
    }

    public static bool TargetsMatch(ShortcutTarget? a, ShortcutTarget? b) =>
        a is { TargetPath.Length: > 0 } ta
        && b is { TargetPath.Length: > 0 } tb
        && string.Equals(ta.TargetPath, tb.TargetPath, StringComparison.OrdinalIgnoreCase)
        && string.Equals(ta.Arguments.Trim(), tb.Arguments.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemUtilityTarget(string targetPath)
    {
        string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(sysRoot)) return false;
        sysRoot = Path.TrimEndingDirectorySeparator(sysRoot) + "\\";
        return targetPath.StartsWith(sysRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsManualShortcutCopyName(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        return stem.EndsWith(" - Shortcut", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith(" - 快捷方式", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith(" - Copy", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith(" - 副本", StringComparison.OrdinalIgnoreCase);
    }

    public static ShortcutMatch? FindMatch(
        IncomingShortcut incoming,
        IReadOnlyList<FencedShortcutEntry> fenced,
        Func<string, string, (bool Differs, bool Locked)> compareContent,
        out bool locked)
    {
        locked = false;
        string inFile = Path.GetFileName(incoming.Path);
        string inExt = Path.GetExtension(incoming.Path);
        string inStem = Path.GetFileNameWithoutExtension(incoming.Path);

        // Priority 1: exact filename match (across Storage, User Desktop, and Public Desktop).
        // Prefer an existing stored entry over a missing/parked entry if somehow both exist.
        FencedShortcutEntry? deadSameName = null;
        foreach (var e in fenced)
        {
            if (!string.Equals(Path.GetFileName(e.Path), inFile, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(e.Path, incoming.Path, StringComparison.OrdinalIgnoreCase)) continue;
            if (!e.Exists) { deadSameName ??= e; continue; }

            var (differs, isLocked) = compareContent(e.Path, incoming.Path);
            if (isLocked) { locked = true; return null; }
            if (IsUpdated(differs, e.LastWriteUtc, incoming.LastWriteUtc))
                return new ShortcutMatch(e, ShortcutMatchKind.SameName);
            // Same name exists and looks like a pasted copy (same bytes & timestamp): don't fall through.
            return null;
        }
        if (deadSameName is { } dead)
            return new ShortcutMatch(dead, ShortcutMatchKind.SameName);

        // Priority 2: version-bumped filename match (e.g. "App 11.0.0.lnk" -> "App 11.1.0.lnk").
        string? inBase = StripVersionSuffix(inStem);
        if (inBase is not null)
        {
            foreach (var e in fenced)
            {
                if (!string.Equals(Path.GetExtension(e.Path), inExt, StringComparison.OrdinalIgnoreCase)) continue;
                string eStem = Path.GetFileNameWithoutExtension(e.Path);
                string? eBase = StripVersionSuffix(eStem);
                bool baseMatches = eBase is not null
                    ? string.Equals(eBase, inBase, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(eStem, inBase, StringComparison.OrdinalIgnoreCase);
                if (!baseMatches) continue;
                if (e.Exists && incoming.LastWriteUtc < e.LastWriteUtc) continue;

                // Require strong corroboration: old shortcut deleted, old target deleted, or same target+args.
                if (!e.Exists || !e.TargetExists || TargetsMatch(e.Target, incoming.Target))
                    return new ShortcutMatch(e, ShortcutMatchKind.VersionUpgrade);
            }
        }

        // Priority 3: same resolved target + arguments (handles renamed shortcuts, localized renames,
        // and "App (2).lnk" collisions) when the desktop shortcut newly appeared during this session.
        if (incoming.Target is { TargetPath.Length: > 0 } tgt
            && !IsSystemUtilityTarget(tgt.TargetPath)
            && !IsManualShortcutCopyName(incoming.Path))
        {
            foreach (var e in fenced)
            {
                if (!e.Exists || !string.Equals(Path.GetExtension(e.Path), inExt, StringComparison.OrdinalIgnoreCase)) continue;
                if (!TargetsMatch(e.Target, incoming.Target)) continue;

                string eStem = Path.GetFileNameWithoutExtension(e.Path);
                bool isDupCounterMatch = string.Equals(StripDuplicateCounter(eStem), inStem, StringComparison.OrdinalIgnoreCase);
                if (!incoming.IsNewlyAppeared && !isDupCounterMatch) continue;
                if (incoming.LastWriteUtc <= e.LastWriteUtc && !isDupCounterMatch) continue;

                return new ShortcutMatch(e, ShortcutMatchKind.SameTarget);
            }
        }

        return null;
    }
}
