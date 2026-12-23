using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Rendering;
using OpenFences.Shell;

namespace OpenFences.Tests;

/// <summary>Which picture stands for an item, while files change and the shell takes its time.</summary>
public class ItemIconsTests
{
    private static readonly Pidl s_pidl = Pidl.FromPath(Path.GetTempPath())!;
    private readonly List<(int Size, Action<Picture?> Done)> _asked = [];
    private readonly List<string> _changed = [];
    private readonly ItemIcons _icons;

    public ItemIconsTests() => _icons = new ItemIcons((_, size, done) => _asked.Add((size, done)), _changed.Add);

    private static Picture Px(byte v) => new(1, 1, [v, v, v, 255]);
    private static DesktopItem Item(string path) => new(s_pidl, path, Path.GetFileName(path), default);

    private byte? Shown(string path, int size = 48) => _icons.Get(Item(path), size)?.Bgra[0];
    private void Answer(int request, byte? v) => _asked[request].Done(v is { } b ? Px(b) : null);

    [Fact]
    public void An_icon_is_asked_for_once_and_stays_until_its_successor_is_there()
    {
        Assert.Null(Shown(@"C:\a.lnk"));
        Assert.Null(Shown(@"C:\A.LNK"));
        Assert.Single(_asked);
        Answer(0, 1);
        Assert.Equal([@"C:\a.lnk"], _changed);
        Assert.Equal<byte?>(1, Shown(@"C:\a.lnk"));

        _icons.Renew(@"C:\a.lnk");
        Assert.Equal<byte?>(1, Shown(@"C:\a.lnk")); // no hole while it is extracted again
        Assert.Equal(2, _asked.Count);
        Answer(1, 2);
        Assert.Equal<byte?>(2, Shown(@"C:\a.lnk"));
        Assert.Equal(2, _asked.Count);
        Assert.Equal(0, _icons.Outstanding);
    }

    [Fact]
    public void A_late_answer_about_the_file_before_does_not_count()
    {
        Shown(@"C:\a.lnk");
        _icons.Renew(@"C:\a.lnk");
        Shown(@"C:\a.lnk");
        Answer(1, 2);
        Answer(0, 1);
        Assert.Equal<byte?>(2, Shown(@"C:\a.lnk"));

        _icons.Forget(@"C:\a.lnk"); // another file has this name now
        Assert.Null(Shown(@"C:\a.lnk"));
        Answer(2, 3);
        Assert.Equal<byte?>(3, Shown(@"C:\a.lnk"));
    }

    /// <summary>Those on the desktop are asked for at every refresh.</summary>
    [Fact]
    public void Where_a_shortcut_leads_is_read_again_only_when_it_was_written()
    {
        string lnk = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.lnk");
        try
        {
            string? Target(DateTime written) => Path.GetFileName(_icons.ReadTarget(lnk, written).Target?.TargetPath);
            TestShell.CreateShortcut(lnk, Path.Combine(Environment.SystemDirectory, "notepad.exe"));
            Assert.Equal("notepad.exe", Target(new DateTime(1)));
            TestShell.CreateShortcut(lnk, Path.Combine(Environment.SystemDirectory, "cmd.exe"));
            Assert.Equal("notepad.exe", Target(new DateTime(1)));
            Assert.Equal("cmd.exe", Target(new DateTime(2)));
        }
        finally { File.Delete(lnk); }
    }

    [Fact]
    public void A_failed_extraction_keeps_what_was_there_and_is_not_repeated_for_every_frame()
    {
        Shown("a");
        Answer(0, 1);
        _icons.Renew("a");
        Shown("a");
        Answer(1, null);
        Assert.Equal<byte?>(1, Shown("a"));
        Assert.Equal(2, _asked.Count);
        Assert.Empty(_icons.ForCache(_ => true)); // may be the picture of the file before
    }

    [Fact]
    public void A_moved_file_takes_its_icon_along()
    {
        Shown(@"C:\Desktop\a"); Shown(@"C:\Desktop\a", 32);
        Answer(0, 1); Answer(1, 2);
        _icons.Renamed(@"C:\Desktop\a", @"C:\Storage\a", keep: true);
        Assert.Equal<byte?>(1, Shown(@"C:\Storage\a"));
        Assert.Equal<byte?>(2, Shown(@"C:\Storage\a", 32));
        Assert.Null(Shown(@"C:\Desktop\a"));

        _icons.Renamed(@"C:\Storage\a", @"C:\Storage\b", keep: false); // b is another file, which replaced it
        Assert.Null(Shown(@"C:\Storage\b"));
    }

    [Fact]
    public void Icons_of_the_last_session_are_shown_unless_the_item_changed_since()
    {
        var facts = new ItemFacts("a", 1, null, false, 77);
        _icons.Forget("b");
        _icons.TakePrefetched(facts, [(48, Px(9))]);
        _icons.TakePrefetched(facts with { Path = "b" }, [(48, Px(9))]);
        Assert.Equal((9, null), (Shown("a"), Shown("b")));
        Assert.Equal(2, _asked.Count); // both are extracted in any case
        Assert.Equal([("a", 77L)], _icons.ForCache(_ => true).Select(i => (i.Name, i.Stamp!.Value)));
        Assert.Empty(_icons.ForCache(n => n != "a"));
    }

    [Fact]
    public void Only_changed_files_get_a_new_icon()
    {
        string dir = Directory.CreateTempSubdirectory("OpenFencesIcons-").FullName;
        try
        {
            string a = Path.Combine(dir, "a.txt"), b = Path.Combine(dir, "b.txt");
            File.WriteAllText(a, "a"); File.WriteAllText(b, "b");
            Shown(a); Shown(b);
            Answer(0, 1); Answer(1, 2);
            void Check() => _icons.CheckFilesAsync(() => [a, b]).GetAwaiter().GetResult();
            Check();
            _changed.Clear();
            Check();
            Assert.Empty(_changed);
            File.WriteAllText(a, "changed");
            Check();
            Assert.Equal([a], _changed);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
