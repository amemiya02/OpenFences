using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenFences.App;

public sealed record ReleaseInfo(Version Version, string Tag, string PageUrl, string? ZipUrl, string? ShaUrl, string Notes);

/// <summary>
/// Update check against GitHub Releases, plus a verified in-place update:
/// download → SHA-256 check against the published .sha256 → swap the exe → restart.
/// Only a generic User-Agent is sent; no user or machine data.
/// </summary>
internal static class Updater
{
    public const string Repo = "amemiya02/OpenFences";
    public static readonly string ReleasesPage = $"https://github.com/{Repo}/releases/latest";

    /// <summary>Running version. OPENFENCES_VERSION_OVERRIDE lets tests pretend to be older.</summary>
    public static Version Current
    {
        get
        {
            var o = Environment.GetEnvironmentVariable("OPENFENCES_VERSION_OVERRIDE");
            if (o is not null && Version.TryParse(o, out var ov)) return ov;
            string info = typeof(Updater).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                is [System.Reflection.AssemblyInformationalVersionAttribute a, ..] ? a.InformationalVersion : "0.0.0";
            return ParseVersion(info) ?? new Version(0, 0, 0);
        }
    }

    /// <summary>"v1.2.3", "1.2.3-beta+abc" → 1.2.3. Returns null for anything else.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var core = text.Trim().TrimStart('v', 'V').Split('+', '-')[0];
        return Version.TryParse(core, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    public static bool IsNewer(Version latest, Version current) => latest > current;

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OpenFences", Current.ToString(3)));
        return http;
    }

    public static async Task<ReleaseInfo?> GetLatestAsync(CancellationToken ct = default)
    {
        if (AppPaths.Sandbox) return null; // a sandbox never updates itself (or the installation it was started from)
        using var http = CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // no releases yet
        resp.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return ParseRelease(doc.RootElement);
    }

    public static ReleaseInfo? ParseRelease(JsonElement root)
    {
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        var version = ParseVersion(tag);
        if (version is null) return null;
        string? zip = null, sha = null;
        if (root.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.GetProperty("name").GetString() ?? "";
                string url = a.GetProperty("browser_download_url").GetString() ?? "";
                if (name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase)) zip = url;
                else if (name.EndsWith("-win-x64.zip.sha256", StringComparison.OrdinalIgnoreCase)) sha = url;
            }
        return new ReleaseInfo(version, tag,
            root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPage : ReleasesPage,
            zip, sha, root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "");
    }

    /// <summary>Downloads and verifies the release; returns the path of the staged OpenFences.exe.</summary>
    public static async Task<string> DownloadAndVerifyAsync(ReleaseInfo release, CancellationToken ct = default)
    {
        if (release.ZipUrl is null || release.ShaUrl is null)
            throw new InvalidOperationException("The release has no x64 package with a checksum.");

        string dir = Path.Combine(Path.GetTempPath(), $"OpenFences-update-{release.Version}");
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);

        using var http = CreateClient();
        string expected = (await http.GetStringAsync(release.ShaUrl, ct)).Trim().Split(' ', '\t')[0].ToLowerInvariant();
        byte[] zip = await http.GetByteArrayAsync(release.ZipUrl, ct);
        string actual = Convert.ToHexStringLower(SHA256.HashData(zip));
        if (expected.Length != 64 || actual != expected)
            throw new InvalidDataException($"Checksum mismatch (expected {expected}, got {actual}). Update aborted.");

        string zipPath = Path.Combine(dir, "package.zip");
        await File.WriteAllBytesAsync(zipPath, zip, ct);
        ZipFile.ExtractToDirectory(zipPath, Path.Combine(dir, "x"));
        string exe = Path.Combine(dir, "x", "OpenFences.exe");
        if (!File.Exists(exe)) throw new InvalidDataException("The package does not contain OpenFences.exe.");
        return exe;
    }

    /// <summary>
    /// Replaces <paramref name="currentExe"/> with <paramref name="stagedExe"/> by renaming the
    /// running image aside first. If a leftover <c>.old</c> file is locked (e.g. antivirus or a
    /// previous process still exiting), picks <c>.old.2</c>, <c>.old.3</c>, … instead of failing.
    /// Rolls back cleanly if copying the new binary fails.
    /// </summary>
    public static bool SwapExecutable(string currentExe, string stagedExe, out string backupPath)
    {
        backupPath = "";
        string? movedTo = null;
        for (int i = 1; i <= 10; i++)
        {
            string candidate = i == 1 ? currentExe + ".old" : $"{currentExe}.old.{i}";
            if (File.Exists(candidate))
            {
                try { File.Delete(candidate); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }
            }
            try
            {
                File.Move(currentExe, candidate);
                movedTo = candidate;
                break;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Log.Error($"Install folder not writable (cannot rename {currentExe} to {candidate}); cannot self-update", ex);
                return false;
            }
        }
        if (movedTo is null)
        {
            Log.Error("Could not find an available backup name for self-update.");
            return false;
        }
        try
        {
            File.Copy(stagedExe, currentExe, overwrite: true);
            backupPath = movedTo;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Copying the new version failed; rolling back", ex);
            try { File.Move(movedTo, currentExe, overwrite: true); }
            catch (Exception rbEx) { Log.Error($"Rollback of {movedTo} -> {currentExe} failed", rbEx); }
            return false;
        }
    }

    /// <summary>
    /// Replaces the running exe (Windows allows renaming a running image) and starts the new one,
    /// which waits for this process to exit before it takes over. Returns false if the install
    /// folder isn't writable — the caller then falls back to opening the release page.
    /// </summary>
    public static bool SwapAndRelaunch(string stagedExe)
    {
        string current = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown process path.");
        if (!SwapExecutable(current, stagedExe, out string backup)) return false;
        try
        {
            Process.Start(new ProcessStartInfo(current, $"--after-update {Environment.ProcessId}") { UseShellExecute = false });
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Starting the updated executable failed; rolling back", ex);
            try
            {
                if (File.Exists(current)) File.Delete(current);
                File.Move(backup, current);
            }
            catch (Exception rbEx) { Log.Error($"Rollback after launch failure failed ({backup} -> {current})", rbEx); }
            return false;
        }
    }

    /// <summary>Best-effort removal of leftover <c>OpenFences.exe.old*</c> backup images.</summary>
    public static void CleanupBackups(string? exePath = null)
    {
        string? exe = exePath ?? Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        string? dir = Path.GetDirectoryName(exe);
        string name = Path.GetFileName(exe);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, name + ".old*"))
            {
                if (string.Equals(f, exe, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(f); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
    }

    /// <summary>
    /// Runs at startup: when started by the updater, waits for the old process to finish restoring
    /// the desktop and cleans up old backup images; on normal starts, cleans up any leftover backups.
    /// </summary>
    public static void CompleteUpdate(string[] args)
    {
        int i = Array.IndexOf(args, "--after-update");
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out int pid))
        {
            CleanupBackups();
            return;
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.WaitForExit(30_000))
                Log.Error($"Previous OpenFences process (PID {pid}) did not exit within 30 s during update.");
        }
        catch (ArgumentException) { /* already gone */ }

        string? exe = Environment.ProcessPath;
        if (exe is not null)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                CleanupBackups(exe);
                string? dir = Path.GetDirectoryName(exe);
                string name = Path.GetFileName(exe);
                bool anyLeft = false;
                try { anyLeft = !string.IsNullOrEmpty(dir) && Directory.EnumerateFiles(dir, name + ".old*").Any(); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                if (!anyLeft) break;
                Thread.Sleep(300);
            }
        }
        Log.Info($"Updated to {Current}.");
    }
}
