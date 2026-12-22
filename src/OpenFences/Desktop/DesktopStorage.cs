using System.Runtime.InteropServices;
using OpenFences.App;
using OpenFences.Interop;
using OpenFences.Shell;

namespace OpenFences.Desktop;

/// <summary>
/// Where fenced files live while OpenFences runs.
///
/// Explorer's desktop shows every item of the Desktop folder, and any icon that is merely moved
/// off-screen is pulled back into view by a refresh or by auto-arrange (measured). The only way to
/// keep a fenced file off the desktop *completely* without changing the file itself is to not have
/// it in the Desktop folder: it is moved (a rename on the same volume, never a copy) into this
/// storage folder, and moved back when it leaves its fence or OpenFences exits.
///
/// Identity: while stored, an item is known by its storage path (e.g. "…\OpenFences Storage\a.lnk");
/// on the desktop by its desktop path. Keeping the two apart means a new desktop file that happens
/// to share a name with a stored one is never mistaken for it.
/// </summary>
internal sealed class DesktopStorage
{
    public string DesktopDir { get; }
    public string Dir { get; }
    /// <summary>True when the storage folder sits inside the Desktop folder (and is hidden there).</summary>
    public bool InsideDesktop { get; }

    internal DesktopStorage(string desktopDir, string dir, bool inside = false)
    {
        DesktopDir = desktopDir;
        Dir = dir;
        InsideDesktop = inside;
    }

    public static DesktopStorage? Create()
    {
        string? desk = ShellOps.DesktopDirectory();
        if (desk is null) return null;
        desk = Path.TrimEndingDirectorySeparator(Path.GetFullPath(desk));
        var (dir, inside) = Choose(desk);
        dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)); // IsStored compares paths textually
        try
        {
            Directory.CreateDirectory(dir);
            if (inside)
            {
                // Inside the Desktop folder the storage folder itself must not show up as an icon.
                var di = new DirectoryInfo(dir);
                if ((di.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != (FileAttributes.Hidden | FileAttributes.System))
                {
                    di.Attributes |= FileAttributes.Hidden | FileAttributes.System;
                    Native.SHChangeNotifyPathNoWait(ChangeWatcher.SHCNE_RMDIR, dir);
                }
            }
        }
        catch (Exception ex) { Log.Error($"Storage folder {dir} unavailable; fenced icons will be parked instead", ex); return null; }
        Log.Info($"Storage folder: {dir}");
        return new DesktopStorage(desk, dir, inside);
    }

    /// <summary>Storage of a normal installation when it isn't inside the Desktop folder.</summary>
    internal static string DefaultDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OpenFences Storage");

    /// <summary>
    /// The storage folder must be on the Desktop's volume (moves are renames, never copies). It sits
    /// next to the user's other folders, visible, so the files are easy to find should OpenFences ever
    /// be removed without exiting. When the Desktop is synced by OneDrive or lives on another volume,
    /// it goes inside the Desktop folder instead (hidden), so the files never leave the sync scope.
    /// </summary>
    private static (string Dir, bool Inside) Choose(string desk)
    {
        if (Environment.GetEnvironmentVariable("OPENFENCES_STORAGE_DIR") is { Length: > 0 } env) return (env, false);
        if (Environment.GetEnvironmentVariable("OPENFENCES_DATA_DIR") is { Length: > 0 }) return (AppPaths.File("Storage"), false);
        string candidate = DefaultDir;
        bool sameVolume = string.Equals(Path.GetPathRoot(candidate), Path.GetPathRoot(desk), StringComparison.OrdinalIgnoreCase);
        bool synced = new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }
            .Select(Environment.GetEnvironmentVariable)
            .Any(r => !string.IsNullOrEmpty(r) && desk.StartsWith(Path.TrimEndingDirectorySeparator(r!) + "\\", StringComparison.OrdinalIgnoreCase));
        return sameVolume && !synced ? (candidate, false) : (Path.Combine(desk, ".OpenFences"), true);
    }

    /// <summary>True for a path directly inside the storage folder.</summary>
    public bool IsStored(string name) => DirOf(name).Equals(Dir, StringComparison.OrdinalIgnoreCase);

    /// <summary>Something of this item's name is stored already.</summary>
    public bool HoldsName(string path) => Exists(Path.Combine(Dir, Path.GetFileName(path)));

    /// <summary>True for a real file or folder of the user's Desktop folder (not Public Desktop, not a virtual item).</summary>
    public bool IsMovable(string desktopName) =>
        DirOf(desktopName).Equals(DesktopDir, StringComparison.OrdinalIgnoreCase)
        && !desktopName.Equals(Dir, StringComparison.OrdinalIgnoreCase)
        && Exists(desktopName);

    private static string DirOf(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(path) ?? ""); }
        catch (ArgumentException) { return ""; } // "::{CLSID}" and other non-paths
    }


    /// <summary>Everything currently stored (storage paths).</summary>
    public List<string> List()
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(Dir)
                .Where(p => Path.GetFileName(p) is not ("desktop.ini" or "Thumbs.db"))
                .ToList();
        }
        catch (Exception ex) { Log.Error("Listing the storage folder failed", ex); return []; }
    }

    public enum Outcome { Moved, InUse, Failed }

    private readonly HashSet<string> _asides = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Put aside by <see cref="SetAside"/>: the caller is about to recycle it.</summary>
    public bool IsAside(string path) => _asides.Contains(path);

    /// <summary>The caller is done with it: recycled, or it couldn't be.</summary>
    public void ForgetAside(string aside) => _asides.Remove(aside);

    /// <summary>
    /// Paths some fence entry still names (e.g. an entry for a deleted file, kept so it can come back).
    /// A new item must never be given such a name, or it would silently take over that entry.
    /// </summary>
    public Func<string, bool> IsClaimed { get; set; } = _ => false;

    /// <summary>
    /// Invoked right before an internal same-folder rename (e.g. SetAside / RestoreAside) so the
    /// shell change watcher does not mistake it for a user rename and rewrite the fence entry.
    /// </summary>
    public Action<string, string>? OnInternalRename { get; set; }

    private bool Taken(string path) => Exists(path) || IsClaimed(path);

    /// <summary>Moves a desktop item into storage under <paramref name="targetFileName"/>. On success <paramref name="stored"/> is its new identity.</summary>
    public Outcome MoveInAs(string desktopName, string targetFileName, out string stored)
    {
        string target = Path.Combine(Dir, targetFileName);
        // A stored item with the same name can exist (two different "New Text Document.txt" fenced at
        // different times): never overwrite, pick "name (2).ext" like Explorer does.
        stored = Taken(target) ? UniqueName(Dir, targetFileName) : target;
        bool isDir = Directory.Exists(desktopName);
        if (!Native.MoveFileEx(desktopName, stored, 0))
        {
            int err = Marshal.GetLastPInvokeError();
            return err is 32 or 33 or 5 ? Outcome.InUse : Outcome.Failed; // sharing/lock violation, access denied
        }
        Notify(isDir, removed: desktopName, added: stored);
        return Outcome.Moved;
    }

    /// <summary>Moves a desktop item into storage. On success <paramref name="stored"/> is its new identity.</summary>
    public Outcome MoveIn(string desktopName, out string stored) =>
        MoveInAs(desktopName, Path.GetFileName(desktopName), out stored);

    /// <summary>
    /// Moves a stored item back to the desktop. Returns its desktop path, or null if it could not be
    /// moved (in use). Check <see cref="Exists"/> first to tell "gone" from "failed".
    /// </summary>
    public string? MoveOut(string stored)
    {
        if (!Exists(stored)) return null;
        string name = Path.GetFileName(stored);
        string target = Path.Combine(DesktopDir, name);
        if (Taken(target)) target = UniqueName(DesktopDir, name); // never overwrite a desktop file
        bool isDir = Directory.Exists(stored);
        if (!Native.MoveFileEx(stored, target, 0))
        {
            Log.Error($"Could not move {stored} back to the desktop (error {Marshal.GetLastPInvokeError()}).");
            return null;
        }
        Notify(isDir, removed: stored, added: target);
        return target;
    }

    /// <summary>
    /// Moves a stored item aside inside the storage folder so the caller can recycle it safely.
    /// </summary>
    public Outcome SetAside(string stored, out string aside)
    {
        bool isDir = Directory.Exists(stored);
        string asideName = isDir
            ? Path.GetFileName(stored) + " (old)"
            : Path.GetFileNameWithoutExtension(stored) + " (old)" + Path.GetExtension(stored);
        string candidate = Path.Combine(Dir, asideName);
        aside = Taken(candidate) ? UniqueName(Dir, asideName) : candidate;
        OnInternalRename?.Invoke(stored, aside);
        if (!Native.MoveFileEx(stored, aside, 0))
        {
            int err = Marshal.GetLastPInvokeError();
            return err is 32 or 33 or 5 ? Outcome.InUse : Outcome.Failed;
        }
        _asides.Add(aside);
        return Outcome.Moved;
    }

    /// <summary>Restores a previously set-aside item back to its original path (rollback on failure).</summary>
    public bool RestoreAside(string aside, string original)
    {
        OnInternalRename?.Invoke(aside, original);
        ForgetAside(aside);
        if (Native.MoveFileEx(aside, original, 0)) return true;
        Log.Error($"Could not restore {original} from {aside} (error {Marshal.GetLastPInvokeError()}).");
        return false;
    }

    /// <summary>
    /// Replaces a stored file or folder with an incoming desktop file or folder. Reversible at every
    /// step: the existing item is first set aside (<paramref name="aside"/>; the caller recycles it),
    /// and restored if the incoming item cannot be moved in (e.g. still open in another program).
    /// </summary>
    public Outcome ReplaceItem(string stored, string desktopName, out string aside)
    {
        bool oldIsDir = Directory.Exists(stored);
        bool newIsDir = Directory.Exists(desktopName);
        var setAside = SetAside(stored, out aside);
        if (setAside != Outcome.Moved) return setAside;
        if (!Native.MoveFileEx(desktopName, stored, 0))
        {
            int err = Marshal.GetLastPInvokeError();
            RestoreAside(aside, stored);
            return err is 32 or 33 or 5 ? Outcome.InUse : Outcome.Failed;
        }
        if (oldIsDir != newIsDir)
            Native.SHChangeNotifyPathNoWait(oldIsDir ? ChangeWatcher.SHCNE_RMDIR : ChangeWatcher.SHCNE_DELETE, stored);
        Notify(newIsDir, removed: desktopName, added: stored);
        return Outcome.Moved;
    }

    /// <summary>
    /// Strips the internal " (old)" or " (old) (N)" suffix generated by <see cref="SetAside"/> so
    /// layouts corrupted by pre-0.1.7 SHCNE_RENAMEITEM handling can be healed automatically.
    /// </summary>
    public static bool TryStripAsideSuffix(string path, out string originalPath)
    {
        originalPath = "";
        string? dir;
        try { dir = Path.GetDirectoryName(path); }
        catch (ArgumentException) { return false; }
        if (string.IsNullOrEmpty(dir)) return false;

        string name = Path.GetFileName(path);
        if (TryStripAsideFromStem(name, out string bareName))
        {
            originalPath = Path.Combine(dir, bareName);
            return true;
        }
        string ext = Path.GetExtension(name);
        if (ext.Length > 0 && TryStripAsideFromStem(Path.GetFileNameWithoutExtension(name), out string bareStem))
        {
            originalPath = Path.Combine(dir, bareStem + ext);
            return true;
        }
        return false;
    }

    private static bool TryStripAsideFromStem(string stem, out string bare)
    {
        bare = "";
        if (string.IsNullOrEmpty(stem)) return false;
        string s = stem;
        // Optional trailing " (<digits>)" counter added by UniqueName (e.g. "Telegram (old) (2)").
        if (s[^1] == ')')
        {
            int open = s.LastIndexOf(" (", StringComparison.Ordinal);
            if (open > 0)
            {
                ReadOnlySpan<char> num = s.AsSpan(open + 2, s.Length - open - 3);
                bool digits = !num.IsEmpty;
                foreach (char c in num) if (!char.IsAsciiDigit(c)) { digits = false; break; }
                if (digits) s = s[..open];
            }
        }
        const string marker = " (old)";
        if (!s.EndsWith(marker, StringComparison.OrdinalIgnoreCase) || s.Length <= marker.Length)
            return false;
        bare = s[..^marker.Length];
        return bare.Length > 0;
    }

    /// <summary>
    /// Startup self-heal for layouts where an earlier build rewrote a fence entry to a recycled
    /// "(old)" aside path: re-attaches the entry to the live file in storage (before reconciliation
    /// ejects it) or back to the desktop file if a previous boot already ejected it.
    /// </summary>
    public int RepairCorruptedAsideEntries(IEnumerable<List<string>> fenceItemLists)
    {
        var lists = fenceItemLists.ToList();
        var claimed = new HashSet<string>(lists.SelectMany(l => l), StringComparer.OrdinalIgnoreCase);
        int repaired = 0;
        foreach (var items in lists)
        {
            for (int i = 0; i < items.Count; i++)
            {
                string p = items[i];
                if (!TryStripAsideSuffix(p, out string orig) || !IsStored(p) || Exists(p)) continue; // cheapest test first
                if (Exists(orig) && !claimed.Contains(orig))
                {
                    items[i] = orig;
                    claimed.Add(orig);
                    repaired++;
                }
                else
                {
                    string onDesk = Path.Combine(DesktopDir, Path.GetFileName(orig));
                    if (Exists(onDesk) && !claimed.Contains(onDesk))
                    {
                        items[i] = onDesk;
                        claimed.Add(onDesk);
                        repaired++;
                    }
                }
            }
        }
        return repaired;
    }

    /// <summary>
    /// Replaces a stored shortcut with a newer one an installer or updater just put on the desktop
    /// (WeChat, QQ and many others recreate their shortcut on every update). Reversible at every step:
    /// the old shortcut is first set aside (<paramref name="aside"/>; the caller recycles it), and put
    /// back if the new one can't be moved in. Returns false if nothing changed.
    /// </summary>
    public bool ReplaceShortcut(string stored, string desktopName, out string aside)
    {
        var outcome = ReplaceItem(stored, desktopName, out aside);
        if (outcome != Outcome.Moved)
        {
            Log.Info($"Could not store the updated shortcut {desktopName} ({outcome}); kept the fenced one.");
            return false;
        }
        return true;
    }

    public static bool IsShortcut(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".lnk" or ".url" or ".appref-ms" or ".website";

    /// <summary>
    /// True when two files differ in content. A pasted copy of a fenced shortcut is byte-identical;
    /// a shortcut recreated by an updater is not (it records the updated target's size and time).
    /// </summary>
    public static bool ContentDiffers(string a, string b) => TryContentDiffers(a, b, out _);

    /// <summary>
    /// Like <see cref="ContentDiffers"/>, but reports <paramref name="locked"/> when either file
    /// cannot be read right now (e.g. an installer is still writing it) so the caller can retry.
    /// </summary>
    public static bool TryContentDiffers(string a, string b, out bool locked)
    {
        locked = false;
        try
        {
            var fa = new FileInfo(a); var fb = new FileInfo(b);
            if (!fa.Exists || !fb.Exists) return false;
            return fa.Length != fb.Length || !File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (IOException) { locked = true; return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>True when the current process can modify/delete <paramref name="path"/> without elevation.</summary>
    public static bool CanModify(string path)
    {
        try
        {
            if (Directory.Exists(path)) return false;
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Explorer's desktop only learns about the change through a notification: file-system level
    // notifications are not reliable on every machine (measured), explicit shell notifications are.
    private static void Notify(bool isDir, string removed, string added)
    {
        Native.SHChangeNotifyPathNoWait(isDir ? ChangeWatcher.SHCNE_RMDIR : ChangeWatcher.SHCNE_DELETE, removed);
        Native.SHChangeNotifyPathNoWait(isDir ? ChangeWatcher.SHCNE_MKDIR : ChangeWatcher.SHCNE_CREATE, added);
    }

    /// <summary>"name (2).ext", "name (3).ext", … — the first one in <paramref name="dir"/> that neither exists nor is claimed.</summary>
    public string UniqueName(string dir, string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
        for (int i = 2; ; i++)
        {
            string p = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!Taken(p)) return p;
        }
    }

    public static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    /// <summary>A fence item for a stored file, resolved without Explorer's desktop view.</summary>
    /// <param name="folder">Its folder, when many items are resolved at once.</param>
    public static DesktopItem? Resolve(string stored, FolderParser? folder = null)
    {
        var pidl = folder?.Parse(Path.GetFileName(stored)) ?? Pidl.FromPath(stored);
        if (pidl is null) return null;
        string display = ShellOps.DisplayName(pidl) ?? Path.GetFileNameWithoutExtension(stored);
        return new DesktopItem(pidl, stored, display, default) { Stored = true };
    }
}
