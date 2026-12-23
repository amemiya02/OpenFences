using OpenFences.App;

namespace OpenFences;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (AppPaths.Sandbox)
        {
            if (args is not ([] or ["--restore-storage"]) || !SandboxGuard.Prepare()) return SandboxGuard.RefusedExitCode;
        }
        if (args.Contains("--diagnose")) return AppHost.Run(args); // read-only, so it may run next to a live instance
        if (args.Contains("--restore-storage"))
        {
            // Safety net (RunOnce after a sign-out that left files in storage): give a starting
            // OpenFences time to take over; it owns the storage folder while it runs.
            int i = Array.IndexOf(args, "--grace");
            if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int grace) && grace > 0) Thread.Sleep(grace * 1000);
            using var running = new Mutex(true, SandboxGuard.MutexName, out bool free);
            return free ? Desktop.StorageRecovery.RestoreStorage() : 0;
        }
        if (!AppPaths.Sandbox) Updater.CompleteUpdate(args); // no-op unless started by the updater
        using var single = new Mutex(true, SandboxGuard.MutexName, out bool first);
        if (!first) return 0;
        StartupPrefetch.Begin();
        return AppHost.Run(args);
    }
}
