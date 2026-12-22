using System.Collections.Concurrent;
using System.Diagnostics;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Fences;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;
using Vortice.Mathematics;

namespace OpenFences.Tests;

/// <summary>0.2.0 app integration that needs no desktop: sandbox guard, folder portals, collecting, fence colours.</summary>
public sealed class V020AppTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "OpenFencesV020-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly Pump _ui = new();
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        foreach (var d in _open) d.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Stands in for the UI thread's message loop.</summary>
    private sealed class Pump : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _queue = [];
        public override void Post(SendOrPostCallback d, object? state) => _queue.Add(() => d(state));

        public void Until(Func<bool> done, string what, int timeoutMs = 10_000)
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
            while (sw.ElapsedMilliseconds < ms) if (_queue.TryTake(out var a, 20)) a();
        }
    }

    private string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;

    private string Write(string path, string text = "x")
    {
        string full = Path.GetFullPath(Path.Combine(_root, path));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    // ---- sandbox ---------------------------------------------------------------------------

    [Fact]
    public void Sandbox_refuses_real_folders_their_parents_and_their_contents()
    {
        string desktop = Dir("user", "Desktop"), storage = Dir("user", "Storage");
        string[] real = [desktop, storage];
        Assert.NotNull(SandboxGuard.Conflict([desktop], real));
        Assert.NotNull(SandboxGuard.Conflict([desktop.ToUpperInvariant() + "\\"], real));
        Assert.NotNull(SandboxGuard.Conflict([Path.Combine(_root, "user")], real));         // parent
        Assert.NotNull(SandboxGuard.Conflict([Path.Combine(desktop, "not", "there")], real)); // inside, missing
        Assert.NotNull(SandboxGuard.Conflict([Dir("ok"), Path.Combine(storage, "sub")], real));
        Assert.Null(SandboxGuard.Conflict([Dir("ok"), Dir("user", "Desktop2")], real));

        string link = Path.Combine(_root, "link");
        Junction(link, desktop);
        Assert.NotNull(SandboxGuard.Conflict([link], real));
        Assert.NotNull(SandboxGuard.Conflict([Path.Combine(link, "new")], real));
    }

    [Fact]
    public void Sandbox_knows_the_real_folders_of_this_user()
    {
        var real = SandboxGuard.RealFolders();
        Assert.NotNull(real);
        foreach (var folder in real) Assert.NotNull(SandboxGuard.Conflict([folder], real));
        Assert.NotNull(SandboxGuard.Conflict([Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)], real));
        Assert.NotNull(SandboxGuard.Conflict([Path.GetPathRoot(real[0])!], real));
        Assert.Null(SandboxGuard.Conflict([_root], real));
    }

    [Fact]
    public void Sandbox_instance_name_depends_on_the_data_folder_only()
    {
        string a = Dir("a");
        Assert.Equal(SandboxGuard.Suffix(a), SandboxGuard.Suffix(a.ToUpperInvariant() + "\\"));
        Assert.NotEqual(SandboxGuard.Suffix(a), SandboxGuard.Suffix(Dir("b")));
        Assert.False(AppPaths.Sandbox); // only OPENFENCES_DATA_DIR is set here
        Assert.Equal(@"Local\OpenFences.SingleInstance", SandboxGuard.MutexName);
    }

    // ---- folder portals --------------------------------------------------------------------

    private FolderPortal Portal(string folder, SortMode sort = SortMode.Name, Func<string, bool>? forbidden = null,
        Action<IReadOnlyList<string>>? changed = null)
    {
        var p = new FolderPortal(folder, sort, _ui, forbidden ?? (_ => false), changed ?? (_ => { }), retryMs: 200);
        _open.Add(p);
        return p;
    }

    private static string[] Names(FolderPortal p) => p.Items.Select(i => Path.GetFileName(i.ParsingName)).ToArray();

    [Fact]
    public void Portal_lists_visible_entries_folders_first()
    {
        string dir = Dir("portal");
        Write("portal/file10.txt"); Write("portal/file2.txt"); Dir("portal", "zoo");
        File.SetAttributes(Write("portal/secret.txt"), FileAttributes.Hidden);
        File.SetAttributes(Write("portal/desktop.ini"), FileAttributes.System);
        var p = Portal(dir);
        Assert.Equal(PortalState.Loading, p.State);
        _ui.Until(() => p.State == PortalState.Ready, "first listing");
        Assert.Equal(["zoo", "file2.txt", "file10.txt"], Names(p));
        Assert.All(p.Items, i => Assert.False(i.Stored));
        Assert.Equal(3, p.TotalCount);
        Assert.NotNull(p.FolderPidl);
        Assert.True(p.Contains(Path.Combine(dir, "file2.txt")));
        Assert.False(p.Contains(Path.Combine(dir, "zoo", "deeper.txt")));
        Assert.False(p.Contains("::{645FF040-5081-101B-9F08-00AA002F954E}"));
    }

    [Fact]
    public void Portal_follows_new_renamed_deleted_and_hidden_files()
    {
        string dir = Dir("live");
        string a = Write("live/a.txt");
        var gone = new List<string>();
        var p = Portal(dir, changed: gone.AddRange);
        _ui.Until(() => p.Items.Count == 1, "first listing");
        var first = p.Items[0];

        string b = Write("live/b.txt");
        _ui.Until(() => p.Items.Count == 2, "new file");
        Assert.Same(first, p.Items[0]); // not resolved again

        File.Move(b, Path.Combine(dir, "c.txt"));
        _ui.Until(() => Names(p).SequenceEqual(["a.txt", "c.txt"]), "rename");
        Assert.Contains(b, gone);

        File.Delete(a);
        _ui.Until(() => Names(p).SequenceEqual(["c.txt"]), "delete");
        Assert.Contains(a, gone);

        File.SetAttributes(Path.Combine(dir, "c.txt"), FileAttributes.Hidden);
        _ui.Until(() => p.Items.Count == 0, "hidden");
        Assert.Equal(PortalState.Ready, p.State);
    }

    [Fact]
    public void Portal_renews_the_icon_of_a_changed_file_only()
    {
        string dir = Dir("content");
        string a = Write("content/a.txt"), b = Write("content/b.txt");
        var p = Portal(dir);
        _ui.Until(() => p.Items.Count == 2, "first listing");
        var (ia, ib) = (p.Items[0], p.Items[1]);
        File.AppendAllText(a, "more");
        _ui.Until(() => p.StaleIcons.Count > 0, "content change");
        Assert.Equal([a], p.StaleIcons);
        Assert.NotSame(ia, p.Items[0]); // the shell's item id contains size and time
        Assert.Same(ib, p.Items[1]);
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void Portal_says_so_while_the_folder_is_missing_and_recovers()
    {
        string dir = Path.Combine(_root, "usb", "photos");
        var p = Portal(dir);
        _ui.Until(() => p.State == PortalState.Unavailable, "missing folder");
        Assert.Empty(p.Items);

        Write("usb/photos/1.txt");
        _ui.Until(() => p.State == PortalState.Ready && p.Items.Count == 1, "folder appears");

        Directory.Move(dir, dir + "-away"); // e.g. renamed: its own watcher says nothing
        _ui.Until(() => p.State == PortalState.Unavailable, "folder renamed");
        Assert.Empty(p.Items);

        Directory.Move(dir + "-away", dir);
        _ui.Until(() => p.State == PortalState.Ready && p.Items.Count == 1, "folder is back");
        Write("usb/photos/2.txt");
        _ui.Until(() => p.Items.Count == 2, "live again");
    }

    [Fact]
    public void Portal_order_can_change_and_survives_updates()
    {
        string dir = Dir("sorted");
        File.SetLastWriteTimeUtc(Write("sorted/a.zip"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(Write("sorted/b.doc"), new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var p = Portal(dir);
        _ui.Until(() => p.Items.Count == 2, "first listing");
        Assert.Equal(["a.zip", "b.doc"], Names(p));
        p.SetSort(SortMode.Type);
        Assert.Equal(["b.doc", "a.zip"], Names(p));
        p.SetSort(SortMode.Modified);
        File.SetLastWriteTimeUtc(Write("sorted/c.txt"), new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _ui.Until(() => Names(p).SequenceEqual(["b.doc", "c.txt", "a.zip"]), "sorted by date");
    }

    [Fact]
    public void Portal_shows_at_most_2000_items()
    {
        string dir = Dir("many");
        for (int i = 0; i < FolderPortal.MaxItems + 5; i++) File.Create(Path.Combine(dir, $"f{i}.txt")).Dispose();
        var p = Portal(dir);
        _ui.Until(() => p.State == PortalState.Ready, "big folder", 60_000);
        Assert.Equal(FolderPortal.MaxItems, p.Items.Count);
        Assert.Equal(FolderPortal.MaxItems + 5, p.TotalCount);
        Assert.Equal("f0.txt", Names(p)[0]);
        Assert.DoesNotContain("f2004.txt", Names(p));
    }

    [Fact]
    public void Portal_reports_nothing_after_it_was_closed()
    {
        string dir = Dir("closed");
        int calls = 0;
        var p = Portal(dir, changed: _ => calls++);
        p.Dispose();
        Write("closed/late.txt");
        _ui.For(600);
        Assert.Equal(0, calls);
        Assert.Empty(p.Items);
    }

    [Fact]
    public void Storage_can_not_be_shown_in_a_portal()
    {
        string storage = Dir("user", "OpenFences Storage"), inside = Dir("user", "Desktop", ".OpenFences");
        string[] mine = [storage, inside, Path.Combine(_root, "never", "created")];
        Assert.True(FenceManager.IsForbiddenPortal(storage, mine));
        Assert.True(FenceManager.IsForbiddenPortal(storage + "\\", mine));
        Assert.True(FenceManager.IsForbiddenPortal(Dir("user", "OpenFences Storage", "album"), mine));
        Assert.True(FenceManager.IsForbiddenPortal(inside.ToLowerInvariant(), mine));
        Assert.False(FenceManager.IsForbiddenPortal(Path.Combine(_root, "user", "Desktop"), mine));
        Assert.False(FenceManager.IsForbiddenPortal(Dir("user", "OpenFences Storage 2"), mine));

        string link = Path.Combine(_root, "innocent");
        Junction(link, storage);
        Assert.True(FenceManager.IsForbiddenPortal(link, mine));

        Write("user/OpenFences Storage/fenced.txt");
        var p = Portal(link, forbidden: f => FenceManager.IsForbiddenPortal(f, mine)); // e.g. from an edited layout
        _ui.Until(() => p.State != PortalState.Loading, "refused");
        Assert.Equal(PortalState.NotAllowed, p.State);
        Assert.Empty(p.Items);
    }

    [Fact]
    public void Storage_code_ignores_portals()
    {
        string desk = Dir("Desktop"), store = Dir("Storage"), folder = Dir("Projects");
        string mine = Write("Projects/plan.txt"), fenced = Write("Storage/fenced.txt"), lost = Write("Storage/lost.txt");
        var storage = new DesktopStorage(desk, store);
        var doc = new LayoutDocument
        {
            Fences = [new FenceModel { Title = "Projects", FolderPath = folder }, new FenceModel { Title = "Normal", Items = [fenced] }],
        };

        Assert.Equal((0, 0, 1), FenceManager.Reconcile(doc, storage)); // only the unclaimed file goes back
        Assert.True(File.Exists(Path.Combine(desk, "lost.txt")));
        Assert.Equal((1, 0), FenceManager.ReturnAll(doc, storage));
        Assert.True(File.Exists(Path.Combine(desk, "fenced.txt")));
        Assert.False(File.Exists(lost));

        Assert.True(File.Exists(mine));
        Assert.Equal([mine], Directory.GetFileSystemEntries(folder));
        Assert.Empty(doc.Fences[0].Items);
        Assert.Equal(folder, doc.Fences[0].FolderPath);
    }

    [Fact]
    public void Items_in_a_damaged_portal_entry_go_back_to_the_desktop()
    {
        string desk = Dir("Desktop"), stored = Write("Storage/a.txt");
        var storage = new DesktopStorage(desk, Path.Combine(_root, "Storage"));
        var doc = new LayoutDocument { Fences = [new FenceModel { FolderPath = Dir("Projects"), Items = [stored] }, new FenceModel { Items = ["keep"] }] };
        FenceManager.ClearPortalItems(doc);
        FenceManager.Reconcile(doc, storage);
        Assert.Empty(doc.Fences[0].Items);
        Assert.Equal(["keep"], doc.Fences[1].Items);
        Assert.True(File.Exists(Path.Combine(desk, "a.txt")));
    }

    // ---- collecting new desktop items ------------------------------------------------------

    private static readonly CollectRule[] Documents = [new(ItemKinds.Documents | ItemKinds.Folders, null)];
    private bool _busy;

    private (List<string> Found, long Recheck) Pass(DesktopCollector c, CollectRule[]? rules = null, string[]? fenced = null)
    {
        var r = c.RunAsync([Path.Combine(_root, "Desktop")], Directory.GetFileSystemEntries(Path.Combine(_root, "Desktop")), fenced ?? [], rules ?? Documents, () => _busy).GetAwaiter().GetResult();
        return (r.Found.Select(x => Path.GetFileName(x.Path)).ToList(), r.RecheckMs);
    }

    /// <summary>A collector that already knows everything on the "desktop"; new files settle at once.</summary>
    private DesktopCollector Armed()
    {
        Dir("Desktop");
        var c = new DesktopCollector(fileSettleMs: 0, folderSettleMs: 0, armDelayMs: 0);
        c.StartArming();
        Assert.False(c.Armed);
        Assert.Empty(Pass(c).Found);
        Assert.True(c.Armed);
        return c;
    }

    [Fact]
    public void Collects_new_items_but_never_what_was_there()
    {
        Write("Desktop/old.txt");
        var c = Armed();
        Write("Desktop/new.txt"); Write("Desktop/picture.png"); Write("Desktop/x.pdf.crdownload"); Dir("Desktop", "folder");
        Assert.Equal(["folder", "new.txt"], Pass(c).Found.Order());
        Assert.Empty(Pass(c).Found);
    }

    [Fact]
    public void Nothing_is_collected_until_a_complete_pass_after_the_delay()
    {
        Dir("Desktop");
        var c = new DesktopCollector(0, 0, armDelayMs: 300);
        Assert.Empty(Pass(c).Found);       // desktop not read yet
        c.StartArming();
        var (found, recheck) = Pass(c);
        Assert.Empty(found);
        Assert.InRange(recheck, 1, 300);   // asks to be called when the delay is over
        Write("Desktop/late.txt");         // e.g. Explorer's first lists were incomplete
        Thread.Sleep(350);
        Assert.Empty(Pass(c).Found);
        Write("Desktop/new.txt");
        Assert.Equal(["new.txt"], Pass(c).Found);
        c.StartArming();                   // Explorer restarted
        Write("Desktop/new2.txt");
        Assert.Empty(Pass(c).Found);
    }

    [Fact]
    public void What_left_a_fence_is_not_collected_again()
    {
        var c = Armed();
        c.MarkKnown(Path.Combine(_root, "Desktop", "a (2).txt")); // announced before it arrives
        Assert.True(c.WasMarked(Path.Combine(_root, "desktop", "A (2).txt")));
        Assert.Empty(Pass(c).Found);
        Write("Desktop/a (2).txt");
        Assert.Empty(Pass(c).Found);

        string stored = Write("Storage/cut.txt");                 // cut from the fence, pasted on the desktop by the user
        Assert.Empty(Pass(c, fenced: [stored]).Found);
        File.Move(stored, Path.Combine(_root, "Desktop", "cut.txt"));
        Assert.Empty(Pass(c).Found);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Renaming_an_old_item_does_not_make_it_new(bool reported)
    {
        string old = Write("Desktop/old.txt"), now = Path.Combine(_root, "Desktop", "renamed.txt");
        var c = Armed();
        Pass(c);
        File.Move(old, now);
        if (reported) c.Renamed(old, now);
        Assert.Empty(Pass(c).Found);
        Assert.Empty(Pass(c).Found);
    }

    [Fact]
    public void Finished_downloads_and_freshly_named_files_are_new()
    {
        var c = Armed();
        Pass(c);
        string part = Write("Desktop/report.pdf.crdownload"), report = Path.Combine(_root, "Desktop", "report.pdf");
        Assert.Empty(Pass(c).Found);
        File.Move(part, report);
        c.Renamed(part, report);
        Assert.Equal(["report.pdf"], Pass(c).Found);

        // Explorer: New > Text Document, then the user types the name.
        _busy = true;
        string fresh = Write("Desktop/New Text Document.txt"), named = Path.Combine(_root, "Desktop", "notes.txt");
        var (found, recheck) = Pass(c);
        Assert.Empty(found);
        Assert.True(recheck > 0);
        File.Move(fresh, named);
        c.Renamed(fresh, named);
        _busy = false;
        Assert.Equal(["notes.txt"], Pass(c).Found);
    }

    [Fact]
    public void Saving_by_replacing_the_file_does_not_make_it_new()
    {
        string file = Write("Desktop/essay.txt");
        var c = Armed();
        Pass(c);
        File.Delete(file);
        Assert.True(Pass(c).Recheck > 0); // looks again when the grace period is over
        Write("Desktop/essay.txt", "second version");
        Assert.Empty(Pass(c).Found);
    }

    [Fact]
    public void A_rule_added_later_only_affects_later_items()
    {
        Write("Desktop/before.txt");
        var c = Armed();
        CollectRule[] none = [default];
        Write("Desktop/meanwhile.txt");
        Assert.Empty(Pass(c, none).Found);
        Assert.Empty(Pass(c).Found);
        Write("Desktop/after.txt");
        Assert.Equal(["after.txt"], Pass(c).Found);
    }

    [Fact]
    public void Probe_sees_nested_changes_and_open_files()
    {
        string folder = Dir("Desktop", "copying"), nested = Write("Desktop/copying/sub/big.bin");
        var probe = new DesktopProbe();
        CollectProbe Settled()
        {
            // NTFS updates the times in a directory listing with a delay.
            for (var last = probe.Probe(folder)!.Value; ; Thread.Sleep(50))
            {
                var next = probe.Probe(folder)!.Value;
                if (next.Stamp == last.Stamp) return next;
                last = next;
            }
        }
        var first = Settled();
        Assert.True(first.IsDirectory);
        Assert.False(first.Busy);

        using (var writer = new FileStream(nested, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            writer.Write(new byte[1000]);
            writer.Flush();
            Assert.True(Settled().Busy);
        }
        Assert.NotEqual(first.Stamp, Settled().Stamp);
        Assert.False(Settled().Busy);

        Assert.Null(probe.Probe(Path.Combine(_root, "Desktop", "gone.txt")));
        string hidden = Write("Desktop/hidden.txt");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        Assert.Null(probe.Probe(hidden));
    }

    // ---- faster start: reading items on worker threads ----------------------------------------

    [Fact]
    public void Reading_a_shortcut_does_not_keep_it_from_being_moved()
    {
        string exe = Write("app.exe"), here = Path.Combine(_root, "App.lnk"), there = Path.Combine(_root, "moved.lnk");
        ShellOps.CreateShortcutForTest(here, exe, "--arg");
        bool stop = false;
        int reads = 0;
        var readers = Enumerable.Range(0, 3).Select(_ =>
        {
            var t = new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                    if (ShellOps.ReadShortcutTarget(here) is { } target && target.TargetPath == exe) Interlocked.Increment(ref reads);
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            return t;
        }).ToList();
        try
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 500 || Volatile.Read(ref reads) == 0)
            {
                Assert.True(sw.ElapsedMilliseconds < 10_000);
                File.Move(here, there); // throws while anyone keeps the file from being moved
                File.Move(there, here);
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            readers.ForEach(t => t.Join());
        }
    }

    [Fact]
    public void Item_facts_tell_locked_missing_and_changed_apart()
    {
        string exe = Write("app.exe"), lnk = Path.Combine(_root, "App.lnk");
        ShellOps.CreateShortcutForTest(lnk, exe);
        var first = ItemFacts.Read(lnk);
        Assert.Equal(exe, first.Target?.TargetPath);
        Assert.NotEqual(0, first.Stamp);
        Assert.Equal(first, ItemFacts.Read(lnk));

        using (new FileStream(lnk, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(ItemFacts.Read(lnk).Locked);
            // Already known, and not rewritten since: no need to open it.
            var known = new Dictionary<string, (long, ShortcutTarget?)> { [lnk] = (first.WriteTicks, first.Target) };
            Assert.Equal(first, ItemFacts.Read(lnk, known));
        }

        File.WriteAllText(exe, "a new version");
        Assert.NotEqual(first.Stamp, ItemFacts.Read(lnk).Stamp);

        var gone = ItemFacts.Read(Path.Combine(_root, "gone.lnk"));
        Assert.Equal((0L, false), (gone.Stamp, gone.Locked));
        Assert.Equal(0, ItemFacts.Read("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}").Stamp);
    }

    [Fact]
    public void Cached_icons_are_found_again_after_a_move_but_not_after_a_change()
    {
        string stored = Write("Storage/note.txt"), desktop = Path.Combine(Dir("Desktop"), "note.txt");
        string file = Path.Combine(_root, "iconcache.bin");
        var px = new IconPixels(1, 1, [1, 2, 3, 255]);
        IconCache.Load(file).Save([(stored, 32, px), (stored, 48, px)]);
        var cache = IconCache.Load(file);

        File.Move(stored, desktop); // what a normal exit does
        Assert.Equal([32, 48], cache.Find(stored.ToUpperInvariant(), ItemFacts.Read(desktop).Stamp).Select(i => i.Size).Order());
        File.WriteAllText(desktop, "changed");
        Assert.Empty(cache.Find(stored, ItemFacts.Read(desktop).Stamp));
    }

    [Fact]
    public void Folder_parser_resolves_the_same_items_as_full_paths()
    {
        string file = Write("folder/a \u00e9\u6587.txt"), sub = Dir("folder", "sub");
        using var parser = FolderParser.Open(Path.Combine(_root, "folder"))!;
        foreach (var path in new[] { file, sub })
        {
            var item = parser.Parse(Path.GetFileName(path));
            Assert.NotNull(item);
            Assert.Equal(path, ShellOps.ParsingName(item), ignoreCase: true);
        }
        Assert.Null(parser.Parse("missing.txt"));
        Assert.Null(FolderParser.Open(Path.Combine(_root, "missing")));
    }

    // ---- fence colours -----------------------------------------------------------------------

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void Text_stays_readable_on_every_fence_colour(string mode)
    {
        Theme theme;
        string? before = Environment.GetEnvironmentVariable("OPENFENCES_THEME");
        try
        {
            Environment.SetEnvironmentVariable("OPENFENCES_THEME", mode);
            theme = Theme.Current();
        }
        finally { Environment.SetEnvironmentVariable("OPENFENCES_THEME", before); }

        Assert.Equal(8, Theme.FenceColors.Length);
        foreach (var color in Theme.FenceColors)
        {
            var t = theme.WithTint(color);
            Assert.NotEqual(theme.Tint, t.Tint);
            foreach (float wallpaper in new[] { 0f, 0.5f, 1f })
            {
                float Over(float tint) => wallpaper + (tint - wallpaper) * t.TintOpacity;
                double contrast = Contrast(t.Text, new Color4(Over(t.Tint.R), Over(t.Tint.G), Over(t.Tint.B), 1f));
                Assert.True(contrast >= 4.5, $"{color} on {wallpaper}: {contrast:0.0}");
            }
        }
        Assert.Same(theme, theme.WithTint(null));
        Assert.Same(theme, theme.WithTint("red"));
        Assert.Same(theme, theme.WithTint("#12345G"));
    }

    private static double Contrast(Color4 a, Color4 b)
    {
        static double Linear(float c) => c <= 0.04045f ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        static double Luminance(Color4 c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
