using OpenFences.App;
using OpenFences.Core;
using OpenFences.Interop;
using OpenFences.Model;

namespace OpenFences.Desktop;

/// <summary>
/// Puts items into fences. When a fence has a file of that name already, the user decides: replace it, keep
/// both or skip. UI thread.
/// </summary>
/// <param name="ask">Shows the question, which lets messages in.</param>
/// <param name="stored">Fences have new items: move them into storage, or park them.</param>
/// <param name="notReplaced">Tells the user about files that stay on the desktop, because one of the two is in use.</param>
internal sealed class Adoption(Workspace space, SynchronizationContext ui, Func<NameConflict, ConflictChoice> ask, Action stored, Action<List<string>> notReplaced)
{
    private bool _asking;
    private readonly Queue<Action> _waiting = new();

    /// <param name="index">Position among the items the fence shows.</param>
    public void Adopt(IReadOnlyList<string> names, FenceModel fence, int index)
    {
        if (fence.IsPortal || names.Count == 0) return; // shows a folder; never owns files
        var shown = space.ItemsOf(fence); // without those that aren't there right now
        space.Document.Place(names, fence, index >= shown.Count ? fence.Items.Count : fence.Items.IndexOf(shown[index].ParsingName));
        space.NotifyChanged();
        stored();
    }

    /// <summary>
    /// Items dragged from the desktop, or found there. Questions wait until the drop has returned, so
    /// Explorer's drag loop is never held up by a dialog.
    /// </summary>
    /// <param name="record">Runs the change so that it can be taken back.</param>
    public void AdoptFromDesktop(IReadOnlyList<string> names, FenceModel fence, int index, Action<Action> record)
    {
        var shown = names.Where(IsShownByPortal).ToList();
        if (shown.Count > 0)
        {
            ExplainPortalFolders(shown);
            names = names.Except(shown).ToList();
        }
        if (names.Count == 0) return;
        if (names.Any(n => space.NamesakeOf(n) is not null)) ui.Post(_ => AskAndAdopt(names, fence, index, record), null);
        else record(() =>
        {
            space.DropDeadNamesakes(names);
            Adopt(names, fence, index);
        });
    }

    /// <summary>
    /// All questions come first. While one is on screen anything can happen, the end of the session included,
    /// and no file may be between two places then. Another drop with questions waits for its turn, or its
    /// answers could be about files that this one has just replaced.
    /// </summary>
    private void AskAndAdopt(IReadOnlyList<string> names, FenceModel fence, int index, Action<Action> record)
    {
        if (_asking) { _waiting.Enqueue(() => AskAndAdopt(names, fence, index, record)); return; }
        _asking = true;
        try
        {
            var agreed = Ask(names, fence);
            if (agreed.Count == 0 || space.Ended || !space.Document.Fences.Contains(fence)) return;
            List<string> replaced = [], busy = [];
            record(() => Take(agreed, fence, index, replaced, busy));
            space.Recycle(replaced);
            if (busy.Count > 0) notReplaced(busy);
        }
        finally
        {
            _asking = false;
            if (_waiting.TryDequeue(out var next)) ui.Post(_ => next(), null);
        }
    }

    /// <summary>What to take, and whether it replaces the file of that name.</summary>
    private List<(string Name, bool Replace)> Ask(IReadOnlyList<string> names, FenceModel fence)
    {
        var agreed = new List<(string, bool)>();
        int left = names.Count(n => space.NamesakeOf(n) is not null);
        ConflictAction? forAll = null;
        foreach (var n in names)
        {
            if (space.Ended || !space.Document.Fences.Contains(fence)) break;
            if (space.NamesakeOf(n) is not { } old) { agreed.Add((n, false)); continue; }
            if (forAll is not { } action)
            {
                string both = Path.GetFileName(space.Storage!.UniqueName(space.Storage.Dir, Path.GetFileName(n)));
                var choice = ask(new NameConflict(n, old, space.Document.OwnerOf(old)?.Title, fence.Title, both, left));
                action = choice.Action;
                if (choice.ApplyToAll) forAll = action;
            }
            left--;
            if (action != ConflictAction.Skip) agreed.Add((n, action == ConflictAction.Replace));
        }
        return agreed;
    }

    private void Take(List<(string Name, bool Replace)> agreed, FenceModel fence, int index, List<string> replaced, List<string> busy)
    {
        var adopt = new List<string>();
        var arrived = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (n, replace) in agreed)
        {
            // While the questions were on screen it can have been deleted or taken by another fence, or a portal shows it now.
            if ((Workspace.IsFile(n) && !DesktopStorage.Exists(n)) || IsShownByPortal(n)) continue;
            // The question was not about a file of that name that has just come in itself, from the other desktop folder.
            if (replace && space.NamesakeOf(n) is { } old && !arrived.Contains(old))
            {
                if (space.Replace(old, n, keepName: true, replaced, out string now) != DesktopStorage.Outcome.Moved) { busy.Add(n); continue; }
                arrived.Add(now);
                if (!fence.Items.Contains(now)) adopt.Add(now);
                continue;
            }
            space.DropDeadNamesakes([n]);
            adopt.Add(n);
        }
        if (replaced.Count > 0)
        {
            space.Save();
            space.Rescan();
            space.NotifyChanged();
            stored();
        }
        Adopt(adopt, fence, index);
    }

    /// <summary>These stay on the desktop: a portal would lose its folder, and can't follow it into the storage folder.</summary>
    public void ExplainPortalFolders(IReadOnlyList<string> folders) => ui.Post(_ => Native.MessageBoxW(0,
        L.T("A folder portal shows this folder, or one inside it. In a fence the portal would lose it, so it stays on the desktop:\n\n{0}",
            string.Join("\n", folders.Select(Path.GetFileName))),
        "OpenFences", Native.MB_ICONINFORMATION | Native.MB_SETFOREGROUND), null);

    /// <summary>A portal shows this folder or one inside it: moving it would break that portal.</summary>
    public bool IsShownByPortal(string folder) => space.Document.Fences.Any(m => Shows(m, folder));

    internal static bool Shows(FenceModel m, string folder) =>
        m.FolderPath is { } shown && (shown + "\\").StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
}
