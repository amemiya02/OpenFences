using System.Globalization;
using OpenFences.Core;
using OpenFences.Model;

namespace OpenFences.Tests;

public class ItemClassifierTests
{
    [Theory]
    [InlineData(@"C:\d\a.LNK", false, ItemKinds.Apps)]
    [InlineData(@"C:\d\a.appref-ms", false, ItemKinds.Apps)]
    [InlineData(@"C:\d\setup.exe", true, ItemKinds.Folders)]
    [InlineData(@"C:\d\a.docx", false, ItemKinds.Documents)]
    [InlineData(@"C:\d\a.PNG", false, ItemKinds.Pictures)]
    [InlineData(@"C:\d\a.mkv", false, ItemKinds.Videos)]
    [InlineData(@"C:\d\a.flac", false, ItemKinds.Music)]
    [InlineData(@"C:\d\a.7z", false, ItemKinds.Archives)]
    [InlineData(@"C:\d\a.xyz", false, ItemKinds.Other)]
    [InlineData(@"C:\d\noextension", false, ItemKinds.Other)]
    public void Kinds(string path, bool dir, ItemKinds expected) => Assert.Equal(expected, ItemClassifier.KindOf(path, dir));

    [Theory]
    [InlineData("a.zip.crdownload")]
    [InlineData("a.PART")]
    [InlineData("a.partial")]
    [InlineData("a.tmp")]
    [InlineData("a.download")]
    [InlineData("a.opdownload")]
    [InlineData("a.!ut")]
    [InlineData("a.aria2")]
    [InlineData("~$report.docx")]
    [InlineData("Desktop.ini")]
    [InlineData("thumbs.db")]
    public void Incomplete(string name) => Assert.True(ItemClassifier.IsIncomplete(Path.Combine(@"C:\d", name)));

    [Fact]
    public void Finished_files_are_not_incomplete() => Assert.False(ItemClassifier.IsIncomplete(@"C:\d\part.zip"));
}

public class NamePatternTests
{
    [Theory]
    [InlineData("report", "Q3 Report.pdf", true)]
    [InlineData("*.pdf", "a.PDF", true)]
    [InlineData("*.pdf", "a.pdfx", false)]
    [InlineData("img_????.jpg", "IMG_0001.jpg", true)]
    [InlineData("img_????.jpg", "IMG_01.jpg", false)]
    [InlineData("foo; *.txt", "x.txt", true)]
    [InlineData("foo,bar", "a bar b", true)]
    [InlineData("a*b*c", "aXbXbXc", true)]
    [InlineData("a*", "ba", false)]
    [InlineData("", "a", false)]
    [InlineData(" ; , ", "a", false)]
    [InlineData(null, "a", false)]
    public void Matching(string? pattern, string name, bool expected) => Assert.Equal(expected, NamePattern.IsMatch(pattern, name));

    [Fact]
    public void Many_stars_do_not_blow_up()
    {
        string pattern = string.Concat(Enumerable.Repeat("*a", 40)) + "*b";
        Assert.False(NamePattern.IsMatch(pattern, new string('a', 255)));
    }

    [Fact]
    public void Blank_rule_is_inactive()
    {
        Assert.False(new CollectRule(ItemKinds.None, " ; ").IsActive);
        Assert.False(default(CollectRule).IsActive);
        Assert.True(new CollectRule(ItemKinds.None, "x").IsActive);
        Assert.True(new CollectRule(ItemKinds.Apps, null).IsActive);
    }
}

public class AutoCollectorTests
{
    private sealed class Desk
    {
        public readonly Dictionary<string, CollectProbe> Items = new(StringComparer.OrdinalIgnoreCase);
        public readonly AutoCollector Collector = new(2_000, 10_000);
        public List<CollectRule> Rules = [new(ItemKinds.Documents | ItemKinds.Archives | ItemKinds.Folders, null)];
        public bool Pending;
        public int Probes;

        public void Put(string name, long stamp = 1, bool busy = false, bool dir = false) =>
            Items[P(name)] = new CollectProbe(dir, stamp, busy);
        public void Delete(string name) => Items.Remove(P(name));

        public List<string> Step(long now, bool armed = true, IReadOnlyCollection<string>? listing = null) =>
            Collector.Step(listing ?? Items.Keys.ToList(), Rules,
                    p => { Probes++; return Items.TryGetValue(p, out var i) ? i : null; },
                    Items.ContainsKey, now, armed, out Pending)
                .Select(x => Path.GetFileName(x.Path)).ToList();
    }

    private static string P(string name) => @"C:\Desk\" + name;

    [Fact]
    public void Items_present_while_unarmed_are_never_collected()
    {
        var d = new Desk();
        d.Put("old.txt");
        d.Put("Old folder", dir: true);
        Assert.Empty(d.Step(0, armed: false));
        Assert.False(d.Pending);
        d.Put("old.txt", stamp: 2); // editing it later doesn't make it new
        Assert.Empty(d.Step(60_000));
        Assert.Empty(d.Step(120_000));
        Assert.False(d.Pending);
        Assert.Equal(0, d.Probes);
    }

    [Fact]
    public void New_file_is_collected_once_after_settling()
    {
        var d = new Desk();
        d.Step(0, armed: false);
        d.Put("new.txt");
        Assert.Empty(d.Step(1_000));
        Assert.True(d.Pending);
        Assert.Empty(d.Step(2_999));
        Assert.Equal(["new.txt"], d.Step(3_000));
        Assert.False(d.Pending);
        Assert.Empty(d.Step(60_000));
    }

    [Fact]
    public void Folders_settle_longer()
    {
        var d = new Desk();
        d.Put("Extracted", dir: true);
        d.Step(0);
        Assert.Empty(d.Step(9_999));
        Assert.Equal(["Extracted"], d.Step(10_000));
    }

    [Fact]
    public void Stamp_change_restarts_the_settle_clock()
    {
        var d = new Desk();
        d.Put("big.zip");
        d.Step(0);
        d.Put("big.zip", stamp: 2);
        Assert.Empty(d.Step(1_900));
        Assert.Empty(d.Step(3_800));
        Assert.Equal(["big.zip"], d.Step(3_900));
    }

    [Fact]
    public void Busy_file_is_held()
    {
        var d = new Desk();
        d.Put("big.zip", busy: true);
        Assert.Empty(d.Step(0));
        Assert.Empty(d.Step(60_000));
        Assert.True(d.Pending);
        d.Put("big.zip");
        Assert.Empty(d.Step(61_000));
        Assert.Equal(["big.zip"], d.Step(62_000));
    }

    [Fact]
    public void Download_is_collected_only_under_its_final_name()
    {
        var d = new Desk();
        d.Step(0, armed: false);
        d.Put("setup.zip.crdownload");
        Assert.Empty(d.Step(1_000));
        Assert.False(d.Pending);
        Assert.Empty(d.Step(60_000));
        d.Delete("setup.zip.crdownload");
        d.Put("setup.zip");
        Assert.Empty(d.Step(61_000));
        Assert.Equal(["setup.zip"], d.Step(63_000));
    }

    [Theory]
    [InlineData("setup.zip.part")]
    [InlineData("setup.Ab12Cd.zip.part")]
    [InlineData("setup.zip.aria2")]
    public void Placeholder_under_the_final_name_waits_for_its_partial_file(string partial)
    {
        var d = new Desk();
        d.Put("setup.zip");
        d.Put(partial);
        d.Step(0);
        Assert.Empty(d.Step(60_000));
        Assert.True(d.Pending);
        d.Delete(partial);
        Assert.Empty(d.Step(61_000));
        Assert.Equal(["setup.zip"], d.Step(62_000));
    }

    [Fact]
    public void Item_vanishing_mid_settle_is_forgotten()
    {
        var d = new Desk();
        d.Put("x.txt");
        d.Step(0);
        d.Delete("x.txt");
        Assert.Empty(d.Step(1_000));
        Assert.False(d.Pending);
        d.Put("x.txt");
        Assert.Empty(d.Step(5_000)); // a fresh clock, not the old one
        Assert.Equal(["x.txt"], d.Step(7_000));
    }

    [Fact]
    public void Listed_item_the_probe_cannot_find_is_not_pending()
    {
        var d = new Desk();
        Assert.Empty(d.Step(0, listing: [P("ghost.txt")]));
        Assert.False(d.Pending);
    }

    [Fact]
    public void Delete_then_recreate_counts_as_new()
    {
        var d = new Desk();
        d.Put("a.txt");
        d.Step(0, armed: false);
        d.Delete("a.txt");
        d.Step(1_000);
        d.Put("a.txt");
        d.Step(2_000);
        Assert.Equal(["a.txt"], d.Step(4_000));
    }

    [Fact]
    public void Item_briefly_missing_from_the_listing_stays_known()
    {
        var d = new Desk();
        d.Put("a.txt");
        d.Step(0, armed: false);
        d.Step(1_000, listing: []);
        d.Step(2_000);
        Assert.Empty(d.Step(60_000));
        Assert.False(d.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // marked before the move has put the file on the desktop
    public void Item_taken_out_of_a_fence_is_not_grabbed_again(bool markedFirst)
    {
        var d = new Desk();
        d.Step(0, armed: false);
        if (!markedFirst) d.Put("back.txt");
        d.Collector.MarkKnown(P("back.txt"));
        if (markedFirst) d.Step(500);
        d.Put("back.txt");
        Assert.Empty(d.Step(1_000));
        Assert.Empty(d.Step(60_000));
        Assert.False(d.Pending);
    }

    [Fact]
    public void Non_matching_item_becomes_known_without_probing()
    {
        var d = new Desk { Rules = [new(ItemKinds.Folders, null)] };
        d.Put("a.txt");
        d.Step(0);
        Assert.Equal(1, d.Probes); // it could have been a folder
        d.Rules = [new(ItemKinds.Documents, null)];
        Assert.Empty(d.Step(60_000)); // a rule added later doesn't sweep the desktop
        Assert.Equal(1, d.Probes);

        var none = new Desk { Rules = [default] };
        none.Put("a.txt");
        none.Step(0);
        Assert.Equal(0, none.Probes);
        Assert.False(none.Pending);
    }

    [Fact]
    public void Pattern_beats_kind_then_lowest_index_wins()
    {
        CollectRule[] rules =
        [
            new(ItemKinds.Documents, null), new(ItemKinds.None, "invoice"),
            new(ItemKinds.None, "*.pdf"), new(ItemKinds.Documents, null),
        ];
        Assert.Equal(1, AutoCollector.BestRule(P("invoice.pdf"), false, rules));
        Assert.Equal(2, AutoCollector.BestRule(P("other.pdf"), false, rules));
        Assert.Equal(0, AutoCollector.BestRule(P("other.txt"), false, rules));
        Assert.Equal(-1, AutoCollector.BestRule(P("other.png"), false, rules));
        Assert.Equal(-1, AutoCollector.BestRule(P("invoice.pdf.crdownload"), false, rules));

        var d = new Desk { Rules = [.. rules] };
        d.Put("invoice.pdf");
        d.Step(0);
        var moved = d.Collector.Step([P("invoice.pdf")], d.Rules, p => d.Items[p], _ => true, 2_000, true, out _);
        Assert.Equal((P("invoice.pdf"), 1), Assert.Single(moved));
    }
}

public class ItemSorterTests
{
    private static ItemSortKey Key(string name, bool dir = false, int day = 1) =>
        new(name, dir, Path.GetExtension(name), new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void Names_sort_naturally_ignoring_case()
    {
        var sorted = ItemSorter.Sort(["file10", "File2", "file1"], n => Key(n), SortMode.Name, false);
        Assert.Equal(["file1", "File2", "file10"], sorted);
    }

    [Fact]
    public void Folders_first_and_by_type()
    {
        ItemSortKey[] items = [Key("b.txt"), Key("a.zip"), Key("z.dir", dir: true), Key("a.txt")];
        Assert.Equal(["z.dir", "a.txt", "b.txt", "a.zip"],
            ItemSorter.Sort(items, k => k, SortMode.Type, true).Select(k => k.Name));
        Assert.Equal(["a.txt", "a.zip", "b.txt", "z.dir"],
            ItemSorter.Sort(items, k => k, SortMode.Name, false).Select(k => k.Name));
    }

    [Fact]
    public void Modified_is_newest_first_then_name()
    {
        ItemSortKey[] items = [Key("b", day: 2), Key("c", day: 3), Key("a", day: 2)];
        Assert.Equal(["c", "a", "b"], ItemSorter.Sort(items, k => k, SortMode.Modified, false).Select(k => k.Name));
    }
}

public class TypeAheadTests
{
    private static readonly string[] Names = ["Alpha", "Apple", "Banana", "My Cherry", "apricot", "Pineapple"];

    [Fact]
    public void Prefix_extends_and_resets()
    {
        var t = new TypeAhead(1_000);
        Assert.Equal(0, t.Next('a', 10_000, Names, -1));
        Assert.Equal(1, t.Next('p', 10_100, Names, 0));
        Assert.Equal(1, t.Next('p', 10_200, Names, 1));
        Assert.Equal(2, t.Next('b', 20_000, Names, 1));
        t.Reset();
        Assert.Equal(4, t.Next('a', 20_001, Names, 2));
    }

    [Fact]
    public void Repeated_letter_cycles()
    {
        var t = new TypeAhead();
        Assert.Equal(0, t.Next('a', 0, Names, -1));
        Assert.Equal(1, t.Next('A', 10, Names, 0));
        Assert.Equal(4, t.Next('a', 20, Names, 1));
        Assert.Equal(0, t.Next('a', 30, Names, 4));
    }

    [Fact]
    public void Falls_back_to_word_start_then_contains()
    {
        var t = new TypeAhead();
        Assert.Equal(3, t.Next('c', 0, Names, -1));
        t.Reset();
        t.Next('e', 0, ["x", "Pineapple"], -1);
        Assert.Equal(1, t.Next('a', 1, ["x", "Pineapple"], -1));
    }

    [Fact]
    public void Control_characters_and_no_match()
    {
        var t = new TypeAhead();
        Assert.Equal(-1, t.Next('\r', 0, Names, -1));
        Assert.Equal(-1, t.Next('q', 0, Names, -1));
        Assert.Equal(-1, t.Next('a', 0, [], -1));
    }
}

public sealed class LayoutRecoveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "openfences-tests-" + Guid.NewGuid().ToString("N"));
    private string Main => Path.Combine(_dir, "layout.json");
    private string Bak => Main + ".bak";

    public LayoutRecoveryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static LayoutDocument Doc(string title)
    {
        var doc = new LayoutDocument();
        doc.Fences.Add(new FenceModel { Title = title, Items = [@"C:\a.lnk"] });
        return doc;
    }

    private void MakeGoodBackup()
    {
        var store = new LayoutStore(Main);
        store.Save(Doc("Kept"));
        store.Save(Doc("Kept")); // the layout before the last save is the backup
        store.Load();
        Assert.True(File.Exists(Bak));
        Assert.False(store.RecoveredFromBackup);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("\0\0\0\0\0\0\0\0")]
    [InlineData("null")]
    public void Unreadable_layout_recovers_from_backup(string content)
    {
        MakeGoodBackup();
        File.WriteAllText(Main, content);
        var store = new LayoutStore(Main);
        Assert.Equal("Kept", Assert.Single(store.Load().Fences).Title);
        Assert.True(store.RecoveredFromBackup);
        Assert.Equal(content, File.ReadAllText(Main + ".corrupt"));
    }

    [Fact]
    public void Missing_layout_recovers_from_backup()
    {
        MakeGoodBackup();
        File.Delete(Main);
        var store = new LayoutStore(Main);
        Assert.Single(store.Load().Fences);
        Assert.True(store.RecoveredFromBackup);
    }

    [Fact]
    public void Empty_layout_never_overwrites_the_backup()
    {
        MakeGoodBackup();
        var store = new LayoutStore(Main);
        store.Save(new LayoutDocument());
        Assert.Empty(store.Load().Fences);
        Assert.False(store.RecoveredFromBackup);
        File.WriteAllText(Main, "");
        Assert.Single(store.Load().Fences);
    }

    [Fact]
    public void Old_document_loads_with_defaults()
    {
        File.WriteAllText(Main, """
            {"version":1,"hoverPeek":false,"fences":[{"id":"6f9619ff-8b86-d011-b42d-00c04fc964ff","title":"Old",
            "bounds":{"x":1,"y":2,"w":3,"h":4},"dpi":144,"rolledUp":true,"items":["C:\\a.lnk"],"iconSize":32,"transparency":20}]}
            """);
        var doc = new LayoutStore(Main).Load();
        Assert.Null(doc.Language);
        var f = Assert.Single(doc.Fences);
        Assert.Equal("Old", f.Title);
        Assert.Single(f.Items);
        Assert.Null(f.FolderPath);
        Assert.False(f.IsPortal);
        Assert.Equal(SortMode.Name, f.Sort);
        Assert.Equal(ItemKinds.None, f.Collect);
        Assert.Null(f.CollectPattern);
        Assert.Null(f.Tint);
        Assert.False(f.Rule.IsActive);
    }

    [Fact]
    public void New_properties_round_trip()
    {
        var doc = new LayoutDocument { Language = "zh-Hans" };
        doc.Fences.Add(new FenceModel
        {
            FolderPath = @"D:\Downloads", Sort = SortMode.Modified, Collect = ItemKinds.Apps | ItemKinds.Other,
            CollectPattern = "*.pdf", Tint = "#336699",
        });
        var store = new LayoutStore(Main);
        store.Save(doc);
        var back = store.Load();
        Assert.Equal("zh-Hans", back.Language);
        var f = Assert.Single(back.Fences);
        Assert.True(f.IsPortal);
        Assert.Equal(@"D:\Downloads", f.FolderPath);
        Assert.Equal(SortMode.Modified, f.Sort);
        Assert.Equal(ItemKinds.Apps | ItemKinds.Other, f.Collect);
        Assert.Equal("*.pdf", f.CollectPattern);
        Assert.Equal("#336699", f.Tint);
        Assert.False(f.Rule.IsActive); // portals never collect
        f.FolderPath = null;
        Assert.Equal(new CollectRule(f.Collect, f.CollectPattern), f.Rule);
        string json = File.ReadAllText(Main);
        Assert.DoesNotContain("isPortal", json);
        Assert.DoesNotContain("\"rule\"", json);
    }
}
