using OpenFences.App;
using OpenFences.Core;
using OpenFences.Shell;

namespace OpenFences.Desktop;

/// <summary>
/// Installers and updaters recreate their desktop shortcut on every update (on the user's or the Public
/// Desktop, sometimes with identical bytes, a new version number, or after deleting the old one). Such a
/// shortcut takes the place of the fenced one, which is recycled, instead of leaving duplicates.
/// UI thread.
/// </summary>
internal sealed class ShortcutUpdates(Workspace space, Func<string, DateTime, (ShortcutTarget? Target, bool Locked)> readTarget)
{
    private const int MaxRetries = 10;

    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _locked = new(StringComparer.OrdinalIgnoreCase);
    private int _retries;
    private bool _forgetting;

    /// <summary>An installer is still writing it: it may be an update of a fenced one.</summary>
    public bool IsLocked(string path) => _locked.Contains(path);

    /// <summary>These were on the desktop before, although Explorer didn't list them.</summary>
    public void MarkSeen(IEnumerable<string> paths) => _seen.UnionWith(paths);

    /// <summary>Everything on the desktop now isn't new next time.</summary>
    public void MarkAllSeen(bool armed) => _seen.UnionWith(space.OnDesktop.Keys.Where(p => !armed || !IsLocked(p)));

    /// <param name="armed">Explorer's first lists can be incomplete: until then, a shortcut that turns up isn't new.</param>
    /// <returns>True: look again in a second, a shortcut is still being written.</returns>
    public bool Absorb(bool armed)
    {
        var locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> replaced = [];
        List<(string Old, string New)> parked = [];
        bool changed = false;

        var candidates = space.Ended ? [] : space.OnDesktop.Keys.Where(p => DesktopStorage.IsShortcut(p) && !space.Document.IsFenced(p)).ToList();
        var fenced = candidates.Count > 0 ? FencedShortcuts() : [];
        foreach (var path in fenced.Count > 0 ? candidates : [])
        {
            if (!DesktopStorage.Exists(path)) continue;
            var written = LastWrite(path);
            var (target, busy) = readTarget(path, written);
            var incoming = new IncomingShortcut(path, space.Storage?.IsMovable(path) == true, written, armed && !_seen.Contains(path), target);
            var match = busy ? null : ShortcutMatcher.FindMatch(incoming, fenced, Compare, out busy);
            if (busy) { locked.Add(path); continue; }
            if (match is not { Existing: var old }) continue;

            string name = Path.GetFileName(path), oldName = Path.GetFileName(old.Path);
            if (old is { Stored: true, Exists: true })
            {
                switch (space.Replace(old.Path, path, keepName: match.Value.Kind != ShortcutMatchKind.VersionUpgrade, replaced, out _))
                {
                    case DesktopStorage.Outcome.InUse: locked.Add(path); continue;
                    case DesktopStorage.Outcome.Failed: continue;
                }
                Log.Info($"Updated shortcut '{name}' replaced the fenced '{oldName}'.");
            }
            else if (!old.Exists)
            {
                // The installer deleted the fenced one. The new one is stored or parked right after this.
                space.Rename(old.Path, path);
                Log.Info($"Recreated shortcut '{name}' took the slot of removed '{oldName}'.");
            }
            else if (DesktopStorage.CanModify(old.Path)) parked.Add((old.Path, path)); // can be recycled without elevation
            else continue;
            fenced.Remove(old); // each one is updated once
            changed = true;
        }
        if (changed) space.Save();

        space.Recycle(replaced);
        foreach (var (old, path) in parked)
        {
            if ((!ShellOps.Recycle(old) && DesktopStorage.Exists(old)) || space.Ended || !space.Rename(old, path)) continue;
            Log.Info($"Updated shortcut '{Path.GetFileName(path)}' replaced parked '{Path.GetFileName(old)}'.");
            space.Save();
        }
        if (changed) { space.Rescan(); space.NotifyChanged(); }

        _locked = locked;
        if (locked.Count == 0) _retries = 0;
        return locked.Count > 0 && _retries++ < MaxRetries;
    }

    private List<FencedShortcutEntry> FencedShortcuts()
    {
        var entries = new List<FencedShortcutEntry>();
        foreach (var path in space.Document.AllItems.Where(DesktopStorage.IsShortcut))
        {
            bool exists = DesktopStorage.Exists(path);
            var written = exists ? LastWrite(path) : default;
            var target = exists ? readTarget(path, written).Target : null;
            bool targetExists = target is not { TargetPath.Length: > 0 } t || !Path.IsPathRooted(t.TargetPath)
                || MayBeOffline(t.TargetPath) || DesktopStorage.Exists(t.TargetPath);
            entries.Add(new FencedShortcutEntry(path, exists, space.Storage?.IsStored(path) == true, written, target, targetExists));
        }
        return entries;
    }

    /// <summary>
    /// True when a file that can't be found may still exist: its drive is on the network, unplugged or not
    /// ready, or the path names no drive (a web shortcut to "/docs/page"). Doesn't touch network drives,
    /// which can block for 20 s when they are offline.
    /// </summary>
    internal static bool MayBeOffline(string path)
    {
        if (Path.GetPathRoot(path) is not { Length: >= 2 } root || root[1] != ':') return true;
        try
        {
            var drive = new DriveInfo(root);
            return drive.DriveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.Unknown || !drive.IsReady;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return true; }
    }

    private static (bool Differs, bool Locked) Compare(string a, string b)
    {
        bool differs = DesktopStorage.TryContentDiffers(a, b, out bool locked);
        return (differs, locked);
    }

    private static DateTime LastWrite(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
    }

    /// <summary>
    /// A shortcut counts as new again once it is really gone. Explorer's list can be incomplete, and a desktop
    /// on a server can be offline; asking about files there can block for a long time.
    /// </summary>
    public async Task ForgetGoneAsync(string? desktopFolder)
    {
        var missing = _seen.Where(p => !space.OnDesktop.ContainsKey(p)).ToList();
        if (missing.Count == 0 || _forgetting) return;
        _forgetting = true;
        try
        {
            var gone = await Task.Run(() => Directory.Exists(desktopFolder) ? missing.Where(p => !DesktopStorage.Exists(p)).ToList() : []);
            _seen.ExceptWith(gone.Where(p => !space.OnDesktop.ContainsKey(p)));
        }
        catch (Exception ex) { Log.Error("Checking for deleted desktop items failed", ex); }
        finally { _forgetting = false; }
    }
}
