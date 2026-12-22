using System.Collections.Concurrent;
using System.Diagnostics;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Fences;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;

namespace OpenFences.Tests;

/// <summary>Regressions found by the file-safety and threading reviews of 0.2.0.</summary>
public sealed class V020SafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "OpenFencesSafety-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;
    private string At(string path) => Path.GetFullPath(Path.Combine(_root, path));
    private string OnDesk(string name) => Path.Combine(_root, "Desktop", name);

    private string Write(string path, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), text);
        return At(path);
    }

    private void Move(DesktopCollector c, string from, string to)
    {
        File.Move(OnDesk(from), OnDesk(to));
        c.Renamed(OnDesk(from), OnDesk(to));
    }

    // ---- collecting: only what is really new ------------------------------------------------

    private static readonly CollectRule[] Documents = [new(ItemKinds.Documents | ItemKinds.Folders, null)];

    private DesktopCollector.Result Run(DesktopCollector c, string[]? listing = null, string[]? fenced = null) =>
        c.RunAsync([At("Desktop")], listing ?? Directory.GetFileSystemEntries(Dir("Desktop")), fenced ?? [], Documents, () => false).GetAwaiter().GetResult();

    private string[] Pass(DesktopCollector c, string[]? listing = null, string[]? fenced = null) =>
        Run(c, listing, fenced).Found.Select(x => Path.GetFileName(x.Path)).Order().ToArray();

    private DesktopCollector Armed(int fileSettleMs = 0, int folderSettleMs = 0)
    {
        Dir("Desktop");
        var c = new DesktopCollector(fileSettleMs, folderSettleMs, armDelayMs: 0);
        c.StartArming();
        Assert.Empty(Pass(c));
        Assert.True(c.Armed);
        return c;
    }

    [Fact]
    public void A_name_that_is_in_storage_already_is_not_free_for_collecting()
    {
        var storage = new DesktopStorage(Dir("Desktop"), Dir("Storage"));
        string again = Write("Desktop/notes.txt", "version 2");
        Assert.False(storage.HoldsName(again));
        Write("Storage/Notes.txt", "version 1");
        Assert.True(storage.HoldsName(again)); // collecting it now would make "notes (2).txt"
        Assert.False(storage.HoldsName(OnDesk("other.txt")));
    }

    [Fact]
    public void An_item_taken_out_of_a_fence_stays_out_after_a_rename()
    {
        var c = Armed();
        Write("Desktop/report.pdf");
        Assert.Equal(["report.pdf"], Pass(c));
        string stored = Path.Combine(Dir("Storage"), "report.pdf");
        File.Move(OnDesk("report.pdf"), stored);
        Pass(c, fenced: [stored]);

        c.MarkKnown(OnDesk("report.pdf")); // the user drags it out ...
        File.Move(stored, OnDesk("report.pdf"));
        Assert.Empty(Pass(c));
        Move(c, "report.pdf", "final.pdf"); // ... and renames it at once
        Assert.Empty(Pass(c));
    }

    [Fact]
    public void An_item_taken_out_and_renamed_before_the_next_pass_stays_out()
    {
        var c = Armed();
        string stored = Write("Storage/a.pdf");
        Pass(c, fenced: [stored]);
        c.MarkKnown(OnDesk("a (2).pdf")); // a name the history has never seen
        File.Move(stored, OnDesk("a (2).pdf"));
        Move(c, "a (2).pdf", "b.pdf");
        Assert.Empty(Pass(c));
    }

    [Fact]
    public void Saving_by_renaming_the_old_file_away_does_not_make_it_new()
    {
        Write("Desktop/essay.docx"); Write("Desktop/plan.txt");
        var c = Armed();
        // Word: write a temporary file, rename the document away, rename the new one into its place.
        Write("Desktop/~WRD0000.tmp", "v2");
        Move(c, "essay.docx", "~WRL0001.tmp");
        Move(c, "~WRD0000.tmp", "essay.docx");
        File.Delete(OnDesk("~WRL0001.tmp"));
        Assert.Empty(Pass(c));
        Move(c, "essay.docx", "essay final.docx");
        Assert.Empty(Pass(c));

        // Other editors: rename to a backup, then write the file again.
        Move(c, "plan.txt", "plan.txt.bak");
        Assert.Empty(Pass(c));
        Write("Desktop/plan.txt", "v2");
        Assert.Empty(Pass(c));
    }

    [Fact]
    public void Files_explorer_has_not_listed_yet_are_not_new()
    {
        Write("Desktop/listed.txt"); Write("Desktop/late.txt");
        File.SetAttributes(Write("Desktop/hidden.txt"), FileAttributes.Hidden);
        var c = new DesktopCollector(0, 0, 0);
        c.StartArming();
        Assert.Empty(Pass(c, listing: [OnDesk("listed.txt")]));
        Assert.True(c.Armed);
        File.SetAttributes(OnDesk("hidden.txt"), FileAttributes.Normal);
        Assert.Empty(Pass(c));
        Write("Desktop/new.txt");
        Assert.Equal(["new.txt"], Pass(c));
    }

    [Fact]
    public void What_was_there_before_arming_is_reported_once_even_if_it_is_hidden()
    {
        // The shortcut update rule needs it: an old shortcut that is listed late must not replace a fenced one.
        Write("Desktop/listed.lnk"); Write("Desktop/late.lnk");
        File.SetAttributes(Write("Desktop/hidden.lnk"), FileAttributes.Hidden);
        var c = new DesktopCollector(0, 0, 0);
        c.StartArming();
        Pass(c, listing: [OnDesk("listed.lnk")]);
        Assert.True(c.Armed);
        Assert.Equal([OnDesk("hidden.lnk"), OnDesk("late.lnk")], c.TakeUnlisted().Order());
        Write("Desktop/new.lnk");
        Pass(c, listing: [OnDesk("listed.lnk")]);
        Assert.Empty(c.TakeUnlisted());
    }

    [Fact]
    public void Nothing_happens_while_the_desktop_folder_is_out_of_reach()
    {
        Write("Desktop/old.txt");
        var c = Armed();
        Directory.Move(At("Desktop"), At("Unplugged"));
        var r = Run(c, listing: []);
        Assert.Empty(r.Found);
        Assert.True(r.RecheckMs > 0); // looks again by itself
        Directory.Move(At("Unplugged"), At("Desktop"));
        Assert.Empty(Pass(c));

        // It can't become the starting point either.
        Directory.Move(At("Desktop"), At("Unplugged"));
        c.StartArming();
        Run(c, listing: []);
        Assert.False(c.Armed);
        Directory.Move(At("Unplugged"), At("Desktop"));
        Assert.Empty(Pass(c));
        Assert.True(c.Armed);
        Assert.Empty(Pass(c));
    }

    [Fact]
    public void A_folder_too_big_to_check_is_never_collected()
    {
        string folder = Dir("Desktop", "small");
        Write("Desktop/small/1.txt");
        for (int i = 0; i < DesktopProbe.MaxNested; i++) Write($"Desktop/big/{i:000}.txt");
        Write("Desktop/big/z/deep.txt"); // beyond what the probe looks at
        var probe = new DesktopProbe();
        Assert.False(probe.Probe(folder)!.Value.TooBig);
        Assert.True(probe.Probe(OnDesk("big")) is { TooBig: true, Busy: true });

        foreach (var d in new[] { "small", "big" }) Directory.Move(OnDesk(d), At(d));
        var c = Armed();
        foreach (var d in new[] { "small", "big" }) Directory.Move(At(d), OnDesk(d));
        var r = Run(c);
        Assert.Equal([folder], r.Found.Select(f => f.Path));
        Assert.Equal(0, r.RecheckMs); // and it isn't looked at again and again
    }

    [Fact]
    public void A_blocked_item_is_looked_at_less_and_less_often()
    {
        var c = Armed(fileSettleMs: 1);
        string doc = Write("Desktop/open.docx");
        using (new FileStream(doc, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // e.g. open in Word all day
        {
            long[] waits = Enumerable.Range(0, 8).Select(_ => Run(c).RecheckMs).ToArray();
            Assert.Equal(1_000, waits[0]);
            Assert.Equal(30_000, waits[^1]);
            Assert.Equal(waits.Order(), waits);

            Write("Desktop/another.txt.part"); Write("Desktop/another.txt"); // something changed: be quick again
            Assert.Equal(1_000, Run(c).RecheckMs);
            Assert.True(Run(c).RecheckMs > 1_000);
        }
        File.Delete(OnDesk("another.txt.part"));
        Thread.Sleep(50);
        Assert.Equal(["another.txt", "open.docx"], Pass(c));
        Assert.Equal(0, Run(c).RecheckMs);
    }

    [Fact]
    public void Partial_downloads_are_recognised_next_to_the_final_name()
    {
        string[] desktop = [OnDesk("a.zip"), OnDesk("a.zip.aria2"), OnDesk("b.zip")];
        Assert.True(AutoCollector.HasPartialSibling(desktop[0], desktop));
        Assert.False(AutoCollector.HasPartialSibling(desktop[2], desktop));
    }

    // ---- history, with a clock of its own -----------------------------------------------------

    private sealed class FakeDisk
    {
        public readonly Dictionary<string, ulong> Files = [];
        public readonly ItemHistory History;
        public long Now = 1_000_000;

        public FakeDisk() => History = new ItemHistory(p => Files.TryGetValue(p, out ulong id) ? new FileIdentity(1, id) : null, Files.ContainsKey);

        /// <summary>The desktop as listed; returns what looks new but isn't.</summary>
        public List<string> Pass(int afterMs, params string[] unlisted)
        {
            Now += afterMs;
            return History.Update(Files.Keys.Except(unlisted).ToList(), [], Now, armed: Now > 1_000_000);
        }
    }

    [Theory]
    [InlineData(5_000)]
    [InlineData(30_000)]
    [InlineData(3 * 60 * 60_000)]
    public void Undoing_a_delete_brings_back_an_old_file(int afterMs)
    {
        var d = new FakeDisk { Files = { ["old.txt"] = 7 } };
        d.Pass(0);
        d.Files.Clear();
        d.Pass(1_000);
        d.Files["old.txt"] = 7; // from the Recycle Bin: still the same file
        var old = d.Pass(afterMs);
        // Within ten seconds the collector hasn't forgotten the name itself.
        if (afterMs < 10_000) Assert.True(old.Count == 0 && !d.History.Renamed("nothing", "here", d.Now));
        else Assert.Equal(["old.txt"], old);
        Assert.True(d.History.Renamed("old.txt", "renamed.txt", d.Now)); // old under any name
    }

    [Fact]
    public void Another_file_under_the_name_of_a_deleted_one_is_new()
    {
        var d = new FakeDisk { Files = { ["a.txt"] = 7 } };
        d.Pass(0);
        d.Files.Clear();
        d.Pass(1_000);
        d.Files["a.txt"] = 8;
        Assert.Empty(d.Pass(30_000));
        Assert.False(d.History.Renamed("a.txt", "b.txt", d.Now));
    }

    [Fact]
    public void A_file_that_is_there_but_not_listed_is_not_forgotten()
    {
        var d = new FakeDisk { Files = { ["a.txt"] = 7 } };
        d.Pass(0);
        d.Pass(1_000, unlisted: "a.txt");
        d.Pass(2 * 24 * 60 * 60_000, unlisted: "a.txt");
        d.Pass(1_000, unlisted: "a.txt");
        Assert.Empty(d.Pass(1_000));
        Assert.True(d.History.Renamed("a.txt", "b.txt", d.Now));
    }

    [Fact]
    public void Only_changing_the_case_of_a_name_leaves_nothing_behind()
    {
        var d = new FakeDisk { Files = { ["a.txt"] = 7 } };
        d.Pass(0);
        Assert.True(d.History.Renamed("a.txt", "A.txt", d.Now));
        Assert.False(d.History.JustVanished("a.txt", d.Now));
        Assert.True(d.History.Renamed("A.txt", "b.txt", d.Now));
        Assert.True(d.History.JustVanished("a.txt", d.Now));
    }

    // ---- shortcuts -----------------------------------------------------------------------------

    [Fact]
    public void A_target_that_may_be_offline_does_not_count_as_deleted()
    {
        char free = Enumerable.Range('D', 23).Select(c => (char)c).Except(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0]))).First();
        Assert.True(FenceManager.MayBeOffline(free + @":\Tools\tool.exe"));
        Assert.True(FenceManager.MayBeOffline(@"\\server\share\tool.exe"));
        Assert.True(FenceManager.MayBeOffline(@"\foo\bar.exe")); // rooted, but on no drive
        Assert.True(FenceManager.MayBeOffline("/docs/page"));    // a .url file: URL=/docs/page
        Assert.False(FenceManager.MayBeOffline(Path.Combine(_root, "deleted.exe")));

        // An app on a missing drive isn't a removed old version.
        var existing = new FencedShortcutEntry(0, 0, @"C:\S\Tool 1.0.lnk", true, true, default, new ShortcutTarget(free + @":\Tools\tool.exe", ""),
            TargetExists: FenceManager.MayBeOffline(free + @":\Tools\tool.exe"));
        var incoming = new IncomingShortcut(@"C:\D\Tool 2.0.lnk", true, default, false, new ShortcutTarget(@"C:\Other\tool.exe", ""));
        Assert.Null(ShortcutMatcher.FindMatch(incoming, [existing], (_, _) => (true, false), out _));
    }

    [Fact]
    public void Same_target_only_replaces_a_fenced_shortcut_when_the_new_one_just_appeared()
    {
        var target = new ShortcutTarget(@"C:\Apps\app.exe", "");
        var written = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fenced = new FencedShortcutEntry(0, 0, @"C:\S\App.lnk", true, true, written, target, true);
        ShortcutMatchKind? Kind(bool isNew) => ShortcutMatcher.FindMatch(
            new IncomingShortcut(@"C:\D\Work App.lnk", true, written.AddDays(1), isNew, target), [fenced], (_, _) => (true, false), out _)?.Kind;
        Assert.Null(Kind(false));
        Assert.Equal(ShortcutMatchKind.SameTarget, Kind(true));
    }

    // ---- layout.json and its backup --------------------------------------------------------------

    private string Layout => Path.Combine(Dir("data"), "layout.json");
    private static LayoutDocument Doc(string title, params string[] items) => new() { Fences = [new FenceModel { Title = title, Items = [.. items] }] };
    private static string TitleIn(string file) => new LayoutStore(file).Load(readOnly: true).Fences.SingleOrDefault()?.Title ?? "(none)";

    [Fact]
    public void The_backup_is_the_layout_before_the_last_save()
    {
        var store = new LayoutStore(Layout);
        store.Save(Doc("one"));
        Assert.False(File.Exists(Layout + ".bak"));
        for (int i = 2; i <= 4; i++)
        {
            store.Save(Doc("save " + i));
            Assert.Equal("save " + i, TitleIn(Layout));
            Assert.Equal(i == 2 ? "one" : "save " + (i - 1), TitleIn(Layout + ".bak"));
        }
        Assert.Equal(["layout.json", "layout.json.bak"], Directory.GetFiles(Dir("data")).Select(Path.GetFileName).Order());

        // Loading alone changes nothing: no disk writes while the fences are waiting to be shown.
        var before = File.GetLastWriteTimeUtc(Layout + ".bak");
        new LayoutStore(Layout).Load();
        Assert.Equal(("save 3", before), (TitleIn(Layout + ".bak"), File.GetLastWriteTimeUtc(Layout + ".bak")));
    }

    [Fact]
    public void A_damaged_or_empty_layout_never_replaces_the_backup()
    {
        var store = new LayoutStore(Layout);
        store.Save(Doc("old")); store.Save(Doc("good"));
        File.WriteAllText(Layout, "{ broken"); // behind our back, while running
        store.Save(Doc("next"));
        Assert.Equal(("next", "old"), (TitleIn(Layout), TitleIn(Layout + ".bak")));

        File.WriteAllText(Layout, "{ broken"); // and before a start
        var recovered = new LayoutStore(Layout);
        Assert.Equal("old", recovered.Load().Fences.Single().Title);
        Assert.True(recovered.RecoveredFromBackup);
        recovered.Save(Doc("after recovery"));
        Assert.Equal("old", TitleIn(Layout + ".bak"));
        recovered.Save(new LayoutDocument());
        Assert.Equal("after recovery", TitleIn(Layout + ".bak"));
        recovered.Save(new LayoutDocument()); // the one before has no fences
        recovered.Save(Doc("new"));
        Assert.Equal("after recovery", TitleIn(Layout + ".bak"));
    }

    [Fact]
    public void A_failed_save_leaves_the_layout_in_place()
    {
        var store = new LayoutStore(Layout);
        store.Save(Doc("one")); store.Save(Doc("two"));
        using (new FileStream(Layout, FileMode.Open, FileAccess.Read, FileShare.Read)) // can't be renamed over
        {
            Assert.ThrowsAny<Exception>(() => store.Save(Doc("three")));
            Assert.Equal("two", TitleIn(Layout));
            Assert.NotEqual("(none)", TitleIn(Layout + ".bak"));
        }
        store.Save(Doc("four"));
        Assert.Equal(("four", "two"), (TitleIn(Layout), TitleIn(Layout + ".bak")));
    }

    [Fact]
    public void Saving_goes_on_after_a_crash_between_its_steps()
    {
        var store = new LayoutStore(Layout);
        store.Save(Doc("one")); store.Save(Doc("two"));
        // Killed after the backup got its new name: both names are the same file, and leftovers lie around.
        File.Delete(Layout + ".bak");
        Assert.True(Interop.Native.CreateHardLinkW(Layout + ".bak", Layout, 0));
        Assert.True(Interop.Native.CreateHardLinkW(Layout + ".bak.tmp", Layout, 0));
        File.WriteAllText(Layout + ".tmp", "half a lay");
        var next = new LayoutStore(Layout);
        next.Load();
        next.Save(Doc("three"));
        Assert.Equal(("three", "two"), (TitleIn(Layout), TitleIn(Layout + ".bak")));
    }

    [Theory]
    [InlineData("""{"version":1,"fences":null}""")]
    [InlineData("""{"version":1,"fences":[null]}""")]
    [InlineData("""{"version":1,"fences":[{"title":"x","items":null}]}""")]
    [InlineData("""{"version":1,"fences":[{"title":null}]}""")]
    [InlineData("""{"version":1,"fences":[{"title":"x","items":[null]}]}""")]
    public void Null_where_the_fences_need_something_counts_as_damage(string json)
    {
        File.WriteAllText(Layout, json);
        Assert.Empty(new LayoutStore(Layout).Load().Fences); // no backup: an empty layout, not a crash
        File.Delete(Layout);
        var store = new LayoutStore(Layout);
        store.Save(Doc("kept")); store.Save(Doc("later"));
        File.WriteAllText(Layout, json);
        Directory.CreateDirectory(Layout + ".corrupt.dir");
        Assert.Equal("kept", new LayoutStore(Layout).Load().Fences.Single().Title);
        Assert.Equal(json, File.ReadAllText(Layout + ".corrupt"));
    }

    [Fact]
    public void Recovery_does_not_depend_on_keeping_the_damaged_file()
    {
        var store = new LayoutStore(Layout);
        store.Save(Doc("kept")); store.Save(Doc("later"));
        File.WriteAllText(Layout, "{ broken");
        Directory.CreateDirectory(Layout + ".corrupt"); // the copy can't be written
        Assert.Equal("kept", new LayoutStore(Layout).Load().Fences.Single().Title);
    }

    [Fact]
    public void A_layout_locked_by_a_scanner_is_read_when_it_lets_go()
    {
        new LayoutStore(Layout).Save(Doc("kept"));
        var scanner = new FileStream(Layout, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            // For good: failing is better than starting without the fences.
            Assert.ThrowsAny<IOException>(() => new LayoutStore(Layout, lockedRetryMs: 100).Load());
            _ = Task.Delay(300).ContinueWith(_ => scanner.Dispose());
            Assert.Equal("kept", new LayoutStore(Layout, lockedRetryMs: 10_000).Load().Fences.Single().Title);
        }
        finally { scanner.Dispose(); }
    }

    [Fact]
    public void A_read_only_load_writes_nothing()
    {
        var store = new LayoutStore(Layout);
        store.Save(Doc("kept")); store.Save(Doc("later"));
        File.WriteAllText(Layout, "{ broken");
        string[] before = Directory.GetFileSystemEntries(Dir("data"));
        Assert.Equal("kept", new LayoutStore(Layout).Load(readOnly: true).Fences.Single().Title);
        Assert.Equal(before, Directory.GetFileSystemEntries(Dir("data")));
    }

    // ---- storage and layout from different times ---------------------------------------------------

    [Fact]
    public void A_recovered_layout_finds_files_that_are_back_on_the_desktop()
    {
        var storage = new DesktopStorage(Dir("Desktop"), Dir("Storage"));
        Write("Desktop/a.txt"); Write("Desktop/b.txt"); Write("Storage/c.txt");
        string At(string name) => Path.Combine(storage.Dir, name);
        LayoutDocument Old() => new()
        {
            Fences = [new FenceModel { Items = [At("a.txt"), At("b.txt"), At("gone.txt")] }, new FenceModel { Items = [OnDesk("b.txt"), At("c.txt")] }],
        };

        var doc = Old();
        FenceManager.Reconcile(doc, storage, recovered: true);
        Assert.Equal([OnDesk("a.txt"), At("b.txt"), At("gone.txt")], doc.Fences[0].Items); // b.txt belongs to the other fence
        Assert.Equal([OnDesk("b.txt"), At("c.txt")], doc.Fences[1].Items);

        // Normally such an entry is a deleted file, and one of that name on the desktop is another file.
        doc = Old();
        FenceManager.Reconcile(doc, storage);
        Assert.Equal(At("a.txt"), doc.Fences[0].Items[0]);
    }

    [Fact]
    public void Restoring_without_the_app_gives_files_their_own_names_back()
    {
        var storage = new DesktopStorage(Dir("Desktop"), Dir("Storage"));
        Write("Storage/a.txt"); Write("Storage/Chrome.lnk"); Write("Storage/unclaimed.txt");
        // An interrupted move, or an older layout: the entries still name the desktop.
        var doc = Doc("f", OnDesk("a.txt"), OnDesk("Chrome.lnk"));
        doc.Fences.Add(new FenceModel { FolderPath = Dir("Projects"), Items = [Path.Combine(storage.Dir, "a.txt")] }); // a portal owns nothing
        var saved = new List<(bool Returning, int Stored)>();
        Assert.Equal((3, 0), FenceManager.RestoreOffline(doc, storage, recovered: false, d => saved.Add((d.ReturningFiles, storage.List().Count))));
        Assert.Equal([(true, 2), (false, 0)], saved); // announced before the first fenced file moves
        Assert.Equal(["a.txt", "Chrome.lnk", "unclaimed.txt"], Directory.GetFiles(storage.DesktopDir).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal([OnDesk("a.txt"), OnDesk("Chrome.lnk")], doc.Fences[0].Items);
        Assert.Empty(storage.List());
    }

    [Fact]
    public void An_exit_that_was_cut_off_does_not_empty_the_fences()
    {
        // Files went back to the desktop, but the layout still names storage.
        var storage = new DesktopStorage(Dir("Desktop"), Dir("Storage"));
        Write("Desktop/a.txt"); Write("Storage/b.txt");
        var store = new LayoutStore(Layout);
        var doc = Doc("f", Path.Combine(storage.Dir, "a.txt"), Path.Combine(storage.Dir, "b.txt"));
        store.Save(doc);
        Assert.DoesNotContain("returningFiles", File.ReadAllText(Layout), StringComparison.OrdinalIgnoreCase); // not there normally
        doc.ReturningFiles = true;
        store.Save(doc);

        var next = new LayoutStore(Layout).Load();
        Assert.True(next.ReturningFiles);
        FenceManager.Reconcile(next, storage);
        Assert.Equal([OnDesk("a.txt"), Path.Combine(storage.Dir, "b.txt")], next.Fences[0].Items);
        Assert.False(next.ReturningFiles);
    }

    [Fact]
    public void Files_never_come_back_under_a_name_that_another_entry_uses()
    {
        var storage = new DesktopStorage(Dir("Desktop"), Dir("Storage"));
        string stored = Write("Storage/a.txt");
        var doc = Doc("one", stored);
        doc.Fences.Add(new FenceModel { Items = [OnDesk("a.txt")] }); // a deleted file that may come back
        FenceManager.Reconcile(doc, storage);
        Assert.Equal(OnDesk("a (2).txt"), storage.MoveOut(stored));
    }

    [Fact]
    public void A_recovered_layout_is_written_back_without_losing_the_backup()
    {
        var store = new LayoutStore(Layout);
        store.Save(Doc("good")); store.Save(Doc("later"));
        File.WriteAllText(Layout, "\0\0\0\0"); // a power cut
        var start = new LayoutStore(Layout);
        var doc = start.Load();
        Assert.True(start.RecoveredFromBackup);
        start.Save(doc); // what StartAsync does right after reconciling
        Assert.Equal(("good", "good"), (TitleIn(Layout), TitleIn(Layout + ".bak")));
        Assert.False(new LayoutStore(Layout) is var again && again.Load() is not null && again.RecoveredFromBackup);
    }

    // ---- portals ------------------------------------------------------------------------------------

    /// <summary>Stands in for the UI thread.</summary>
    private sealed class Pump : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _queue = [];
        public override void Post(SendOrPostCallback d, object? state) => _queue.Add(() => d(state));

        public void Until(Func<bool> done, string what, int timeoutMs = 15_000)
        {
            var sw = Stopwatch.StartNew();
            while (!done())
            {
                Assert.True(sw.ElapsedMilliseconds < timeoutMs, "Timed out: " + what);
                if (_queue.TryTake(out var a, 20)) a();
            }
        }

        public void For(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
                if (_queue.TryTake(out var a, 20)) a();
        }
    }

    private static string[] Names(FolderPortal p) => p.Items.Select(i => Path.GetFileName(i.ParsingName)).ToArray();

    [Fact]
    public void A_portal_knows_which_folders_it_depends_on()
    {
        var portal = new FenceModel { FolderPath = @"C:\Desk\Projects\Web" };
        Assert.True(FenceManager.ShowsFolder(portal, @"C:\Desk\Projects"));
        Assert.True(FenceManager.ShowsFolder(portal, @"c:\desk\projects\web"));
        Assert.False(FenceManager.ShowsFolder(portal, @"C:\Desk\Projects\Web\sub"));
        Assert.False(FenceManager.ShowsFolder(portal, @"C:\Desk\Proj"));
        Assert.False(FenceManager.ShowsFolder(new FenceModel(), @"C:\Desk"));
    }

    [Fact]
    public void A_portal_of_a_parent_folder_does_not_list_the_storage_folder()
    {
        string home = Dir("home"), storage = Dir("home", "OpenFences Storage");
        Write("home/a.txt"); Dir("home", "OpenFences Storage 2");
        var ui = new Pump();
        using var p = new FolderPortal(home + "\\", SortMode.Name, ui, _ => false, _ => { },
            [storage.ToUpperInvariant(), Path.Combine(_root, "elsewhere", "OpenFences Storage 2")], retryMs: 60_000);
        ui.Until(() => p.State == PortalState.Ready, "first listing");
        Assert.Equal(["OpenFences Storage 2", "a.txt"], Names(p));
        Assert.Equal(2, p.TotalCount);
    }

    [Fact]
    public void An_open_portal_does_not_keep_folders_above_it_from_being_renamed_in_explorer()
    {
        string a = Dir("A"), folder = Dir("A", "B", "C");
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(folder, "tool.exe"));
        var ui = new Pump();
        Write("A/B/C/new.txt");
        using var p = new FolderPortal(folder, SortMode.Name, ui, _ => false, _ => { }, retryMs: 500);
        ui.Until(() => p.Items.Count == 2, "first listing");
        int icons = 0;
        foreach (var i in p.Items) p.Icons.Request(i.Pidl, 48, _ => icons++);
        ui.Until(() => icons == 2, "icons");

        foreach (var level in new[] { folder, Path.GetDirectoryName(folder)!, a })
        {
            string away = level + " away";
            var pidl = Pidl.FromPath(level)!;
            Assert.NotNull(ShellOps.Rename(pidl, Path.GetFileName(away), 0)); // what Explorer does
            Assert.True(Directory.Exists(away) && !Directory.Exists(level), level);
            Assert.NotNull(ShellOps.Rename(Pidl.FromPath(away)!, Path.GetFileName(level), 0));
        }
        ui.Until(() => p.State == PortalState.Ready && p.Items.Count == 2, "back in place");
        Write("A/B/C/later.txt");
        ui.Until(() => p.State == PortalState.Ready && p.Items.Count == 3, "still up to date");
    }

    [Fact]
    public void Explorer_reports_changes_in_a_portal_folder()
    {
        string folder = Dir("watched");
        string a = Write("watched/a.txt");
        var ui = new Pump();
        using var p = new FolderPortal(folder, SortMode.Name, ui, _ => false, _ => { }, retryMs: 3_600_000); // no looking by itself
        ui.Until(() => p.Items.Count == 1, "first listing");
        ui.For(3_000); // the second look after registering is over too
        Write("watched/b.txt");
        ui.Until(() => p.Items.Count == 2, "new file");
        File.AppendAllText(a, "more");
        ui.Until(() => p.StaleIcons.Contains(a), "new content");
        File.SetAttributes(a, FileAttributes.Hidden); // changes neither the folder nor the contents
        ui.Until(() => p.Items.Count == 1, "hidden");
        Assert.NotNull(ShellOps.Rename(Pidl.FromPath(folder)!, "elsewhere", 0));
        ui.Until(() => p.State == PortalState.Unavailable, "the folder itself renamed in Explorer");
    }

    [Fact]
    public void A_change_right_after_registering_is_not_missed()
    {
        // Explorer isn't watching yet in the first milliseconds, and hiding a file leaves no trace in the folder's time.
        string folder = Dir("early");
        string a = Write("early/a.txt");
        var ui = new Pump();
        using var p = new FolderPortal(folder, SortMode.Name, ui, _ => false, _ => { }, retryMs: 3_600_000);
        ui.Until(() => p.Items.Count == 1, "first listing");
        File.SetAttributes(a, FileAttributes.Hidden);
        ui.Until(() => p.Items.Count == 0, "hidden");
    }

    [Fact]
    public void A_portal_notices_by_itself_what_nobody_tells_it()
    {
        string folder = Dir("X", "Y");
        Write("X/Y/1.txt");
        var ui = new Pump();
        using var p = new FolderPortal(folder, SortMode.Name, ui, _ => false, _ => { }, retryMs: 300);
        ui.Until(() => p.Items.Count == 1, "first listing");
        Assert.True(p.IsReachable);
        var pidl = Pidl.FromPath(At("X"))!;
        Assert.NotNull(ShellOps.Rename(pidl, "Z", 0)); // no notification for the folder below
        ui.Until(() => p.State == PortalState.Unavailable, "folder above renamed");
        Assert.False(p.IsReachable);
        Assert.Empty(p.Items);
    }

    [Fact]
    public void Only_the_icons_of_a_few_screens_stay_in_memory()
    {
        var icons = new RecentIcons();
        var inMemory = new HashSet<string>();
        const int perScreen = 40;
        void Scroll(int top)
        {
            icons.NextFrame();
            for (int i = top; i < top + perScreen; i++)
            {
                icons.Touch(($@"C:\F\{i}", 48));
                inMemory.Add($@"C:\F\{i}");
            }
            foreach (var (path, _) in icons.TakeOldest()) Assert.True(inMemory.Remove(path));
            for (int i = top; i < top + perScreen; i++) Assert.Contains($@"C:\F\{i}", inMemory); // never what is on screen
        }
        for (int top = 0; top < 2_000; top += 10) Scroll(top);
        Assert.InRange(inMemory.Count, perScreen * 3, perScreen * 4);
        int before = inMemory.Count;
        for (int top = 1_990; top > 1_990 - perScreen * 2; top -= 10) Scroll(top); // back two screens: all still there
        Assert.True(inMemory.Count <= perScreen * 4 && before > 0);
        Assert.False(icons.Contains((@"C:\F\0", 48)));
        Assert.True(icons.Contains((@"c:\f\1990", 48)));
    }

    [Fact]
    public void A_closed_icon_loader_skips_the_rest_of_its_queue()
    {
        var pidl = Pidl.FromPath(Write("a.txt"))!;
        var ui = new Pump();
        int done = 0;
        var loader = new IconLoader(ui, threads: 1);
        for (int i = 0; i < 2_000; i++) loader.Request(pidl, 48, _ => done++);
        ui.Until(() => done > 0, "first icon");
        loader.Dispose();
        ui.For(2_000); // enough for all of them otherwise
        Assert.InRange(done, 1, 1_000);
    }

    [Fact]
    public void Many_icons_can_be_forgotten_at_once()
    {
        using var r = new Renderer();
        var px = new IconPixels(1, 1, [1, 2, 3, 255]);
        foreach (var n in new[] { "a", "b", "c" }) foreach (int size in new[] { 32, 48 }) r.AddIcon(n, size, px);
        r.ForgetIcons(new HashSet<string>(["A", "C"], StringComparer.OrdinalIgnoreCase).Contains);
        Assert.Equal([("b", 32), ("b", 48)], r.IconPixels(_ => true).Select(i => (i.Name, i.Size)).Order());
        r.RemoveIcon("B", 32);
        Assert.False(r.HasIcon("b", 32));
        Assert.True(r.HasIcon("b", 48));
    }

    // ---- drops and settings ----------------------------------------------------------------------------

    [Fact]
    public void A_slow_drop_is_followed_while_files_keep_arriving()
    {
        var m = new ArrivalMatcher([], ["1", "2", "3", "4"], 4, startedAt: 0);
        var there = new List<string>();
        List<string> Arrive(string file, long at) { there.Add(file); return m.Match(there, _ => false, at); }
        Assert.Equal(["1"], Arrive("1", 25_000));
        Assert.False(m.IsDone(50_000));
        Assert.Equal(["2"], Arrive("2", 54_000));

        m.KeepWaiting(90_000, _ => true); // one big file: nothing else arrives, but it is still being written
        Assert.False(m.IsDone(90_000));
        Assert.Equal(["3"], Arrive("3", 110_000));
        m.KeepWaiting(120_000, _ => throw new InvalidOperationException("no need to open the file yet"));
        m.KeepWaiting(130_000, f => f == "3"); // asked before the time is up, so the next file isn't missed by a moment
        m.KeepWaiting(150_000, _ => false);    // e.g. the user cancelled the rest
        Assert.False(m.IsDone(150_000));
        Assert.True(m.IsDone(160_001));
        Assert.Empty(Arrive("4", 160_001));
        Assert.False(m.IsSlow(30_000));
        Assert.True(m.IsSlow(30_001));

        // The user has the last file of an incomplete drop open: not for ever.
        var open = new ArrivalMatcher([], ["1", "2"], 2, startedAt: 0);
        open.Match(["1"], _ => false, 1_000);
        for (long t = 25_000; t < 4_000_000; t += 10_000) open.KeepWaiting(t, _ => true);
        Assert.False(open.IsDone(3_600_000));
        Assert.True(open.IsDone(3_640_000));

        var nothing = new ArrivalMatcher([], ["1"], 1, startedAt: 0);
        nothing.KeepWaiting(31_000, _ => true);
        Assert.True(nothing.IsDone(31_000));
    }

    /// <summary>The loop of FenceManager.RefreshAsync and its safety net, over a storage folder that only exists in memory.</summary>
    private sealed class Drops
    {
        private readonly List<string> _stored = [];
        private readonly Dictionary<string, string> _owner = [];
        private readonly List<(string Fence, ArrivalMatcher Matcher)> _waiting = [], _recent = [];
        private long _now = 1_000_000;
        public string? InUse;
        public ArrivalMatcher? Dropping;

        public string this[string file] => _owner.GetValueOrDefault(file) ?? "(none)";
        public int Waiting => _waiting.Count;

        public Drops Has(string file, string fence) { _stored.Add(file); _owner[file] = fence; return this; }

        public ArrivalMatcher New(params string[] files) => new(_stored.ToList(), files, files.Length > 0 ? files.Length : null, _now);

        public void Drop(string fence, params string[] files) { _waiting.Add((fence, New(files))); _recent.Add(_waiting[^1]); }

        public void Arrive(string file) { _stored.Add(file); Refresh(); }

        public void Wait(int seconds) { for (int i = 0; i < seconds; i += 10) { _now += 10_000; Refresh(); } }

        private void Refresh()
        {
            List<ArrivalMatcher> all = [.. _waiting.Select(a => a.Matcher)];
            if (Dropping is not null) all.Add(Dropping);
            foreach (var a in _waiting.ToList())
            {
                a.Matcher.KeepWaiting(_now, p => p == InUse);
                foreach (var p in a.Matcher.Match(_stored.Where(p => a.Matcher.MayTake(p, all, _now)), _owner.ContainsKey, _now)) _owner[p] = a.Fence;
                if (a.Matcher.IsDone(_now)) _waiting.Remove(a);
            }
        }

        /// <summary>Where the safety net shows a file nobody took.</summary>
        public string Rescue(string file, params string[] fences)
        {
            Assert.Equal("(none)", this[file]);
            var models = fences.Select(t => new FenceModel { Title = t, Items = [.. _stored.Where(p => this[p] == t)] }).ToList();
            var owner = ArrivalMatcher.OwnerOf(file, _recent.Select(r => r.Matcher).ToList(), _now);
            string? title = owner is null ? null : _recent.Find(r => r.Matcher == owner).Fence;
            var drop = title is null ? null : models.Find(m => m.Title == title) ?? new FenceModel { Title = title }; // that fence is gone
            var (fence, toDesktop) = StrayFinder.PlaceFor(new Stray(file, false), drop, models, insideDesktop: false);
            return fence?.Title ?? (toDesktop ? "(desktop)" : "(stays)");
        }
    }

    private static Drops CopyingVideos()
    {
        var d = new Drops { InUse = "v1.mp4" }.Has("report.pdf", "Work");
        d.Drop("Videos", "v1.mp4", "v2.mp4", "v3.mp4");
        d.Arrive("v1.mp4");
        d.Wait(300); // the first one is still being copied after five minutes
        return d;
    }

    [Fact]
    public void A_waiting_drop_does_not_take_what_was_dropped_into_another_fence()
    {
        var d = CopyingVideos();
        d.Drop("Work", "report.pdf");
        d.Arrive("report (2).pdf"); // Explorer asked: "Keep both"
        d.Drop("Mail");
        d.Arrive("invoice.pdf");    // an attachment: its name isn't known before
        Assert.Equal(("Work", "Mail"), (d["report (2).pdf"], d["invoice.pdf"]));

        d.InUse = "v2.mp4";
        d.Arrive("v2.mp4");
        d.Wait(120);
        d.Arrive("v3.mp4"); // and the videos are still complete
        Assert.Equal(("Videos", "Videos"), (d["v2.mp4"], d["v3.mp4"]));
        Assert.Equal(0, d.Waiting);
    }

    [Fact]
    public void Drops_are_told_apart_by_name_first()
    {
        var d = CopyingVideos();
        d.Drop("Mail");
        d.Arrive("v2 (2).mp4"); // kept both: still a video of the older drop
        Assert.Equal("Videos", d["v2 (2).mp4"]);
        d.Drop("Other", "v3.mp4"); // the same name from another folder, copied at once
        d.Arrive("v3.mp4");
        Assert.Equal("Other", d["v3.mp4"]);
        d.Arrive("v3 (2).mp4");
        Assert.Equal("Videos", d["v3 (2).mp4"]);

        // Names that only look similar.
        var m = new ArrivalMatcher([], [@"C:\S\a.txt", @"C:\S\my.folder"], 2, startedAt: 0);
        ArrivalMatcher[] alone = [m];
        foreach (var yes in new[] { @"C:\S\A (2).txt", @"C:\S\a (13).TXT", @"C:\S\my.folder (2)" }) Assert.True(m.MayTake(yes, alone, 60_000), yes);
        foreach (var no in new[] { @"C:\S\a ().txt", @"C:\S\a (x).txt", @"C:\S\a (2).pdf", @"C:\S\ab (2).txt", @"C:\S\a (2) (2.txt", @"C:\S\a.tx" }) Assert.False(m.MayTake(no, alone, 60_000), no);
        Assert.True(m.MayTake(@"C:\S\a.txt - Shortcut.lnk", alone, 5_000)); // right after the drop it can only be from there
    }

    [Fact]
    public void A_drop_waits_for_nothing_when_the_rest_was_skipped()
    {
        var d = new Drops();
        d.Drop("Folders", "A", "B");
        d.Arrive("A"); // the user skipped B
        d.Wait(50);
        Assert.Equal(0, d.Waiting);
        d.Drop("Mail");
        d.Arrive("invoice.pdf");
        Assert.Equal("Mail", d["invoice.pdf"]);
    }

    [Fact]
    public void While_the_shell_works_on_a_drop_older_ones_leave_its_files_alone()
    {
        var d = new Drops();
        d.Drop("First", "1.txt", "2.txt");
        d.Dropping = d.New(); // Explorer's question keeps the call from returning
        d.Arrive("invoice.pdf");
        d.Arrive("2.txt");
        Assert.Equal(("(none)", "First"), (d["invoice.pdf"], d["2.txt"]));

        var m = new ArrivalMatcher([], ["a"], 1, startedAt: 0);
        m.Restart(100_000); // returned after 100 s
        Assert.False(m.IsDone(120_000));
        Assert.Equal(["a"], m.Match(["a"], _ => false, 120_000));
    }

    [Fact]
    public void Late_files_go_to_the_drop_they_came_from()
    {
        var d = new Drops().Has("a.txt", "Work").Has("old.txt", "Work");
        d.Drop("Work", "a.txt", "b.txt");
        d.Arrive("b.txt");
        d.Wait(60); // Explorer's question for a.txt is still open
        d.Drop("Other", "c.txt");
        d.Arrive("c.txt");
        d.Wait(60);
        d.Arrive("a (2).txt");
        d.Arrive("something.txt");
        Assert.Equal(0, d.Waiting);
        Assert.Equal("Work", d.Rescue("a (2).txt", "First", "Work", "Other"));
        Assert.Equal("First", d.Rescue("something.txt", "First", "Work", "Other")); // from none of them
        Assert.Equal("Other", d.Rescue("a (2).txt", "Other")); // the fence of its drop was removed
        d.Arrive("c.pdf"); // a program exported c.txt
        Assert.Equal("Other", d.Rescue("c.pdf", "First", "Work", "Other"));
        Assert.Equal("(desktop)", d.Rescue("c.pdf"));
    }

    [Fact]
    public void A_file_in_no_fence_is_shown_where_it_lies()
    {
        const string s = @"C:\S\";
        var portal = new FenceModel { Title = "portal", FolderPath = @"C:\X" };
        var first = new FenceModel { Title = "first", Items = [s + "app.lnk", s + "a"] };
        var second = new FenceModel { Title = "second", Items = [s + "report.docx", s + "app.db", s + "X.blend", "::{645FF040-5081-101B-9F08-00AA002F954E}"] };
        FenceModel[] all = [portal, first, second];
        string? In(string name, FenceModel? drop = null, bool inside = false) => StrayFinder.PlaceFor(new Stray(s + name, false), drop, all, inside).Fence?.Title;

        Assert.Equal(("second", "second", "second"), (In("Report.pdf"), In("app.db-wal"), In("x.blend1")));
        Assert.Equal(("first", "first"), (In("app.ini"), In("unrelated.txt")));
        Assert.Equal("first", In("report.pdf", drop: first)); // the drop counts most
        Assert.Equal("second", In("report.pdf", drop: portal));

        // Synced storage: another PC may have it in a fence. Only what was dropped here is ours.
        Assert.Equal((null, false), StrayFinder.PlaceFor(new Stray(s + "report.pdf", false), null, all, insideDesktop: true));
        Assert.Equal("first", In("report.pdf", drop: first, inside: true));

        // It only moves when nothing could show it, and never while something may still be unpacking it.
        Assert.Equal((null, true), StrayFinder.PlaceFor(new Stray(s + "report.pdf", false), null, [portal], false));
        Assert.Equal((null, false), StrayFinder.PlaceFor(new Stray(s + "archive", TooBig: true), null, [portal], false));
        Assert.Equal((first, false), StrayFinder.PlaceFor(new Stray(s + "archive", TooBig: true), null, all, false));
    }

    [Fact]
    public void A_drop_does_not_claim_files_of_other_programs()
    {
        const long hours = 3 * 3_600_000;
        var files = new ArrivalMatcher(["report.docx"], ["photo.jpg", "skipped.txt"], 2, startedAt: 0);
        Assert.Equal(["photo.jpg"], files.Match(["photo.jpg"], _ => false, 100));
        Assert.Same(files, ArrivalMatcher.OwnerOf("photo.jpg - Shortcut.lnk", [files], 200)); // a name the shell chose
        Assert.Null(ArrivalMatcher.OwnerOf("report.pdf", [files], hours));
        Assert.Same(files, ArrivalMatcher.OwnerOf("skipped.txt", [files], hours));
        Assert.Same(files, ArrivalMatcher.OwnerOf("skipped (2).txt", [files], hours));

        var mail = new ArrivalMatcher(["report.docx"], [], null, startedAt: 0); // no names known
        Assert.Same(mail, ArrivalMatcher.OwnerOf("invoice.pdf", [mail], 120_000));
        Assert.Null(ArrivalMatcher.OwnerOf("invoice.pdf", [mail], 600_000));

        // Word opens report.docx while the attachment is still awaited.
        Assert.False(mail.MayTake("~$report.docx", [mail], 5_000));
        Assert.False(mail.MayTake("~WRD0001.tmp", [mail], 5_000));
        Assert.True(mail.MayTake("invoice.pdf", [mail], 5_000));
        var temp = new ArrivalMatcher([], ["dump.tmp"], 1, startedAt: 0);
        Assert.True(temp.MayTake("dump.tmp", [temp], 5_000)); // dropped on purpose
    }

    /// <summary>Saves the way Blender and others do; <paramref name="late"/>: the first notification is handled between the two renames.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public void A_program_that_keeps_a_backup_does_not_take_the_document_out_of_its_fence(bool late)
    {
        const string doc = @"C:\S\x.blend", backup = @"C:\S\x.blend1", temp = @"C:\S\x.blend@";
        var layout = new LayoutDocument { Fences = [new FenceModel { Items = [backup] }, new FenceModel { Items = [@"C:\S\a", doc] }] };
        var guard = new ShellRenameGuard();
        var disk = new HashSet<string>([doc, backup]);
        void Handle(string from, string to, long now) // FenceManager.OnShellChange
        {
            foreach (var (name, other) in guard.TakeReappeared(disk.Contains, now)) FenceManager.RenameEntry(layout, other, name);
            if (guard.ShouldFollow(from, to, disk.Contains, now) && FenceManager.RenameEntry(layout, from, to)) guard.Followed(from, to, now);
        }
        for (int save = 1; save <= 4; save++)
        {
            long now = save * 60_000;
            disk.Remove(doc); // now x.blend1
            if (late) Handle(doc, backup, now);
            disk.Add(doc);
            if (!late) Handle(doc, backup, now);
            Handle(temp, doc, now + 50);
            Assert.Equal([@"C:\S\a", doc], layout.Fences[1].Items);
            Assert.DoesNotContain(doc, layout.Fences[0].Items);
        }
    }

    [Fact]
    public void Renames_by_the_user_are_followed()
    {
        var disk = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\S\New.txt" };
        var guard = new ShellRenameGuard();
        Assert.True(guard.ShouldFollow(@"C:\S\old.txt", @"C:\S\New.txt", disk.Contains, 0));
        Assert.True(guard.ShouldFollow(@"C:\S\new.txt", @"C:\S\New.txt", disk.Contains, 0)); // only the case

        guard.Followed(@"C:\S\old.txt", @"C:\S\New.txt", 0);
        guard.Followed(@"C:\S\new.txt", @"C:\S\New.txt", 0);
        Assert.Empty(guard.TakeReappeared(disk.Contains, 100));
        disk.Add(@"C:\S\old.txt"); // a new file of the old name, some time later
        Assert.Empty(guard.TakeReappeared(disk.Contains, 10_000));

        var doc = Doc("f", @"C:\S\new.txt", @"C:\S\b.txt");
        Assert.True(FenceManager.RenameEntry(doc, @"C:\S\new.txt", @"C:\S\New.txt"));
        Assert.False(FenceManager.RenameEntry(doc, @"C:\S\nothing.txt", @"C:\S\b.txt"));
        Assert.Equal([@"C:\S\New.txt", @"C:\S\b.txt"], doc.Fences[0].Items);
    }

    /// <summary>F2 in a fence: the shell's notification can arrive before the rename call returns.</summary>
    [Fact]
    public void A_rename_reported_twice_keeps_the_item_in_its_fence()
    {
        var doc = new LayoutDocument();
        doc.Fences.Add(new FenceModel { Items = [@"C:\S\a.txt", @"C:\S\old.txt", @"C:\S\z.txt"] });
        Assert.True(FenceManager.RenameEntry(doc, @"C:\S\old.txt", @"C:\S\new.txt"));  // the notification
        Assert.False(FenceManager.RenameEntry(doc, @"C:\S\old.txt", @"C:\S\new.txt")); // the call itself
        Assert.Equal([@"C:\S\a.txt", @"C:\S\new.txt", @"C:\S\z.txt"], doc.Fences[0].Items);
    }

    [Fact]
    public void A_folder_is_in_use_only_while_it_changes()
    {
        string folder = Dir("copy");
        string file = Write("copy/1.bin");
        var probe = new DesktopProbe();
        // A virus scanner may still have the new file open for a moment.
        void Settles() => Assert.True(SpinWait.SpinUntil(() => !probe.IsInUse(folder), 5_000));
        Assert.True(probe.IsInUse(folder)); // can't tell yet
        Settles();
        Write("copy/sub/2.bin");
        Assert.True(probe.IsInUse(folder));
        Settles();
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) Assert.True(probe.IsInUse(folder));
        Settles();
        Assert.False(probe.IsInUse(At("gone")));
    }

    [Fact]
    public void Lost_files_are_found_once_nobody_works_on_them()
    {
        var storage = new DesktopStorage(Dir("Desktop"), Dir("Storage"));
        string fenced = Write("Storage/fenced.txt"), lost = Write("Storage/lost.txt"), open = Write("Storage/open.txt"), folder = Dir("Storage", "folder");
        Write("Storage/x.pdf.crdownload"); Write("Storage/~$letter.docx"); Write("Storage/desktop.ini");
        File.SetAttributes(Write("Storage/.~lock.letter.odt#"), FileAttributes.Hidden);
        void Scanned() => Assert.True(SpinWait.SpinUntil(() => storage.List().Where(File.Exists).All(Native.CanOpenExclusively), 5_000)); // by a virus scanner
        Scanned();
        var finder = new StrayFinder();
        var claimed = new HashSet<string>([fenced.ToUpperInvariant()], StringComparer.OrdinalIgnoreCase);
        List<string> Looks(int n) { for (int i = 1; i < n; i++) Assert.Empty(finder.Look(storage, claimed)); return finder.Look(storage, claimed).ConvertAll(s => s.Path); }
        using (new FileStream(open, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(Looks(3));
            File.AppendAllText(lost, "more"); // still being written: counts from here again
            Assert.True(SpinWait.SpinUntil(() => Native.CanOpenExclusively(lost), 5_000));
            Assert.Equal([folder], Looks(1));
            finder.Postpone(folder);
            Assert.Equal([lost], Looks(3));
            finder.Reset(); // a drop has begun
            Assert.Equal([folder, lost], Looks(4).Order());
        }
        Assert.Equal([folder, lost], Looks(1).Order()); // the open one counts from when it was closed
        finder.Look(storage, claimed);
        Assert.Equal([folder, lost, open], Looks(1).Order());
    }

    [Fact]
    public void Files_put_aside_for_the_recycle_bin_are_known_as_such()
    {
        var storage = new DesktopStorage(Dir("Desktop"), Dir("Storage"));
        string app = Write("Storage/app.lnk");
        Assert.Equal(DesktopStorage.Outcome.Moved, storage.SetAside(app, out string aside));
        Assert.True(storage.IsAside(aside));
        Assert.True(storage.RestoreAside(aside, app));
        Assert.False(storage.IsAside(aside));
        Assert.False(storage.IsAside(app));

        storage.SetAside(app, out aside);
        storage.ForgetAside(aside); // recycled: a file that has this name later is a normal one
        Assert.False(storage.IsAside(aside));
    }

    [Fact]
    public void An_empty_developer_variable_counts_as_not_set()
    {
        const string name = "OPENFENCES_TEST_EMPTY";
        try
        {
            Environment.SetEnvironmentVariable(name, "");
            Assert.Null(AppPaths.NonEmpty(name));
            Environment.SetEnvironmentVariable(name, "x");
            Assert.Equal("x", AppPaths.NonEmpty(name));
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
        Assert.Null(AppPaths.NonEmpty(name));
    }
}
