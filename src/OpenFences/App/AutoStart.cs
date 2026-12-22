using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace OpenFences.App;

/// <summary>
/// "Start with Windows" as a per-user Task Scheduler task with a sign-in trigger.
///
/// Why not the Run key: Explorer starts Run entries late and one after another. On a real machine
/// with 18 startup entries, OpenFences was launched 37 s after the desktop appeared, as number 11 in
/// the queue. A sign-in task starts in parallel as soon as the user signs in. Creating it needs no
/// admin rights (measured: a non-elevated process can register a task for its own account).
///
/// The Run key is still used as a fallback if the task can't be created, and a Run entry left by an
/// older version is migrated to the task on start.
///
/// The state is never trusted to keep files safe: whenever fenced files stay in storage at sign-out,
/// a RunOnce safety net moves them back if OpenFences isn't running 2 minutes after the next sign-in.
///
/// In <see cref="AppPaths.Sandbox"/> mode nothing here reads or writes the registry or the task.
/// </summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "OpenFences";
    public const int RestoreGraceSeconds = 120;

    // Account SID, not the user name: renaming the account must not lose the task.
    private static string TaskName => $"OpenFences ({System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName})";
    private static string Exe => Environment.ProcessPath ?? "";
    private static string Command => $"\"{Exe}\"";

    /// <summary>
    /// ASCII marker identifying the executable a task starts. schtasks prints its XML in the console
    /// code page, so non-ASCII paths (C:\Users\张三\…) can't be compared reliably; a hash can.
    /// </summary>
    internal static string Marker(string exe) =>
        "OpenFences-exe-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exe.ToUpperInvariant())))[..16];

    private sealed record State(bool Task, bool TaskEnabled, bool Run, bool RunApproved);

    private static readonly object s_lock = new();
    private static State? s_state;   // null = unknown
    private static int s_version;    // bumped by every change, so a stale background read never wins

    /// <summary>For the tray menu. Unknown yet: reads it now (rare: the start-up check is still running).</summary>
    public static bool IsEnabled
    {
        get
        {
            var s = s_state ?? Refresh();
            return s is not null && (s.Task || s.Run);
        }
    }

    /// <summary>
    /// OpenFences will start again at the next sign-in. Cached (refreshed at start-up, every few
    /// minutes and after every change) because it is needed while Windows is signing out. Unknown or
    /// failed reads count as "no", which only costs a brief flash at the next sign-in.
    /// </summary>
    public static bool WillRunAtSignIn
    {
        get
        {
            var s = s_state;
            return s is not null && File.Exists(Exe) && ((s.Task && s.TaskEnabled) || (s.Run && s.RunApproved));
        }
    }

    /// <summary>Re-reads the state (background thread; also every few minutes).</summary>
    public static void RefreshState() => Refresh();

    /// <summary>Reads the current state; never throws. Returns null if it couldn't be read.</summary>
    private static State? Refresh()
    {
        if (AppPaths.Sandbox) return null;
        int v = Volatile.Read(ref s_version);
        var s = TryRead();
        lock (s_lock) if (v == s_version && s is not null) s_state = s;
        return s;
    }

    /// <summary>Turns Start with Windows on/off. Runs schtasks: call it off the UI thread.</summary>
    public static void Set(bool enabled)
    {
        if (AppPaths.Sandbox) return;
        lock (s_lock)
        {
            s_version++;
            s_state = null;
        }
        try
        {
            if (enabled)
            {
                if (CreateTask()) DeleteRunValue();
                else
                {
                    Log.Info("Could not register the sign-in task; using the Run key instead.");
                    using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
                    k.SetValue(Name, Command);
                }
            }
            else
            {
                DeleteTask();
                DeleteRunValue();
            }
        }
        catch (Exception ex) { Log.Error("Changing Start with Windows failed", ex); }
        Refresh();
    }

    /// <summary>Start-up (background thread): move a Run entry from an older version to the sign-in task.</summary>
    public static void MigrateAndCache()
    {
        if (AppPaths.Sandbox) return;
        StartupPrefetch.WaitUntilShown(); // starting schtasks.exe would compete with the fences for the disk
        int v = Volatile.Read(ref s_version);
        var s = TryRead();
        if (s is not null && s.Run && s.RunApproved && v == Volatile.Read(ref s_version))
        {
            try
            {
                if (s.Task || CreateTask())
                {
                    DeleteRunValue(); // also when the task already existed: never start twice
                    if (!s.Task) Log.Info("Start with Windows now uses a sign-in task (starts right at sign-in instead of waiting in the startup queue).");
                }
            }
            catch (Exception ex) { Log.Error("Migrating Start with Windows failed", ex); }
        }
        Refresh();
    }

    /// <summary>
    /// Safety net for files left in storage while OpenFences isn't running: at the next sign-in,
    /// <c>--restore-storage</c> waits <see cref="RestoreGraceSeconds"/> and then moves them back to
    /// the desktop, unless OpenFences is running by then (it owns the storage folder).
    /// </summary>
    public static void ScheduleStorageRestore(string why)
    {
        if (AppPaths.Sandbox) return;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce");
            k.SetValue("OpenFences restore", $"{Command} --restore-storage --grace {RestoreGraceSeconds}");
            Log.Info($"Scheduled the storage safety net for the next sign-in ({why}).");
        }
        catch (Exception ex) { Log.Error("Scheduling the storage safety net failed", ex); }
    }

    // ---- state ------------------------------------------------------------------------------

    private static State? TryRead()
    {
        try
        {
            var (code, xml) = Schtasks($"/query /tn \"{TaskName}\" /xml");
            var (task, taskEnabled) = code == 0 ? ParseTask(xml, Exe) : (false, false);

            bool run, approved;
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
                run = k?.GetValue(Name) is string v && v.Equals(Command, StringComparison.OrdinalIgnoreCase);
            // Task Manager / Settings → Startup apps: an odd first byte means disabled.
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"))
                approved = k?.GetValue(Name) is not byte[] { Length: > 0 } st || (st[0] & 1) == 0;
            return new State(task, taskEnabled, run, approved);
        }
        catch (Exception ex)
        {
            Log.Error("Reading Start with Windows failed", ex);
            return null;
        }
    }

    /// <summary>Our task (sign-in trigger, starts this exe) and whether it is enabled. ASCII-only matching.</summary>
    internal static (bool Ours, bool Enabled) ParseTask(string xml, string exe)
    {
        bool ours = xml.Contains("<LogonTrigger>", StringComparison.Ordinal) && xml.Contains(Marker(exe), StringComparison.Ordinal);
        // Disabled in Task Scheduler: <Enabled>false</Enabled> on the task or on its trigger.
        return (ours, ours && !xml.Contains("<Enabled>false</Enabled>", StringComparison.OrdinalIgnoreCase));
    }

    // ---- task -------------------------------------------------------------------------------

    internal static string TaskXml(string user, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Starts OpenFences when you sign in. {Marker(exe)}</Description></RegistrationInfo>
          <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{SecurityElement.Escape(user)}</UserId></LogonTrigger></Triggers>
          <Principals><Principal id="Author"><UserId>{SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>4</Priority>
          </Settings>
          <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command></Exec></Actions>
        </Task>
        """;

    private static bool CreateTask()
    {
        string xmlPath = Path.Combine(Path.GetTempPath(), $"OpenFences-task-{Environment.ProcessId}.xml");
        try
        {
            File.WriteAllText(xmlPath, TaskXml(System.Security.Principal.WindowsIdentity.GetCurrent().Name, Exe), Encoding.Unicode);
            var (code, output) = Schtasks($"/create /tn \"{TaskName}\" /xml \"{xmlPath}\" /f");
            if (code != 0) Log.Error($"Registering the sign-in task failed ({code}): {output.Trim()}");
            return code == 0;
        }
        catch (Exception ex) { Log.Error("Registering the sign-in task failed", ex); return false; }
        finally { try { File.Delete(xmlPath); } catch (Exception) { /* temp file; harmless */ } }
    }

    private static void DeleteTask() => Schtasks($"/delete /tn \"{TaskName}\" /f");

    private static void DeleteRunValue()
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        k?.DeleteValue(Name, throwOnMissingValue: false);
    }

    private static (int Code, string Output) Schtasks(string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10_000))
        {
            try { p.Kill(); } catch (Exception) { /* already gone */ }
            return (-1, "timed out");
        }
        return (p.ExitCode, stdout.Result + stderr.Result);
    }
}
