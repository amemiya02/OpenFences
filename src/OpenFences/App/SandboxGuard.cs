using System.Security.Cryptography;
using System.Text;
using OpenFences.Desktop;
using OpenFences.Shell;

namespace OpenFences.App;

/// <summary>Start-up checks for <see cref="AppPaths.Sandbox"/>: a sandbox must never be pointed at real user files.</summary>
internal static class SandboxGuard
{
    public const int RefusedExitCode = 3;

    /// <summary>One instance per user; a sandbox gets its own name so it can run beside the real one.</summary>
    public static string MutexName =>
        @"Local\OpenFences.SingleInstance" + (AppPaths.Sandbox ? "." + Suffix(AppPaths.DataDir) : "");

    internal static string Suffix(string dataDir) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir)).ToUpperInvariant())))[..16];

    /// <summary>Checks the sandbox folders of this process and creates the desktop folder if it is missing.</summary>
    public static bool Prepare()
    {
        try
        {
            if (RealFolders() is not { } real) return false;
            var mine = new List<string> { AppPaths.DataDir, AppPaths.SandboxDesktop! };
            if (Environment.GetEnvironmentVariable("OPENFENCES_STORAGE_DIR") is { Length: > 0 } storage) mine.Add(storage);
            if (Conflict(mine, real) is not null) return false;
            Directory.CreateDirectory(AppPaths.DataDir);
            Directory.CreateDirectory(AppPaths.SandboxDesktop!);
            return Conflict(mine, real) is null; // again, now that they exist and links can be resolved
        }
        catch (Exception) { return false; } // can't tell: refuse
    }

    /// <summary>The first sandbox folder that is, contains or lies inside a real one; null = all clear.</summary>
    internal static string? Conflict(IEnumerable<string> sandboxFolders, IReadOnlyList<string> realFolders) =>
        sandboxFolders.FirstOrDefault(s => realFolders.Any(r => RealPath.IsSameOrInside(s, r) || RealPath.IsSameOrInside(r, s)));

    /// <summary>Folders with the user's real files; null when the Desktop can't be determined.</summary>
    internal static List<string>? RealFolders()
    {
        if (ShellOps.RealDesktopDirectory() is not { Length: > 0 } desktop) return null;
        var list = new List<string>
        {
            desktop,
            DesktopStorage.DefaultDir,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenFences"),
        };
        if (ShellOps.RealPublicDesktopDirectory() is { Length: > 0 } common) list.Add(common);
        return list;
    }
}
