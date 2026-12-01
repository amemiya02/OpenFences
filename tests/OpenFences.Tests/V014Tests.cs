using OpenFences.Desktop;
using OpenFences.Shell;

namespace OpenFences.Tests;

/// <summary>Storage folder moves: renames on one volume, never overwriting, never losing a file.</summary>
public sealed class DesktopStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "OpenFencesTests-" + Guid.NewGuid().ToString("N"));
    private readonly string _desk, _store;
    private readonly DesktopStorage _s;

    public DesktopStorageTests()
    {
        _desk = Directory.CreateDirectory(Path.Combine(_root, "Desktop")).FullName;
        _store = Directory.CreateDirectory(Path.Combine(_root, "Storage")).FullName;
        _s = new DesktopStorage(_desk, _store);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string DeskFile(string name, string content = "x")
    {
        string p = Path.Combine(_desk, name);
        File.WriteAllText(p, content);
        return p;
    }

    [Fact]
    public void MoveIn_MovesTheFileAndReturnsItsStoragePath()
    {
        string d = DeskFile("a.txt", "hello");
        Assert.Equal(DesktopStorage.Outcome.Moved, _s.MoveIn(d, out string stored));
        Assert.Equal(Path.Combine(_store, "a.txt"), stored);
        Assert.False(File.Exists(d));
        Assert.Equal("hello", File.ReadAllText(stored));
        Assert.True(_s.IsStored(stored));
    }

    [Fact]
    public void MoveIn_NeverOverwritesAStoredItem()
    {
        File.WriteAllText(Path.Combine(_store, "a.txt"), "old");
        string d = DeskFile("a.txt", "new");
        Assert.Equal(DesktopStorage.Outcome.Moved, _s.MoveIn(d, out string stored));
        Assert.Equal(Path.Combine(_store, "a (2).txt"), stored);
        Assert.Equal("old", File.ReadAllText(Path.Combine(_store, "a.txt")));
        Assert.Equal("new", File.ReadAllText(stored));
    }

    [Fact]
    public void MoveIn_FileInUse_ReportsInUseAndLeavesItAlone()
    {
        string d = DeskFile("open.txt");
        using (new FileStream(d, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            Assert.Equal(DesktopStorage.Outcome.InUse, _s.MoveIn(d, out _));
        Assert.True(File.Exists(d));
    }

    [Fact]
    public void MoveIn_MovesFoldersWithTheirContents()
    {
        string d = Directory.CreateDirectory(Path.Combine(_desk, "Projects")).FullName;
        File.WriteAllText(Path.Combine(d, "inner.txt"), "i");
        Assert.Equal(DesktopStorage.Outcome.Moved, _s.MoveIn(d, out string stored));
        Assert.Equal("i", File.ReadAllText(Path.Combine(stored, "inner.txt")));
        Assert.False(Directory.Exists(d));
    }

    [Fact]
    public void MoveOut_NeverOverwritesADesktopFile()
    {
        string d = DeskFile("a.txt", "fenced");
        _s.MoveIn(d, out string stored);
        DeskFile("a.txt", "created meanwhile");
        string? back = _s.MoveOut(stored);
        Assert.Equal(Path.Combine(_desk, "a (2).txt"), back);
        Assert.Equal("created meanwhile", File.ReadAllText(Path.Combine(_desk, "a.txt")));
        Assert.Equal("fenced", File.ReadAllText(back!));
        Assert.Empty(_s.List());
    }

    [Fact]
    public void Moves_SkipNamesThatAFenceEntryStillClaims()
    {
        // An entry for a deleted file is kept (it may come back); a new file must not take it over.
        string deadStored = Path.Combine(_store, "b.txt"), deadDesk = Path.Combine(_desk, "c.txt");
        _s.IsClaimed = p => p.Equals(deadStored, StringComparison.OrdinalIgnoreCase) || p.Equals(deadDesk, StringComparison.OrdinalIgnoreCase);
        _s.MoveIn(DeskFile("b.txt"), out string stored);
        Assert.Equal(Path.Combine(_store, "b (2).txt"), stored);
        File.WriteAllText(Path.Combine(_store, "c.txt"), "");
        Assert.Equal(Path.Combine(_desk, "c (2).txt"), _s.MoveOut(Path.Combine(_store, "c.txt")));
    }

    [Fact]
    public void ReplaceShortcut_NewOneLocked_KeepsTheFencedOne()
    {
        string stored = Path.Combine(_store, "App.lnk");
        File.WriteAllText(stored, "old");
        string fresh = DeskFile("App.lnk", "new");
        using (new FileStream(fresh, FileMode.Open, FileAccess.Read, FileShare.Read)) // installer still writing
            Assert.False(_s.ReplaceShortcut(stored, fresh, out _));
        Assert.Equal("old", File.ReadAllText(stored));
        Assert.Equal("new", File.ReadAllText(fresh));
        Assert.Equal([stored], _s.List());
    }

    [Fact]
    public void ContentDiffers_TellsAPastedCopyFromAnUpdate()
    {
        string a = DeskFile("a.lnk", "same"), b = Path.Combine(_store, "a.lnk");
        File.WriteAllText(b, "same");
        Assert.False(DesktopStorage.ContentDiffers(a, b));
        File.WriteAllText(b, "updated target");
        Assert.True(DesktopStorage.ContentDiffers(a, b));
    }

    [Fact]
    public void MoveOut_MissingItem_ReturnsNull()
    {
        Assert.Null(_s.MoveOut(Path.Combine(_store, "gone.txt")));
    }

    [Fact]
    public void IsMovable_OnlyRealItemsDirectlyInTheDesktopFolder()
    {
        string d = DeskFile("a.lnk");
        Assert.True(_s.IsMovable(d));
        Assert.False(_s.IsMovable(Path.Combine(_desk, "missing.txt")));
        Assert.False(_s.IsMovable(@"C:\Users\Public\Desktop\Shared.lnk"));
        Assert.False(_s.IsMovable("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}")); // This PC
        Assert.False(_s.IsMovable(Path.Combine(_store, "a.lnk")));
    }

    [Fact]
    public void StorageInsideTheDesktop_IsNeverMovedIntoItself()
    {
        string inner = Directory.CreateDirectory(Path.Combine(_desk, ".OpenFences")).FullName;
        var s = new DesktopStorage(_desk, inner, inside: true);
        Assert.False(s.IsMovable(inner));
    }

    [Fact]
    public void List_SkipsShellMetadataFiles()
    {
        File.WriteAllText(Path.Combine(_store, "desktop.ini"), "");
        File.WriteAllText(Path.Combine(_store, "real.txt"), "");
        Assert.Equal([Path.Combine(_store, "real.txt")], _s.List());
    }

    [Theory]
    [InlineData("WeChat.lnk", true)]
    [InlineData("site.URL", true)]
    [InlineData("notes.txt", false)]
    [InlineData("Folder", false)]
    public void IsShortcut(string name, bool expected) => Assert.Equal(expected, DesktopStorage.IsShortcut(name));

    [Fact]
    public void Resolve_GivesAStoredItemKeyedByItsStoragePath()
    {
        string p = Path.Combine(_store, "doc.txt");
        File.WriteAllText(p, "");
        var item = DesktopStorage.Resolve(p);
        Assert.NotNull(item);
        Assert.True(item.Stored);
        Assert.Equal(p, item.ParsingName);
        Assert.Equal(p, ShellOps.ParsingName(item.Pidl), ignoreCase: true);
    }
}

public sealed class PidlTests
{
    [Fact]
    public void ParentAndLast_RecombineToTheOriginal()
    {
        string f = Path.GetTempFileName();
        try
        {
            var pidl = Pidl.FromPath(f)!;
            Assert.False(pidl.IsDesktopChild);
            Assert.False(pidl.Parent.IsEmpty);
            Assert.True(pidl.Last.IsDesktopChild);
            Assert.Equal(pidl, Pidl.Combine(pidl.Parent, pidl.Last));
            Assert.Equal(Path.GetDirectoryName(f), ShellOps.ParsingName(pidl.Parent), ignoreCase: true);
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void DesktopChild_HasTheEmptyPidlAsParent()
    {
        var thisPc = Pidl.FromPath("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}")!;
        Assert.True(thisPc.IsDesktopChild);
        Assert.True(thisPc.Parent.IsEmpty);
        Assert.Equal(thisPc, thisPc.Last);
    }
}

/// <summary>Shell operations on items that live in a normal folder (the storage folder), not the desktop root.</summary>
public sealed class StoredItemShellOpsTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "OpenFencesTests-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private Pidl File(string name)
    {
        string p = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(p, "x");
        return Pidl.FromPath(p)!;
    }

    [Fact]
    public void ContextMenu_IsAvailableForStoredItems()
    {
        var cm = ShellOps.GetContextMenu([File("a.txt"), File("b.txt")], 0);
        Assert.NotNull(cm);
        OpenFences.Interop.ComHelper.Dispose(cm);
    }

    [Fact]
    public void DataObject_ForStoredItems_CarriesTheirPaths()
    {
        var a = File("a.txt");
        nint data = ShellOps.GetDataObject([a], 0);
        Assert.NotEqual(0, data);
        try { Assert.Equal([Path.Combine(_dir, "a.txt")], ShellOps.NamesFromDataObject(data)); }
        finally { System.Runtime.InteropServices.Marshal.Release(data); }
    }

    [Fact]
    public void Rename_StoredItem_ReturnsTheNewAbsoluteItem()
    {
        var a = File("old.txt");
        // Type the name the way the rename box shows it: without the extension when Explorer hides them.
        string shown = ShellOps.DisplayName(a)!;
        var renamed = ShellOps.Rename(a, shown.Replace("old", "new"), 0);
        Assert.NotNull(renamed);
        Assert.Equal(Path.Combine(_dir, "new.txt"), ShellOps.ParsingName(renamed!), ignoreCase: true);
        Assert.True(System.IO.File.Exists(Path.Combine(_dir, "new.txt")));
    }
}
