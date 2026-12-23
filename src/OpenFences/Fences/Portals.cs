using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Shell;

namespace OpenFences.Fences;

/// <summary>What each portal fence shows. UI thread.</summary>
/// <param name="changed">A portal shows something else: the paths that are gone from it, and files that changed.</param>
internal sealed class Portals(SynchronizationContext ui, Workspace space, Action<FenceModel, IReadOnlyList<string>, IReadOnlyList<string>> changed) : IDisposable
{
    private readonly Dictionary<Guid, FolderPortal> _open = [];
    private bool _choosing;

    public FolderPortal? Of(FenceModel m) => _open.GetValueOrDefault(m.Id);
    public IReadOnlyCollection<FolderPortal> All => _open.Values;

    /// <summary>Does nothing for other fences.</summary>
    public void Open(FenceModel m)
    {
        if (m.FolderPath is not { } folder) return;
        var storage = StorageFolders();
        _open[m.Id] = new FolderPortal(folder, m.Sort, ui, p => IsForbidden(p, storage), (gone, files) => changed(m, gone, files), storage);
    }

    public void Close(FenceModel m)
    {
        if (!_open.Remove(m.Id, out var portal)) return;
        portal.Dispose();
        changed(m, portal.Items.Select(i => i.ParsingName).ToList(), []);
    }

    /// <summary>
    /// Fenced files must only be reachable through their fence: moved or deleted behind its back in a
    /// portal, they would vanish from it. Runs on worker threads (it resolves links).
    /// </summary>
    internal static bool IsForbidden(string folder, IEnumerable<string> storageFolders) =>
        storageFolders.Any(s => RealPath.IsSameOrInside(folder, s));

    private List<string> StorageFolders()
    {
        var list = new List<string> { DesktopStorage.DefaultDir };
        if (space.Storage is not null) list.Add(space.Storage.Dir);
        if (ShellOps.DesktopDirectory() is { } desktop) list.Add(Path.Combine(desktop, ".OpenFences"));
        if (AppPaths.Sandbox) list.AddRange(SandboxGuard.RealFolders() ?? []);
        return list;
    }

    /// <summary>Asks for a folder. Not called when there is no usable answer.</summary>
    public async Task ChooseAsync(Action<string, string> use)
    {
        if (_choosing || space.Ended) return;
        _choosing = true;
        try
        {
            if (FolderPicker.Show(L.T("Choose the folder to show in the fence")) is not { } chosen) return;
            var storage = StorageFolders();
            if (await Task.Run(() => IsForbidden(chosen.Path, storage)))
                Native.MessageBoxW(0, L.T("OpenFences keeps the files of your fences in this folder, so it can't be shown in a folder portal. Please choose another folder."),
                    "OpenFences", Native.MB_ICONWARNING);
            else if (!space.Ended) use(chosen.Path, chosen.Name);
        }
        catch (Exception ex) { Log.Error("Choosing a folder failed", ex); }
        finally { _choosing = false; }
    }

    public void Dispose()
    {
        foreach (var p in _open.Values) p.Dispose();
        _open.Clear();
    }
}
