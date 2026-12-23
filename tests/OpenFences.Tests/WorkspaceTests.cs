using System.Collections.Concurrent;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Fences;
using OpenFences.Model;

namespace OpenFences.Tests;

/// <summary>Real files between a desktop, a storage folder and fences.</summary>
public sealed class WorkspaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("OpenFencesSpace-").FullName;
    private readonly string _desktop, _storage;
    private readonly LayoutDocument _doc = new() { Fences = [new FenceModel { Title = "1" }, new FenceModel { Title = "2" }] };
    private readonly Workspace _space;
    private readonly Pump _ui = new();
    private readonly List<string> _recycled = [], _inUse = [];
    private Func<NameConflict, ConflictChoice> _answer = _ => throw new InvalidOperationException("no question expected");
    private readonly Adoption _adoption;

    private sealed class Pump : SynchronizationContext
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue(() => d(state));
        public void Run() { while (_queue.TryDequeue(out var a)) a(); }
    }

    public WorkspaceTests()
    {
        _desktop = Directory.CreateDirectory(Path.Combine(_root, "Desktop")).FullName;
        _storage = Directory.CreateDirectory(Path.Combine(_root, "Storage")).FullName;
        _space = new Workspace(new LayoutStore(Path.Combine(_root, "layout.json")), _doc, Recycle);
        _space.Open(new DesktopStorage(_desktop, _storage));
        _adoption = new Adoption(_space, _ui, c => _answer(c), () => _space.StoreFenced(), _inUse.AddRange);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private bool Recycle(string path)
    {
        _recycled.Add(File.ReadAllText(path));
        File.Delete(path);
        return true;
    }

    private string Desk(string name, string text = "x") { string p = Path.Combine(_desktop, name); File.WriteAllText(p, text); return p; }
    private string Stored(string name) => Path.Combine(_storage, name);
    private string In(int fence) => string.Join(",", _doc.Fences[fence].Items.Select(Path.GetFileName));
    private string Files(string dir) => string.Join(",", Directory.GetFileSystemEntries(dir).Select(p => Path.GetFileName(p) + "=" + File.ReadAllText(p)).Order());

    private void Adopt(int fence, int index, params string[] files)
    {
        _adoption.AdoptFromDesktop(files, _doc.Fences[fence], index, change => change());
        _ui.Run();
    }

    [Fact]
    public void A_desktop_file_moves_into_storage_and_back()
    {
        string a = Desk("a.txt", "a"), b = Desk("b.txt", "b");
        Adopt(0, 0, a);
        Adopt(0, 0, b);
        Assert.Equal(("b.txt,a.txt", "", "a.txt=a,b.txt=b"), (In(0), Files(_desktop), Files(_storage)));
        Assert.Equal(["b.txt", "a.txt"], _space.ItemsOf(_doc.Fences[0]).Select(i => Path.GetFileName(i.ParsingName)));
        Assert.Contains("Storage", File.ReadAllText(Path.Combine(_root, "layout.json"))); // the only record of who owns what

        var (back, stuck) = _space.ReturnToDesktop([Stored("a.txt")]);
        Assert.Equal([a], back);
        Assert.Empty(stuck);
        Assert.Equal(("a.txt=a", "b.txt=b"), (Files(_desktop), Files(_storage)));
    }

    [Fact]
    public void A_file_that_is_open_elsewhere_keeps_its_place_in_the_fence()
    {
        Adopt(0, 0, Desk("a.txt"));
        using (new FileStream(Stored("a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal([Stored("a.txt")], _space.ReturnToDesktop([Stored("a.txt")]).Stuck);
        Assert.Equal("a.txt", In(0));
        Assert.True(File.Exists(Stored("a.txt")));
    }

    [Theory]
    [InlineData(ConflictAction.Replace, "a.txt=new", "old", "", "a.txt")]
    [InlineData(ConflictAction.KeepBoth, "a (2).txt=new,a.txt=old", "", "", "a.txt,a (2).txt")]
    [InlineData(ConflictAction.Skip, "a.txt=old", "", "a.txt=new", "a.txt")]
    public void The_user_decides_about_files_of_the_same_name(ConflictAction action, string storage, string recycled, string desktop, string fence)
    {
        Adopt(0, 0, Desk("a.txt", "old"));
        _answer = c => { Assert.Equal("1", c.ExistingFenceTitle); return new ConflictChoice(action, false); };
        Adopt(0, 99, Desk("a.txt", "new"));
        Assert.Equal((storage, recycled, desktop, fence), (Files(_storage), string.Join(",", _recycled), Files(_desktop), In(0)));
    }

    /// <summary>
    /// Up to 0.2.0 the files already replaced by then stayed in storage under their "(old)" name, and came
    /// back to the desktop as strangers. Now nothing moves until all questions are answered.
    /// </summary>
    [Theory, InlineData(true), InlineData(false)]
    public void An_interrupted_series_of_questions_leaves_nothing_behind(bool fenceRemoved)
    {
        Adopt(0, 0, Desk("a.txt", "old a"), Desk("b.txt", "old b"));
        int questions = 0;
        _answer = _ =>
        {
            Assert.Equal("a.txt=old a,b.txt=old b", Files(_storage));
            if (++questions == 2) { if (fenceRemoved) _doc.Fences.RemoveAt(1); else _space.End(); }
            return new ConflictChoice(ConflictAction.Replace, false);
        };
        Adopt(1, 0, Desk("a.txt", "new a"), Desk("b.txt", "new b"), Desk("c.txt", "c"));
        Assert.Equal(2, questions);
        Assert.Equal(("a.txt=old a,b.txt=old b", "a.txt=new a,b.txt=new b,c.txt=c"), (Files(_storage), Files(_desktop)));
        Assert.Empty(_recycled);
    }

    /// <summary>What happens in the fences while a question is on screen isn't part of the step that it belongs to.</summary>
    [Fact]
    public void Undo_after_a_question_takes_back_that_drop_only()
    {
        var history = new LayoutHistory(_doc);
        Adopt(0, 0, Desk("a.txt", "old"));
        _answer = _ =>
        {
            Adopt(1, 0, Desk("collected.txt")); // meanwhile
            return new ConflictChoice(ConflictAction.KeepBoth, false);
        };
        _adoption.AdoptFromDesktop([Desk("a.txt", "new")], _doc.Fences[1], 0, change => history.Record("adopt", change));
        _ui.Run();
        Assert.Equal("a (2).txt,collected.txt", In(1));
        var released = new List<string?>();
        history.Undo(DesktopStorage.Exists, names => { released.AddRange(names.Select(Path.GetFileName)); foreach (var n in names) _doc.Release(n); });
        Assert.Equal(["a (2).txt"], released);
        Assert.Equal("collected.txt", In(1));
    }

    /// <summary>The user's and the Public Desktop can have a file of the same name. Neither replaces the other.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public void Only_the_file_that_the_question_was_about_is_replaced(bool publicFirst)
    {
        Adopt(0, 0, Desk("a.txt", "old"));
        string mine = Desk("a.txt", "mine"), common = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "Public")).FullName, "a.txt");
        File.WriteAllText(common, "public");
        _answer = _ => new ConflictChoice(ConflictAction.Replace, true);
        Adopt(0, 99, publicFirst ? [common, mine] : [mine, common]);
        Assert.Equal(["old"], _recycled);
        Assert.Equal(("a.txt=mine", "a.txt,a.txt"), (Files(_storage), In(0)));
        Assert.True(_doc.Fences[0].Items.All(File.Exists));
    }

    [Fact]
    public void A_second_drop_with_questions_waits_for_the_first()
    {
        Adopt(0, 0, Desk("a.txt", "old"));
        var asked = new List<string>();
        _answer = c =>
        {
            asked.Add($"{File.ReadAllText(c.IncomingPath)} for {File.ReadAllText(c.ExistingPath)}");
            string other = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "Other")).FullName, "a.txt");
            if (asked.Count == 1) { File.WriteAllText(other, "second"); Adopt(1, 0, other); }
            return new ConflictChoice(ConflictAction.Replace, false);
        };
        Adopt(0, 0, Desk("a.txt", "first"));
        Assert.Equal(["first for old", "second for first"], asked);
        Assert.Equal(["old", "first"], _recycled);
        Assert.Equal(("", "a.txt"), (In(0), In(1)));
    }

    /// <summary>An entry without a file would take the next desktop file of that name into the fence.</summary>
    [Fact]
    public void A_file_that_goes_away_during_a_question_leaves_no_entry()
    {
        Adopt(0, 0, Desk("a.txt", "old"));
        string b = Desk("b.txt");
        _answer = _ => { File.Delete(Path.Combine(_desktop, "a.txt")); File.Delete(b); return new ConflictChoice(ConflictAction.KeepBoth, false); };
        Adopt(1, 0, b, Desk("a.txt", "new"));
        Assert.Equal(("a.txt", ""), (In(0), In(1)));
    }

    /// <summary>The questions are about files that can be gone, or have company, by the time all are answered.</summary>
    [Fact]
    public void Answers_apply_to_what_is_there_in_the_end()
    {
        Adopt(0, 0, Desk("a.txt", "old a"), Desk("b.txt", "old b"));
        _answer = c =>
        {
            if (c.IncomingPath.EndsWith("b.txt")) { File.Delete(Path.Combine(_desktop, "a.txt")); File.Delete(Stored("b.txt")); }
            return new ConflictChoice(ConflictAction.Replace, false);
        };
        Adopt(0, 99, Desk("a.txt", "new a"), Desk("b.txt", "new b"));
        Assert.Equal(("a.txt=old a,b.txt=new b", "", "a.txt,b.txt"), (Files(_storage), Files(_desktop), In(0)));
        Assert.Empty(_recycled);
        Assert.Empty(_inUse);
    }

    [Fact]
    public void Undoing_an_adoption_and_a_release_moves_the_files_along()
    {
        var history = new LayoutHistory(_doc);
        _space.Renamed += (from, to, _) => history.Renamed(from, to);
        void Release(IReadOnlyList<string> names)
        {
            var (back, _) = _space.ReturnToDesktop(names);
            foreach (var n in names.Concat(back)) _doc.Release(n);
        }
        void Undo() { history.Undo(DesktopStorage.Exists, Release); _space.StoreFenced(); }

        _adoption.AdoptFromDesktop([Desk("a.txt"), Desk("b.txt")], _doc.Fences[0], 0, change => history.Record("adopt", change));
        history.Record("release", () => Release([Stored("a.txt")]));
        Assert.Equal(("b.txt", "a.txt=x"), (In(0), Files(_desktop)));
        Undo();
        Assert.Equal(("a.txt,b.txt", ""), (In(0), Files(_desktop)));
        Undo();
        Assert.Equal(("", "a.txt=x,b.txt=x", ""), (In(0), Files(_desktop), Files(_storage)));
    }

    [Fact]
    public void Everything_returns_at_the_end_and_nothing_goes_into_storage_afterwards()
    {
        Adopt(0, 0, Desk("a.txt"), Desk("b.txt"));
        string late = Desk("late.txt");
        _space.End();
        Assert.Empty(_space.ReturnAll());
        _doc.Fences[1].Items.Add(late);
        Assert.False(_space.StoreFenced());
        Assert.Equal(("a.txt=x,b.txt=x,late.txt=x", ""), (Files(_desktop), Files(_storage)));
        Assert.All(_doc.AllItems, p => Assert.Equal(_desktop, Path.GetDirectoryName(p)));
    }

    // ---- where fences are ------------------------------------------------------------------------

    /// <summary>
    /// Up to 0.2.0 the new scaling was written to the layout without the new size, so that every change of
    /// the display's scaling and back made the fences smaller.
    /// </summary>
    [Fact]
    public void Changing_the_display_scaling_and_back_leaves_fences_as_they_were()
    {
        static MonitorDesc[] At(uint dpi) => [new(@"\\.\DISPLAY1", new(0, 0, 2560, 1440), new(0, 0, 2560, 1392), dpi, true)];
        var place = new RectI(2000, 100, 400, 300);
        var m = new FenceModel { Bounds = place, Monitor = @"\\.\DISPLAY1", MonitorWorkArea = new(0, 0, 2560, 1392), Dpi = 96 };
        for (int i = 0; i < 3; i++)
        {
            var (large, dpi) = FenceManager.Locate(m, At(144));
            Assert.Equal((600, 450, 144u), (large.W, large.H, dpi));
            Assert.Equal((place, 96u), FenceManager.Locate(m, At(96)));
        }
        Assert.Equal((place, 96u), (m.Bounds, m.Dpi)); // only the user moves a fence for good
    }

    [Fact]
    public void Requests_never_put_off_work_that_is_due()
    {
        var clock = new RefreshClock();
        Assert.Equal(50, clock.Within(1_000, 50));
        Assert.Equal(20, clock.Within(1_030, 5_000));
        Assert.Equal(10, clock.Changed(1_045));
        clock.Clear();

        Assert.Equal(200, clock.Changed(2_000));
        for (long now = 2_100; now < 2_800; now += 100) Assert.Equal(200, clock.Changed(now)); // still a burst
        Assert.Equal(50, clock.Changed(2_950)); // but a second is enough
        Assert.Equal(10, clock.Within(2_995, 500));
        clock.Clear();
        Assert.Equal(200, clock.Changed(9_000));
    }
}
