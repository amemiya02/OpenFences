using OpenFences.App;

namespace OpenFences;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (AppPaths.Sandbox)
        {
            // The probes and the updater work on the real desktop and the real installation.
            if (args is not ([] or ["--bench"] or ["--restore-storage"]) || !SandboxGuard.Prepare()) return SandboxGuard.RefusedExitCode;
        }
        // --diagnose is read-only, so it may run next to a live instance.
        // These modes never park icons, change Explorer settings or save the layout, so they may run
        // next to a live instance.
        if (args.Contains("--diagnose") || args.Contains("--bench") || args.Contains("--update-now")
            || (args.Length > 0 && args[0] is "--probe-drop" or "--probe-park" or "--probe-notify" or "--probe-flags" or "--probe-refresh"))
            return AppHost.Run(args);
        if (args.Contains("--restore-storage"))
        {
            // Safety net (RunOnce after a sign-out that left files in storage): give a starting
            // OpenFences time to take over; it owns the storage folder while it runs.
            int i = Array.IndexOf(args, "--grace");
            if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int grace) && grace > 0) Thread.Sleep(grace * 1000);
            using var running = new Mutex(true, SandboxGuard.MutexName, out bool free);
            return free ? Fences.FenceManager.RestoreStorageOffline() : 0;
        }
        if (!AppPaths.Sandbox) Updater.CompleteUpdate(args); // no-op unless started by the updater
        using var single = new Mutex(true, SandboxGuard.MutexName, out bool first);
        if (!first) return 0;
        StartupPrefetch.Begin(withItems: true);
        return AppHost.Run(args);
    }
}
