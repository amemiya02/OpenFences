using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Model;

namespace OpenFences.Tests;

/// <summary>Needs Explorer's desktop, which fence windows live on.</summary>
public sealed class DesktopFactAttribute : FactAttribute
{
    public DesktopFactAttribute()
    {
        if (!DesktopWindows.Find().IsValid) Skip = "There is no desktop in this session.";
    }
}

/// <summary>The real program, with folders of its own instead of the user's (see README, "Development").</summary>
public abstract class SandboxApp : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("OpenFencesSandbox-").FullName;
    protected readonly string _desktop, _data;
    protected Process? _app;

    protected SandboxApp()
    {
        _desktop = Directory.CreateDirectory(Path.Combine(_root, "Desktop")).FullName;
        _data = Directory.CreateDirectory(Path.Combine(_root, "Data")).FullName;
    }

    public void Dispose()
    {
        if (_app is { HasExited: false }) { _app.Kill(); _app.WaitForExit(); }
        Directory.Delete(_root, recursive: true);
    }

    protected string Storage => Path.Combine(_data, "Storage");
    protected string LayoutFile => Path.Combine(_data, "layout.json");
    protected string Log => Path.Combine(_data, "openfences.log");
    protected static string Files(string dir) => Directory.Exists(dir) ? string.Join(",", Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Order()) : "";

    protected LayoutDocument Layout
    {
        get => JsonSerializer.Deserialize(File.ReadAllText(LayoutFile), LayoutJson.Default.LayoutDocument)!;
        set => File.WriteAllText(LayoutFile, JsonSerializer.Serialize(value, LayoutJson.Default.LayoutDocument));
    }

    protected string Desk(string name) { string p = Path.Combine(_desktop, name); File.WriteAllText(p, name); return p; }

    protected static void Until(Func<bool> done, string what, int seconds = 30)
    {
        var waited = Stopwatch.StartNew();
        while (!done()) { Assert.True(waited.Elapsed.TotalSeconds < seconds, $"Waited {seconds} s for: {what}"); Thread.Sleep(50); }
    }

    protected int Lines(string text)
    {
        if (!File.Exists(Log)) return 0;
        using var log = new StreamReader(new FileStream(Log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return log.ReadToEnd().Split(text).Length - 1;
    }

    protected Process Run(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "OpenFences.exe"), args);
        start.Environment["OPENFENCES_DATA_DIR"] = _data;
        start.Environment["OPENFENCES_DESKTOP_DIR"] = _desktop;
        return Process.Start(start)!;
    }

    protected void Start()
    {
        int before = Lines("Startup:");
        _app = Run();
        Until(() => _app.HasExited || Lines("Startup:") > before, "start-up");
        Assert.False(_app.HasExited);
    }

    protected void Exit()
    {
        PostMessageW(Windows().Single(w => Title(w) == "OpenFences"), 0x0010 /*WM_CLOSE*/, 0, 0);
        Assert.True(_app!.WaitForExit(20_000));
        Assert.Equal(0, _app.ExitCode);
        Assert.Equal(0, Lines("[ERROR]"));
    }

    // ---- windows of the program --------------------------------------------------------------------

    protected List<nint> Windows()
    {
        var found = new List<nint>();
        bool Add(nint hwnd, nint _)
        {
            GetWindowThreadProcessId(hwnd, out int owner);
            if (owner == _app!.Id) found.Add(hwnd);
            return true;
        }
        EnumWindows((hwnd, _) => { Add(hwnd, 0); return true; }, 0);
        if (DesktopWindows.Find().DefView is not 0 and var view) EnumChildWindows(view, Add, 0);
        return found;
    }

    protected static string Class(nint hwnd)
    {
        var text = new char[64];
        return new string(text, 0, GetClassNameW(hwnd, text, text.Length));
    }

    protected static string Title(nint hwnd)
    {
        var text = new char[64];
        return new string(text, 0, GetWindowTextW(hwnd, text, text.Length));
    }

    /// <summary>What is in a text box.</summary>
    protected static string Text(nint box)
    {
        var text = new char[260];
        return new string(text, 0, (int)SendMessageW(box, 0x000D /*WM_GETTEXT*/, text.Length, text));
    }

    protected static RectI Place(nint hwnd)
    {
        GetWindowRect(hwnd, out var r);
        return RectI.FromLTRB(r.L, r.T, r.R, r.B);
    }

    private struct Sides { public int L, T, R, B; }
    private delegate bool EnumProc(nint hwnd, nint l);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Sides r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint SendMessageW(nint hwnd, uint msg, nint w, [Out] char[] l);
    [DllImport("user32.dll")] protected static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] protected static extern nint SendMessageW(nint hwnd, uint msg, nint w, string l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc found, nint l);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumProc found, nint l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, [Out] char[] text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, [Out] char[] text, int max);
}

public sealed class SandboxTests : SandboxApp
{
    [DesktopFact]
    public void Files_are_in_their_fence_while_the_program_runs_and_on_the_desktop_otherwise()
    {
        string a = Desk("a.txt"), b = Desk("b.txt");
        Desk("other.txt");
        Layout = new LayoutDocument
        {
            CheckForUpdates = false,
            Fences = [new FenceModel { Title = "1", Items = [b, a], Bounds = new RectI(50, 50, 300, 200) }, new FenceModel { Title = "2", Bounds = new RectI(400, 50, 300, 200) }],
        };
        for (int run = 0; run < 2; run++)
        {
            Start();
            Assert.Equal(("a.txt,b.txt", "other.txt"), (Files(Storage), Files(_desktop)));
            Assert.Equal([Path.Combine(Storage, "b.txt"), Path.Combine(Storage, "a.txt")], Layout.Fences[0].Items);
            Exit();
            Assert.Equal(("", "a.txt,b.txt,other.txt"), (Files(Storage), Files(_desktop)));
            Assert.Equal([b, a], Layout.Fences[0].Items);
        }

        Start();
        _app!.Kill(); // e.g. a power cut
        _app.WaitForExit();
        Assert.Equal("a.txt,b.txt", Files(Storage));
        using var restore = Run("--restore-storage"); // what Windows runs at the next sign-in
        Assert.True(restore.WaitForExit(20_000));
        Assert.Equal(("", "a.txt,b.txt,other.txt"), (Files(Storage), Files(_desktop)));
        Assert.Equal([b, a], Layout.Fences[0].Items);
    }

    [DesktopFact]
    public void A_name_that_was_typed_counts_when_the_mouse_is_clicked_elsewhere_and_escape_forgets_it()
    {
        Desk("a.txt");
        Layout = new LayoutDocument
        {
            CheckForUpdates = false,
            Fences = [new FenceModel { Title = "old", Items = [Path.Combine(_desktop, "a.txt")], Bounds = new RectI(50, 50, 300, 200) }],
        };
        Start();
        nint fence = Windows().Single(w => Title(w) == "OpenFences fence");
        void Click(int x, int y) { PostMessageW(fence, 0x0201 /*WM_LBUTTONDOWN*/, 1, y << 16 | x); PostMessageW(fence, 0x0202 /*WM_LBUTTONUP*/, 0, y << 16 | x); }
        void Type(Func<string, string> name, Action<nint> finish)
        {
            PostMessageW(fence, 0x0100 /*WM_KEYDOWN*/, 0x71 /*F2*/, 0);
            nint box = 0;
            Until(() => (box = Windows().Find(w => Class(w) == "Edit")) != 0 && Text(box) != "", "the text box", 5);
            SendMessageW(box, 0x000C /*WM_SETTEXT*/, 0, name(Text(box)));
            finish(box);
            Until(() => Windows().TrueForAll(w => Class(w) != "Edit"), "the end of the text box", 5);
        }
        Type(_ => "forgotten", box => PostMessageW(box, 0x0100, 0x1B /*Esc*/, 0));
        Type(_ => "new", _ => Click(200, 150));
        Until(() => Layout.Fences[0].Title == "new", "the new title", 5);
        Click(50, 70); // the item
        Type(shown => shown.Replace("a", "b"), _ => Click(200, 150)); // "a", unless Explorer shows file extensions
        Until(() => Files(Storage) == "b.txt", "the new name", 5);
        Exit();
        Assert.Equal("b.txt", Files(_desktop));
    }

    [DesktopFact]
    public void A_rolled_up_fence_is_not_dragged_without_a_button_and_keys_leave_its_hidden_items_alone()
    {
        Desk("a.txt");
        Layout = new LayoutDocument
        {
            CheckForUpdates = false,
            Fences = [new FenceModel { Title = "fence", Items = [Path.Combine(_desktop, "a.txt")], Bounds = new RectI(50, 50, 300, 200) }],
        };
        Start();
        nint fence = Windows().Single(w => Title(w) == "OpenFences fence");
        const uint key = 0x0100, down = 0x0201, up = 0x0202, move = 0x0200, twice = 0x0203;
        const nint title = 20 << 16 | 60, item = 70 << 16 | 50, enter = 0x0D, f2 = 0x71, held = 1 << 30;
        string NameToEdit()
        {
            string text = "";
            for (int attempt = 0; attempt < 5 && text == ""; attempt++) // the box closes when someone at this PC clicks elsewhere
            {
                PostMessageW(fence, key, f2, 0);
                nint box = 0;
                SpinWait.SpinUntil(() => (box = Windows().Find(w => Class(w) == "Edit")) != 0 && (text = Text(box)) != "", 3_000);
                if (box != 0) PostMessageW(box, key, 0x1B /*Esc*/, 0);
                Until(() => Windows().TrueForAll(w => Class(w) != "Edit"), "the end of the text box", 5);
            }
            return text;
        }
        (int, int) Corner() => (Place(fence).X, Place(fence).Y); // the height may still be on its way
        PostMessageW(fence, down, 1, item);
        PostMessageW(fence, up, 0, item);
        Assert.Equal("a", Path.GetFileNameWithoutExtension(NameToEdit())); // Explorer hides extensions or not

        PostMessageW(fence, twice, 1, title); // rolls it up; the item is still selected
        Until(() => Layout.Fences[0].RolledUp, "rolling up", 5);
        Assert.Equal("fence", NameToEdit());

        var corner = Corner();
        PostMessageW(fence, down, 1, title); // a dialog has got the "up"
        PostMessageW(fence, move, 0, title + (30 << 16) + 90);
        PostMessageW(fence, move, 0, title + (40 << 16) + 120);
        NameToEdit(); // the moves have been handled by then
        Assert.Equal(corner, Corner());

        PostMessageW(fence, key, enter, held); // from the last window
        PostMessageW(fence, key, enter, 0);
        Until(() => !Layout.Fences[0].RolledUp, "opening it with the key", 5);
        Exit();
    }

    [DesktopFact]
    public void The_log_starts_anew_when_it_has_become_large()
    {
        File.WriteAllText(Log, new string('x', 1_100_000));
        Layout = new LayoutDocument { CheckForUpdates = false, Fences = [new FenceModel { Title = "1", Bounds = new RectI(50, 50, 300, 200) }] };
        Start();
        Exit();
        Assert.Equal(1_100_000, new FileInfo(Log + ".old").Length);
        Assert.InRange(new FileInfo(Log).Length, 1, 10_000);
    }

    [Fact]
    public void A_sandbox_that_points_at_the_real_desktop_is_refused()
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "OpenFences.exe"));
        start.Environment["OPENFENCES_DATA_DIR"] = _data;
        start.Environment["OPENFENCES_DESKTOP_DIR"] = Shell.ShellOps.RealDesktopDirectory();
        using var app = Process.Start(start)!;
        Assert.True(app.WaitForExit(20_000));
        Assert.Equal(App.SandboxGuard.RefusedExitCode, app.ExitCode);
        Assert.Empty(Directory.GetFileSystemEntries(_data));
    }
}

public sealed class SandboxCollectingTests : SandboxApp // apart, so that it runs at the same time
{
    [DesktopFact]
    public void New_files_that_match_a_rule_are_collected_and_a_fence_that_opens_is_in_front()
    {
        Desk("old.pdf");
        Layout = new LayoutDocument
        {
            CheckForUpdates = false,
            Fences =
            [
                new FenceModel { Title = "rolled", RolledUp = true, Bounds = new RectI(50, 50, 300, 300) },
                new FenceModel { Title = "docs", Collect = ItemKinds.Documents, Bounds = new RectI(50, 120, 300, 200) },
            ],
        };
        Start();
        var fences = Windows().Where(w => Title(w) == "OpenFences fence").ToList(); // from front to back
        Assert.Equal(2, fences.Count);
        nint rolled = fences[1];
        PostMessageW(rolled, 0x0203 /*WM_LBUTTONDBLCLK*/, 1, 20 << 16 | 60); // on its title
        Until(() => Windows().First(w => Title(w) == "OpenFences fence") == rolled, "the opened fence in front", 5);

        Until(() => Lines("are collected from now on") == 1, "the end of the quiet time after a start");
        Desk("new.pdf");
        Until(() => Files(Storage) == "new.pdf", "collecting", 15);
        Until(() => Layout.Fences[1].Items.SequenceEqual([Path.Combine(Storage, "new.pdf")]), "saving", 5);
        Assert.Equal("old.pdf", Files(_desktop)); // was there before
        Exit();
        Assert.Equal("new.pdf,old.pdf", Files(_desktop));
        Assert.False(Layout.Fences[0].RolledUp);
    }
}
