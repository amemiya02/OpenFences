using OpenFences.Model;

namespace OpenFences.Tests;

public class UndoTests
{
    private readonly LayoutDocument _doc = new();
    private readonly LayoutHistory _history;
    private readonly HashSet<string> _gone = [];
    private readonly List<string> _released = [];

    public UndoTests()
    {
        _doc.Fences.Add(new FenceModel { Title = "1", Items = ["a", "b", "c"] });
        _doc.Fences.Add(new FenceModel { Title = "2", Items = ["x", "y"] });
        _history = new LayoutHistory(_doc);
    }

    private string Now => string.Join(" | ", _doc.Fences.Select(f => $"{f.Title}:{string.Join(",", f.Items)}"));

    private void Undo() => _history.Undo(p => !_gone.Contains(p), items =>
    {
        foreach (var i in items) { _doc.Release(i); _released.Add(i); }
    });

    [Fact]
    public void Every_kind_of_step_is_taken_back_in_turn()
    {
        string start = Now;
        _history.Record("move", () => _doc.Place(["b", "c"], _doc.Fences[1], 1));
        _history.Record("sort", () => _doc.Fences[1].Items.Reorder(["y", "x", "c", "b"]));
        _history.Record("release", () => _doc.Release("a"));
        _history.Record("remove", () => { foreach (var i in _doc.Fences[1].Items.ToArray()) _doc.Release(i); _doc.Fences.RemoveAt(1); });
        _history.Record("adopt", () => _doc.Place(["new"], _doc.Fences[0], 0));
        Assert.Equal("1:new", Now);
        Assert.Equal("adopt", _history.Next);

        Undo(); Assert.Equal(["new"], _released); // it came from the desktop
        Undo(); Assert.Equal("1: | 2:y,x,c,b", Now);
        Undo(); Assert.Equal("1:a | 2:y,x,c,b", Now);
        Undo(); Undo();
        Assert.Equal(start, Now);
        Assert.Null(_history.Next);
        Undo();
        Assert.Equal(start, Now);
    }

    [Fact]
    public void Files_are_found_under_the_name_they_have_now()
    {
        _history.Record("release", () => { _doc.Rename("a", @"desktop\a"); _history.Renamed("a", @"desktop\a"); _doc.Release(@"desktop\a"); });
        Assert.Equal("1:b,c | 2:x,y", Now);
        _history.Renamed(@"desktop\a", @"desktop\better name");
        Undo();
        Assert.Equal(@"1:desktop\better name,b,c | 2:x,y", Now);
    }

    [Fact]
    public void What_is_gone_stays_gone_and_what_came_since_stays()
    {
        _history.Record("release", () => { _doc.Release("a"); _doc.Release("b"); });
        _gone.Add("a");
        _doc.Place(["collected"], _doc.Fences[0], 0); // by a rule, not by the user
        Undo();
        Assert.Equal("1:b,c,collected | 2:x,y", Now);
        Assert.Empty(_released);
    }

    [Fact]
    public void An_entry_of_a_deleted_file_survives_an_undo()
    {
        _gone.Add("a"); // its fence keeps the entry in case it comes back
        _history.Record("sort", () => _doc.Fences[0].Items.Reorder(["c", "b", "a"]));
        Undo();
        Assert.Equal("1:a,b,c | 2:x,y", Now);
    }

    [Fact]
    public void Nothing_is_recorded_when_nothing_changed_and_a_step_can_hold_others()
    {
        _history.Record("nothing", () => { });
        Assert.Null(_history.Next);
        _history.Record("both", () => { _history.Record("inner", () => _doc.Release("a")); _doc.Release("b"); });
        Assert.Equal("both", _history.Next);
        Undo();
        Assert.Equal("1:a,b,c | 2:x,y", Now);
        Assert.Null(_history.Next);
        _history.Record("sort", () => _doc.Fences[0].Items.Reorder(["c", "a", "b"]));
        _history.Record("move", () => { Undo(); _doc.Place(["x"], _doc.Fences[0], 0); });
        Assert.Equal("move", _history.Next); // nothing is taken back in the middle of a step
        Undo();
        Undo();
        Assert.Throws<InvalidOperationException>(() => _history.Record("fails", () => { _doc.Release("a"); throw new InvalidOperationException(); }));
        _history.Record("works", () => _doc.Release("b")); // still possible afterwards
        Assert.Equal("works", _history.Next);
    }

    [Fact]
    public void A_deleted_file_makes_a_blind_undo_ambiguous_until_the_next_step()
    {
        _history.Record("release", () => _doc.Release("a"));
        Assert.False(_history.IsStale);
        _history.MarkStale();
        Assert.True(_history.IsStale);
        _history.Record("release", () => _doc.Release("b"));
        Assert.False(_history.IsStale);
    }

    [Fact]
    public void Only_the_last_steps_are_kept()
    {
        for (int i = 0; i < 50; i++) { int n = i; _history.Record($"{n}", () => _doc.Place([$"new{n}"], _doc.Fences[0], 0)); }
        int steps = 0;
        for (; _history.Next is not null; steps++) Undo();
        Assert.Equal(30, steps);
        Assert.StartsWith("1:new19,", Now);
    }
}
