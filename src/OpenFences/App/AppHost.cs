using System.Diagnostics;
using OpenFences.Fences;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Shell;

namespace OpenFences.App;

/// <summary>
/// Hidden top-level window: message pump owner, tray icon, timers, and receiver of the system
/// broadcasts that matter (TaskbarCreated = Explorer restarted, wallpaper / theme / display changes).
/// A real (hidden) window rather than HWND_MESSAGE, because message-only windows don't get broadcasts.
/// </summary>
internal sealed unsafe class AppHost : Win32Window
{
    private const uint WM_TRAY = Native.WM_APP + 2, WM_SHELLCHANGE = Native.WM_APP + 3;
    private const uint SPI_SETDESKWALLPAPER = 0x0014, WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
    private const long ENDSESSION_CLOSEAPP = 0x1;
    private readonly uint _taskbarCreated = Native.RegisterWindowMessageW("TaskbarCreated");
    private Win32SyncContext _sync = null!;
    private FenceManager _mgr = null!;
    private nint _trayIcon;

    public static int Run(string[] args)
    {
        Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        Native.OleInitialize(0);
        if (args.Contains("--diagnose")) return Diagnostics.Run();
        if (args.Length > 0 && args[0] == "--probe-drop") return Diagnostics.ProbeDrop(args.Skip(1));
        if (args.Contains("--update-now")) return UpdateNow();
        if (args.Length > 1 && args[0] == "--probe-park") return Diagnostics.ProbePark(args[1..]);
        if (args.Contains("--probe-notify")) return Diagnostics.ProbeNotify();
        if (args.Length > 1 && args[0] == "--probe-flags") return Diagnostics.ProbeFlags(args[1]);
        if (args.Length > 1 && args[0] == "--probe-refresh") return Diagnostics.ProbeRefresh(args[1], args.Length > 2 ? int.Parse(args[2]) : 3);
        var host = new AppHost();
        try
        {
            host.Create(Native.WS_EX_TOOLWINDOW, Native.WS_POPUP, 0, 0, 0, 0, 0, "OpenFences");
            host._sync = new Win32SyncContext(host.Hwnd);
            SynchronizationContext.SetSynchronizationContext(host._sync);
            bool bench = args.Contains("--bench");
            host._mgr = new FenceManager(host.Hwnd, host._sync) { BenchMode = bench, Perf = bench ? new PerfRecorder() : null };
            host._mgr.Watcher = new ChangeWatcher(host.Hwnd, WM_SHELLCHANGE);
            host.AddTrayIcon();
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Log.Error("Unhandled exception", e.ExceptionObject as Exception);
                host._mgr?.EmergencyRestore();
            };
            _ = host.StartAsync(bench);

            MSG msg;
            while (Native.GetMessageW(&msg, 0, 0, 0) > 0)
            {
                if (InlineEditor.PreTranslate(&msg)) continue;
                Native.TranslateMessage(&msg);
                Native.DispatchMessageW(&msg);
            }
            return 0;
        }
        finally
        {
            host.RemoveTrayIcon();
            host._mgr?.Dispose();
            host.Dispose();
            Native.OleUninitialize();
        }
    }

    private async Task StartAsync(bool bench)
    {
        try
        {
            await _mgr.StartAsync();
            if (bench)
            {
                await PerfRecorder.RunAsync(_mgr, () => _mgr.Fences);
                Native.PostQuitMessage(0);
                return;
            }
            // First automatic update check shortly after startup, so it never competes with it.
            Native.SetTimer(Hwnd, TimerUpdateCheck, 20_000, 0);
        }
        catch (Exception ex) { Log.Error("Startup failed", ex); }
    }

    // ---- updates ------------------------------------------------------------------------

    private const nuint TimerUpdateCheck = 50;
    private ReleaseInfo? _available;
    private bool _updating;

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        try
        {
            var latest = await Updater.GetLatestAsync();
            _mgr.Document.LastUpdateCheck = DateTimeOffset.UtcNow;
            _mgr.ScheduleSave();
            if (latest is not null && Updater.IsNewer(latest.Version, Updater.Current))
            {
                _available = latest;
                if (interactive) PromptUpdate();
                else if (latest.Tag != _mgr.Document.SkippedVersion) ShowBalloon($"OpenFences {latest.Version.ToString(3)} is available", "Click here to update.");
            }
            else if (interactive)
            {
                Message($"You're up to date. OpenFences {Updater.Current.ToString(3)} is the latest version.", Native.MB_ICONINFORMATION);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Update check failed", ex);
            if (interactive) Message($"Couldn't check for updates:\n{ex.Message}", Native.MB_ICONWARNING);
        }
    }

    private void PromptUpdate()
    {
        if (_available is not { } rel || _updating) return;
        int r = Message(
            $"OpenFences {rel.Version.ToString(3)} is available (you have {Updater.Current.ToString(3)}).\n\n" +
            "Yes — download, verify and install now (OpenFences restarts; your fences stay)\n" +
            "No — skip this version\n" +
            "Cancel — remind me later",
            Native.MB_YESNOCANCEL | Native.MB_ICONINFORMATION);
        if (r == Native.IDYES) _ = InstallUpdateAsync(rel);
        else if (r == Native.IDNO) { _mgr.Document.SkippedVersion = rel.Tag; _mgr.ScheduleSave(); _available = null; }
    }

    private async Task InstallUpdateAsync(ReleaseInfo rel)
    {
        _updating = true;
        try
        {
            string staged = await Updater.DownloadAndVerifyAsync(rel);
            if (Updater.SwapAndRelaunch(staged))
            {
                Log.Info($"Installing {rel.Tag}; restarting.");
                Native.PostQuitMessage(0); // normal shutdown restores the desktop; the new exe waits for us
                return;
            }
            Message("OpenFences can't update itself in its current folder (no write access).\nThe download page will open instead.", Native.MB_ICONWARNING);
            Process.Start(new ProcessStartInfo { FileName = rel.PageUrl, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            Message($"The update failed and nothing was changed:\n{ex.Message}", Native.MB_ICONWARNING);
        }
        finally { _updating = false; }
    }

    private int Message(string text, uint flags)
    {
        Native.SetForegroundWindow(Hwnd);
        return Native.MessageBoxW(Hwnd, text, "OpenFences", flags | Native.MB_SETFOREGROUND);
    }

    private void ShowBalloon(string title, string text)
    {
        var nid = Nid();
        nid.uFlags = Native.NIF_INFO;
        nid.dwInfoFlags = Native.NIIF_INFO | Native.NIIF_RESPECT_QUIET_TIME;
        title.AsSpan(0, Math.Min(title.Length, 63)).CopyTo(new Span<char>(nid.szInfoTitle, 64));
        text.AsSpan(0, Math.Min(text.Length, 255)).CopyTo(new Span<char>(nid.szInfo, 256));
        Native.Shell_NotifyIconW(Native.NIM_MODIFY, &nid);
    }

    /// <summary>`--update-now`: non-interactive check + verified install (used by tests and scripts).</summary>
    public static int UpdateNow()
    {
        try
        {
            var latest = Updater.GetLatestAsync().GetAwaiter().GetResult();
            if (latest is null || !Updater.IsNewer(latest.Version, Updater.Current)) { Log.Info($"--update-now: up to date ({Updater.Current})."); return 0; }
            string staged = Updater.DownloadAndVerifyAsync(latest).GetAwaiter().GetResult();
            bool ok = Updater.SwapAndRelaunch(staged);
            Log.Info($"--update-now: {latest.Tag} {(ok ? "installed" : "could not be installed")}.");
            return ok ? 0 : 2;
        }
        catch (Exception ex) { Log.Error("--update-now failed", ex); return 1; }
    }

    protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
    {
        handled = true;
        switch (msg)
        {
            case Win32SyncContext.WM_DISPATCH:
                _sync.Drain();
                return 0;
            case Native.WM_TIMER when (nuint)w == TimerUpdateCheck:
                Native.KillTimer(Hwnd, TimerUpdateCheck);
                var last = _mgr.Document.LastUpdateCheck;
                if (_mgr.Document.CheckForUpdates && (last is null || DateTimeOffset.UtcNow - last > TimeSpan.FromHours(24)))
                    _ = CheckForUpdatesAsync(interactive: false);
                Native.SetTimer(Hwnd, TimerUpdateCheck, 6 * 60 * 60 * 1000, 0); // re-evaluate every 6 h (long-running sessions)
                return 0;
            case Native.WM_TIMER:
                _mgr.OnTimer((nuint)w);
                return 0;
            case WM_SHELLCHANGE:
                _mgr.OnShellChange(ChangeWatcher.Decode(w, l));
                return 0;
            case WM_TRAY:
            {
                uint ev = (uint)Native.LoWord(l);
                if (ev == Native.NIN_BALLOONUSERCLICK) PromptUpdate();
                else if (ev is Native.WM_RBUTTONUP or Native.WM_CONTEXTMENU or Native.NIN_SELECT or Native.NIN_KEYSELECT or Native.WM_LBUTTONUP)
                    ShowTrayMenu();
                return 0;
            }
            case Native.WM_SETTINGCHANGE:
                if ((uint)w == SPI_SETDESKWALLPAPER) _ = _mgr.UpdateWallpaperAsync();
                else _mgr.OnThemeChanged();
                return 0;
            case Native.WM_DWMCOLORIZATIONCOLORCHANGED:
            case Native.WM_THEMECHANGED:
                _mgr.OnThemeChanged();
                return 0;
            case Native.WM_DISPLAYCHANGE:
                _mgr.OnDisplayChange();
                return 0;
            case Native.WM_CLOSE:
                Native.PostQuitMessage(0);
                return 0;
            case WM_QUERYENDSESSION:
                // Logoff / shutdown: the process is killed right after WM_ENDSESSION, so restore the
                // desktop *now*, while Explorer is still alive to save a clean icon layout. When we
                // start with Windows, fenced files stay in storage: no flash at the next sign-in.
                // Not when an installer/uninstaller closes us through Restart Manager (ENDSESSION_CLOSEAPP):
                // then we may never run again.
                _mgr.Shutdown(keepStored: ((long)l & ENDSESSION_CLOSEAPP) == 0 && AutoStart.WillRunAtSignIn, sessionEnding: true);
                return 1;
            case WM_ENDSESSION:
                // Session end cancelled after we already restored: put everything back and exit
                // cleanly; the user can restart us.
                if (w == 0) { _mgr.ReleaseStorage(); Native.PostQuitMessage(0); }
                else _mgr.FinishSessionEnd();
                return 0;
        }
        if (msg == _taskbarCreated)
        {
            AddTrayIcon();
            _mgr.Reattach();
            return 0;
        }
        handled = false;
        return 0;
    }

    // ---- tray ---------------------------------------------------------------------------

    private void AddTrayIcon()
    {
        if (_trayIcon == 0) _trayIcon = TrayIconArt.Create();
        var nid = Nid();
        nid.uFlags = Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP | Native.NIF_SHOWTIP;
        nid.uCallbackMessage = WM_TRAY;
        nid.hIcon = _trayIcon;
        "OpenFences".AsSpan().CopyTo(new Span<char>(nid.szTip, 128));
        Native.Shell_NotifyIconW(Native.NIM_ADD, &nid);
        nid.uVersion = Native.NOTIFYICON_VERSION_4;
        Native.Shell_NotifyIconW(Native.NIM_SETVERSION, &nid);
    }

    private void RemoveTrayIcon()
    {
        var nid = Nid();
        Native.Shell_NotifyIconW(Native.NIM_DELETE, &nid);
        if (_trayIcon != 0) { Native.DestroyIcon(_trayIcon); _trayIcon = 0; }
    }

    private NOTIFYICONDATAW Nid() => new() { cbSize = (uint)sizeof(NOTIFYICONDATAW), hWnd = Hwnd, uID = 1 };

    private void ShowTrayMenu()
    {
        nint m = Native.CreatePopupMenu();
        if (_available is { } upd)
        {
            Native.AppendMenuW(m, 0, 20, $"Update to {upd.Version.ToString(3)} available…");
            Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
        }
        Native.AppendMenuW(m, 0, 1, "New fence");
        Native.AppendMenuW(m, _mgr.FencesVisible ? Native.MF_CHECKED : 0, 2, "Show fences");
        Native.AppendMenuW(m, _mgr.Document.HoverPeek ? Native.MF_CHECKED : 0, 3, "Peek rolled-up fences on hover");
        Native.AppendMenuW(m, 0, 4, "Refresh desktop icons");
        Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
        Native.AppendMenuW(m, AutoStart.IsEnabled ? Native.MF_CHECKED : 0, 6, "Start with Windows");
        Native.AppendMenuW(m, 0, 5, "Open settings folder");
        Native.AppendMenuW(m, _updating ? Native.MF_GRAYED : 0, 21, _updating ? "Updating…" : "Check for updates");
        Native.AppendMenuW(m, _mgr.Document.CheckForUpdates ? Native.MF_CHECKED : 0, 22, "Check for updates automatically");
        Native.AppendMenuW(m, 0, 7, $"About OpenFences {Updater.Current.ToString(3)}");
        Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
        Native.AppendMenuW(m, 0, 9, "Exit (icons stay where the fences were)");

        Native.GetCursorPos(out var pt);
        Native.SetForegroundWindow(Hwnd); // required so the menu closes when clicking elsewhere
        int cmd = Native.TrackPopupMenuEx(m, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON, pt.X, pt.Y, Hwnd, 0);
        Native.DestroyMenu(m);
        switch (cmd)
        {
            case 1: _mgr.CreateFence(); break;
            case 2: _mgr.SetFencesVisible(!_mgr.FencesVisible); break;
            case 3: _mgr.Document.HoverPeek = !_mgr.Document.HoverPeek; _mgr.ScheduleSave(); break;
            case 4: _mgr.RequestRefresh(); break;
            case 5:
                Directory.CreateDirectory(Path.GetDirectoryName(LayoutStore.DefaultPath)!);
                Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(LayoutStore.DefaultPath)!, UseShellExecute = true });
                break;
            case 6:
                try { AutoStart.Set(!AutoStart.IsEnabled); }
                catch (Exception ex) { Log.Error("Changing autostart failed", ex); }
                break;
            case 7:
                Process.Start(new ProcessStartInfo { FileName = "https://github.com/amemiya02/OpenFences", UseShellExecute = true });
                break;
            case 20: PromptUpdate(); break;
            case 21: _ = CheckForUpdatesAsync(interactive: true); break;
            case 22: _mgr.Document.CheckForUpdates = !_mgr.Document.CheckForUpdates; _mgr.ScheduleSave(); break;
            case 9: Native.PostQuitMessage(0); break;
        }
    }
}

internal static class TrayIconArt
{
    /// <summary>The compiler embeds &lt;ApplicationIcon&gt; as icon group 32512; load it at the tray's DPI-correct size.</summary>
    public static nint Create()
    {
        int size = Native.GetSystemMetrics(49 /*SM_CXSMICON*/);
        // LoadImage picks the best-matching frame of the multi-size .ico for the tray's DPI.
        return Native.LoadImageW(Native.GetModuleHandleW(null), 32512, 1 /*IMAGE_ICON*/, size, size, 0);
    }
}

/// <summary>"Start with Windows" via the per-user Run key (no admin rights, no scheduled task).</summary>
internal static class AutoStart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "OpenFences";

    private static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool IsEnabled
    {
        get
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key);
            return k?.GetValue(Name) is string v && v.Equals(Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Registered in the Run key, this very executable, and not disabled in Task Manager / Settings
    /// (StartupApproved: an odd first byte means disabled).
    /// </summary>
    public static bool WillRunAtSignIn
    {
        get
        {
            if (!IsEnabled || !File.Exists(Environment.ProcessPath)) return false;
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
            return k?.GetValue(Name) is not byte[] { Length: > 0 } state || (state[0] & 1) == 0;
        }
    }

    /// <summary>Moves stored items back to the desktop at the next sign-in (once), without starting the UI.</summary>
    public static void ScheduleStorageRestore()
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce");
        k.SetValue("OpenFences restore", $"{Command} --restore-storage");
        Log.Info("Some fenced items were still in use; scheduled moving them back to the desktop at the next sign-in.");
    }

    public static void Set(bool enabled)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
        if (enabled) k.SetValue(Name, Command);
        else k.DeleteValue(Name, throwOnMissingValue: false);
    }
}
