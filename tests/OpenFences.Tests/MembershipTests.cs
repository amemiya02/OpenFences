using System.Text.Json;
using OpenFences.Model;

namespace OpenFences.Tests;

/// <summary>An item is in at most one fence, once, whatever the case of its path.</summary>
public class MembershipTests
{
    private static LayoutDocument Doc(params string[][] fences) =>
        new() { Fences = fences.Select(items => new FenceModel { Items = [.. items] }).ToList() };

    private static string Show(LayoutDocument doc) => string.Join(" | ", doc.Fences.Select(f => string.Join(",", f.Items)));

    [Fact]
    public void A_list_holds_a_path_once_whatever_its_case()
    {
        ItemList items = ["a", "B", "A", "c"];
        Assert.Equal(["a", "B", "c"], items);
        Assert.Equal(1, items.IndexOf("b"));
        Assert.True(items.Replace("b", "C")); // c is dropped: the renamed file has that name now
        Assert.Equal(["a", "C"], items);
        Assert.True(items.Replace("c", "c")); // only the case
        Assert.Equal(["a", "c"], items);
        Assert.DoesNotContain("b", items);
        Assert.Throws<ArgumentException>(() => items.Reorder(["a", "x"]));
    }

    [Theory]
    [InlineData("a,b,c | x,y", "x", 0, 1, "a,x,b,c | y")]
    [InlineData("a,b,c | x,y", "a", 0, 3, "b,c,a | x,y")]
    [InlineData("a,b,c | x,y", "a,b", 0, 2, "a,b,c | x,y")]
    [InlineData("a,b,c | x,y", "c,x", 0, 0, "c,x,a,b | y")]
    [InlineData("a,b,c | x,y", "A,new", 1, 99, "b,c | x,y,A,new")]
    [InlineData("a,b,c | x,y", "n,N", 0, 1, "a,n,b,c | x,y")]
    public void Placing_items_moves_them(string before, string items, int fence, int index, string after)
    {
        var doc = Doc(before.Split(" | ").Select(f => f.Split(',')).ToArray());
        doc.Place(items.Split(','), doc.Fences[fence], index);
        Assert.Equal(after, Show(doc));
    }

    [Fact]
    public void Renaming_keeps_the_place_and_removes_a_namesake_elsewhere()
    {
        var doc = Doc(["a", "b"], ["new", "c"]);
        Assert.True(doc.Rename("A", "New"));
        Assert.Equal("New,b | c", Show(doc));
        Assert.False(doc.Rename("gone", "b"));
        Assert.Equal("New,b | c", Show(doc));
    }

    [Fact]
    public void Random_edits_never_break_the_rule()
    {
        var rng = new Random(1);
        var doc = Doc([], [], []);
        string Name() => (rng.Next(2) == 0 ? "f" : "F") + rng.Next(12);
        for (int i = 0; i < 20_000; i++)
        {
            var fence = doc.Fences[rng.Next(3)];
            switch (rng.Next(4))
            {
                case 0: doc.Release(Name()); break;
                case 1: doc.Rename(Name(), Name()); break;
                default: doc.Place(Enumerable.Range(0, rng.Next(1, 4)).Select(_ => Name()).ToList(), fence, rng.Next(-1, 14)); break;
            }
            var all = doc.AllItems.ToList();
            Assert.Equal(all.Count, all.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(doc.Fences, f => Assert.All(f.Items, n => Assert.True(f.Items.Contains(n.ToUpperInvariant()) && doc.OwnerOf(n) == f)));
        }
    }

    [Fact]
    public void The_file_format_is_a_plain_list()
    {
        string json = JsonSerializer.Serialize(Doc(["x", "y"]), LayoutJson.Default.LayoutDocument);
        Assert.Matches("\"items\": \\[\\s+\"x\",\\s+\"y\"\\s+\\]", json);
        Assert.DoesNotContain("allItems", json);
        var edited = JsonSerializer.Deserialize("""{ "fences": [ { "items": [ "x", "X", "y" ] } ] }""", LayoutJson.Default.LayoutDocument)!;
        Assert.Equal(["x", "y"], edited.Fences[0].Items);
    }
}
