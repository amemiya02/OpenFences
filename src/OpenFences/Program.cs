using OpenFences.App;

namespace OpenFences;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // --diagnose is read-only, so it may run next to a live instance.
        if (args.Contains("--diagnose")) return AppHost.Run(args);
        using var single = new Mutex(true, @"Local\OpenFences.SingleInstance", out bool first);
        if (!first) return 0;
        return AppHost.Run(args);
    }
}
