using OpenFences.App;

namespace OpenFences;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // --diagnose is read-only, so it may run next to a live instance.
        // These modes never park icons, change Explorer settings or save the layout, so they may run
        // next to a live instance.
        if (args.Contains("--diagnose") || args.Contains("--bench") || args.Contains("--update-now")
            || (args.Length > 0 && args[0] is "--probe-drop" or "--probe-park" or "--probe-notify" or "--probe-flags" or "--probe-refresh"))
            return AppHost.Run(args);
        Updater.CompleteUpdate(args); // no-op unless started by the updater
        using var single = new Mutex(true, @"Local\OpenFences.SingleInstance", out bool first);
        if (!first) return 0; // a running instance owns the storage folder
        if (args.Contains("--restore-storage")) return Fences.FenceManager.RestoreStorageOffline();
        return AppHost.Run(args);
    }
}
