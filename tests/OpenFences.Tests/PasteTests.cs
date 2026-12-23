using System.Runtime.InteropServices;
using OpenFences.Shell;

namespace OpenFences.Tests;

/// <summary>Real files, pasted by the shell. The clipboard itself is the user's, and is left alone.</summary>
public sealed class PasteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("OpenFencesPaste-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>The shell asks with a menu ("Copy here", "Move here" …) if it takes the paste for a drag with the right button.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public void Files_are_copied_or_moved_without_a_question(bool move)
    {
        string from = Directory.CreateDirectory(Path.Combine(_root, "from")).FullName, to = Directory.CreateDirectory(Path.Combine(_root, "to")).FullName;
        string file = Path.Combine(from, "a.txt");
        File.WriteAllText(file, "a");
        bool taken = false, asked = false;
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                nint data = ShellOps.GetDataObject([Pidl.FromPath(file)!], 0);
                TimerProc close = (_, _, _, _) => asked |= EndMenu(); // or the test would wait for the user
                nuint timer = SetTimer(0, 0, 100, close);
                using var target = new DesktopDropForwarder { TargetDir = to };
                taken = target.Paste(data, move);
                KillTimer(0, timer);
                GC.KeepAlive(close);
                Marshal.Release(data);
            }
            catch (Exception ex) { failed = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(20_000));
        Assert.Null(failed);
        Assert.True(taken);
        Assert.False(asked);
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(to, "a.txt")) && File.Exists(file) != move, 5_000));
    }

    private delegate void TimerProc(nint hwnd, uint msg, nuint id, uint time);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint hwnd, nuint id, uint ms, TimerProc run);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll")] private static extern bool EndMenu();
}
