using OpenFences.App;
using OpenFences.Core;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;

namespace OpenFences.Fences;

internal sealed partial class FenceWindow
{
    private POINT MenuPoint => new(Body.Right - Metrics.Px(8), Body.Y + Metrics.Title);

    /// <summary>For the selected items, below the one with the focus, or else for the fence.</summary>
    private void ShowMenuByKey()
    {
        if (Selection.Count == 0 || Selection.Focus < 0 || IsRolledUp) { ShowFenceMenu(MenuPoint); return; }
        var icon = Metrics.IconIn(Metrics.Cell(Selection.Focus, (int)MathF.Round(_scrollTarget)));
        ShowItemMenu(new POINT(Body.X + icon.CenterX, Body.Y + icon.CenterY));
    }

    /// <summary>Explorer's own menu.</summary>
    private void ShowItemMenu(POINT at)
    {
        const uint release = 9001;
        var items = SelectedItems();
        if (items.Count == 0) return;
        string? verb;
        int cmd;
        _menuOpen = true;
        try { cmd = ShellMenuHost.Show(Hwnd, items.ConvertAll(i => i.Pidl), at, Model.IsPortal ? [] : [(release, L.T("Remove from fence"))], out verb); }
        finally { _menuOpen = false; }
        if (cmd == release) _mgr.ReleaseToDesktop(items.ConvertAll(i => i.ParsingName), null, this);
        else if (verb == "rename") BeginRenameItem();
        else if (cmd != 0) LookAgain(items, verb);
    }

    private void ShowFenceMenu(POINT at)
    {
        _menuOpen = true;
        Action? run;
        try { run = FenceMenu().Choose(Hwnd, at); }
        finally { _menuOpen = false; }
        run?.Invoke();
    }

    private PopupMenu FenceMenu()
    {
        var menu = new PopupMenu();
        var portal = Portal;
        if (Model.IsPortal)
        {
            menu.Add(L.T("Open folder"), () => { if (portal?.FolderPidl is { } folder) ShellOps.Open(folder, Hwnd); }, enabled: !Unreachable)
                .Add(L.T("Change folder…"), () => _mgr.ChangePortalFolder(this));
            if (portal?.TotalCount > FolderPortal.MaxItems) menu.Note(L.T("Showing the first {0} of {1} items", portal.Items.Count, portal.TotalCount));
            menu.Line();
        }
        menu.Add(L.T("Paste"), Paste, enabled: !Unreachable && ShellOps.CanPaste(), keys: "Ctrl+V");
        if (_mgr.UndoLabel is { } undo) menu.Add(L.T("Undo: {0}", undo), _mgr.Undo, keys: "Ctrl+Z");
        menu.Line()
            .Add(L.T("Rename fence"), BeginRenameFence, keys: "F2")
            .Add(Model.RolledUp ? L.T("Expand") : L.T("Roll up"), ToggleRollUp)
            .Add(L.T("Appearance"), AppearanceMenu())
            .Add(L.T("Sort by"), SortMenu());
        if (!Model.IsPortal) menu.Add(L.T("Collect new desktop items"), CollectMenu(), check: Model.Rule.IsActive);
        return menu.Line()
            .Add(L.T("New fence"), () => _mgr.CreateFence(this))
            .Add(L.T("New folder portal…"), () => _mgr.CreatePortal(this))
            .Line()
            .Add(Model.IsPortal ? L.T("Remove fence (the folder and its files stay as they are)") : L.T("Remove fence (icons return to the desktop)"), () => _mgr.RemoveFence(this));
    }

    private PopupMenu AppearanceMenu()
    {
        void Change(Action change) { change(); _mgr.ScheduleSave(); OnLookChanged(); }

        var transparency = new PopupMenu();
        int[] levels = [0, 20, 40, 60, 80, 100];
        int nearest = levels.MinBy(v => Math.Abs(v - Model.Transparency));
        foreach (int v in levels)
            transparency.Add(v switch { 0 => L.T("Solid"), 100 => L.T("Fully transparent"), _ => $"{v} %" }, () => SetTransparency(v), check: v == nearest);
        transparency.Line().Note(L.T("Ctrl + mouse wheel to fine-tune ({0} %)", Model.Transparency));

        var colors = new PopupMenu();
        string[] names =
        [
            L.T("Default"), L.T("Blue"), L.T("Teal"), L.T("Green"), L.T("Yellow"),
            L.T("Orange"), L.T("Red"), L.T("Pink"), L.T("Purple"),
        ];
        foreach (var (name, color) in names.Zip([null, .. Theme.FenceColors]))
            colors.Add(name, () => Change(() => Model.Tint = color), check: string.Equals(color, Model.Tint, StringComparison.OrdinalIgnoreCase));

        var sizes = new PopupMenu();
        foreach (var (name, size) in new[] { (L.T("Match desktop"), 0), (L.T("Small"), 32), (L.T("Medium"), 48), (L.T("Large"), 64), (L.T("Extra large"), 96) })
            sizes.Add(name, () => Change(() => Model.IconSize = size), check: Model.IconSize == size);

        return new PopupMenu()
            .Add(L.T("Transparency"), transparency)
            .Add(L.T("Color"), colors)
            .Add(L.T("Icon size"), sizes)
            .Line()
            .Add(L.T("Apply to all fences"), () => _mgr.ApplyLookToAll(Model));
    }

    /// <summary>A normal fence is sorted once; a portal stays sorted.</summary>
    private PopupMenu SortMenu()
    {
        var menu = new PopupMenu();
        foreach (var (name, mode) in new[] { (L.T("Name"), SortMode.Name), (L.T("Type"), SortMode.Type), (L.T("Date modified"), SortMode.Modified) })
            menu.Add(name, () => _mgr.SortBy(this, mode), check: Model.IsPortal && Model.Sort == mode);
        return menu;
    }

    private PopupMenu CollectMenu()
    {
        var menu = new PopupMenu();
        (string, ItemKinds)[] kinds =
        [
            (L.T("Apps and shortcuts"), ItemKinds.Apps), (L.T("Folders"), ItemKinds.Folders), (L.T("Documents"), ItemKinds.Documents), (L.T("Pictures"), ItemKinds.Pictures),
            (L.T("Videos"), ItemKinds.Videos), (L.T("Music"), ItemKinds.Music), (L.T("Archives"), ItemKinds.Archives), (L.T("Other files"), ItemKinds.Other),
        ];
        foreach (var (name, kind) in kinds)
            menu.Add(name, () => { Model.Collect ^= kind; _mgr.ScheduleSave(); Render(); }, check: (Model.Collect & kind) != 0);
        return menu.Line()
            .Add(Model.CollectPattern is { } p ? L.T("Name pattern: {0}", p) : L.T("Name pattern…"), BeginEditCollectPattern, check: Model.CollectPattern is not null)
            .Line()
            .Add(L.T("Collect matching items now"), () => _mgr.CollectNow(this), enabled: Model.Rule.IsActive);
    }
}
