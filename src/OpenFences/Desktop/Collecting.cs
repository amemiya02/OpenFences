using OpenFences.App;
using OpenFences.Core;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Shell;

namespace OpenFences.Desktop;

/// <summary>Moves new desktop items into the fences whose rules want them. See <see cref="AutoCollector"/>. UI thread.</summary>
/// <param name="isShownByPortal">Moving this folder would break a portal.</param>
/// <param name="adopt">Puts items at the end of a fence.</param>
/// <param name="again">Asks for the next <see cref="RunAsync"/> in so many milliseconds.</param>
internal sealed class Collecting(Workspace space, ShortcutUpdates shortcuts, Func<string, bool> isShownByPortal,
    Action<IReadOnlyList<string>, FenceModel> adopt, Action<long> again)
{
    private readonly DesktopCollector _collector = new();
    private readonly HashSet<string> _clashLogged = new(StringComparer.OrdinalIgnoreCase);
    private bool _running, _runAgain, _paused;

    /// <summary>False until Explorer's list of icons can be trusted, after it or OpenFences started.</summary>
    public bool Armed => _collector.Armed;

    /// <summary>The fences are hidden: files would vanish from view.</summary>
    public bool Paused
    {
        get => _paused;
        set { _paused = value; if (!value) again(0); }
    }

    public void StartArming() => again(_collector.StartArming());
    public void Disarm() => _collector.Disarm();
    public void Renamed(string from, string to) => _collector.Renamed(from, to);
    /// <summary>Any thread.</summary>
    public void MarkKnown(string path) => _collector.MarkKnown(path);
    public IReadOnlyCollection<string> TakeUnlisted() => _collector.TakeUnlisted();

    public async Task RunAsync()
    {
        if (space.Ended || (Paused && Armed)) return;
        if (_running) { _runAgain = true; return; }
        _running = true;
        try
        {
            var owners = space.Document.Fences.ToList();
            var desktop = Unfenced().Where(p => !Armed || !shortcuts.IsLocked(p)).ToList(); // may be an update of a fenced shortcut
            var fenced = space.Document.AllItems.Where(Workspace.IsFile).ToList();
            nint listView = space.Explorer.ListView;
            bool armed = Armed;
            var (found, recheck, _) = await _collector.RunAsync(Folders(), desktop, fenced, owners.ConvertAll(m => m.Rule), () => IsUserBusyWithIcons(listView));
            if (space.Ended) return;
            if (Armed && !armed && owners.Exists(m => m.Rule.IsActive)) Log.Info("New desktop items are collected from now on.");
            foreach (var g in found.GroupBy(x => owners[x.RuleIndex], x => x.Path))
            {
                // The user may have been quicker while the files were being checked.
                var names = g.Where(p => !space.Document.IsFenced(p) && !_collector.WasMarked(p) && DesktopStorage.Exists(p)).ToList();
                foreach (var p in names.Where(p => space.NamesakeOf(p) is not null && _clashLogged.Add(p)))
                    Log.Info($"'{Path.GetFileName(p)}' stays on the desktop: there is a file of that name in a fence already.");
                names.RemoveAll(p => space.NamesakeOf(p) is not null);
                if (names.Count == 0 || !space.Document.Fences.Contains(g.Key) || !g.Key.Rule.IsActive) continue;
                Log.Info($"Collecting {names.Count} new desktop item(s) into '{g.Key.Title}': {string.Join(", ", names.Select(Path.GetFileName))}");
                space.DropDeadNamesakes(names);
                adopt(names, g.Key);
            }
            if (_runAgain) recheck = recheck > 0 ? Math.Min(recheck, 200) : 200;
            _runAgain = false;
            if (recheck > 0) again(recheck);
        }
        catch (Exception ex) { Log.Error("Collecting new desktop items failed", ex); }
        finally { _running = false; }
    }

    /// <summary>Items that are on the desktop already and that a rule wants, whatever is known about them.</summary>
    public List<string> Matching(CollectRule rule)
    {
        CollectRule[] rules = [rule];
        var desktop = Unfenced().ToList();
        return desktop.Where(p => AutoCollector.BestRule(p, Directory.Exists(p), rules) >= 0 && !AutoCollector.HasPartialSibling(p, desktop)).ToList();
    }

    /// <summary>The user's Desktop folder and the Public Desktop.</summary>
    public List<string> Folders()
    {
        if ((space.Storage?.DesktopDir ?? ShellOps.DesktopDirectory()) is not { } mine) return [];
        return ShellOps.PublicDesktopDirectory() is { } common ? [mine, common] : [mine];
    }

    /// <summary>Files and folders of the user's and the Public Desktop that are in no fence; no virtual items.</summary>
    private IEnumerable<string> Unfenced()
    {
        var folders = Folders();
        return space.OnDesktop.Keys.Where(p => Workspace.IsFile(p) && folders.Contains(Path.GetDirectoryName(p), StringComparer.OrdinalIgnoreCase)
            && !p.Equals(space.Storage?.Dir, StringComparison.OrdinalIgnoreCase)
            && !isShownByPortal(p) && !space.Document.IsFenced(p));
    }

    /// <summary>
    /// Typing a new icon's name, or holding a mouse button (dragging an icon): an item must not vanish
    /// under the user's hands. Runs on a worker thread.
    /// </summary>
    private static bool IsUserBusyWithIcons(nint listView)
    {
        if ((Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0 || (Native.GetAsyncKeyState(Native.VK_RBUTTON) & 0x8000) != 0) return true;
        if (AppPaths.Sandbox || listView == 0) return false;
        return Native.SendMessageTimeoutW(listView, Native.LVM_GETEDITCONTROL, 0, 0, Native.SMTO_ABORTIFHUNG, 200, out nint edit) == 0
               || edit != 0; // no answer: can't tell, so wait
    }
}
