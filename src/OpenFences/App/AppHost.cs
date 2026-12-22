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
    private bool _bench;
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
            host._bench = bench;
            try { host._mgr = new FenceManager(host.Hwnd, host._sync) { BenchMode = bench, Perf = bench ? new PerfRecorder() : null }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Starting without the layout would empty every fence, so nothing has been touched.
                Log.Error("The layout can't be read", ex);
                L.Init(null);
                host.Message(L.T("OpenFences can't start, because its settings file can't be read right now:\n\n{0}\n\nYour fences and files are unchanged. Please close programs that may be using the file, then start OpenFences again.",
                    LayoutStore.DefaultPath), Native.MB_ICONWARNING);
                return 1;
            }
            L.Init(host._mgr.Document.Language); // before any window, menu or message box
            host._mgr.Watcher = new ChangeWatcher(host.Hwnd, WM_SHELLCHANGE);
            host.AddTrayIcon();
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Log.Error("Unhandled exception", e.ExceptionObject as Exception);
                host._mgr?.EmergencyRestore();
            };
            _ = host.StartAsync(bench);
            // Off the UI thread: runs schtasks. A sandbox must not touch the real task.
            if (!bench && !AppPaths.Sandbox) _ = Task.Run(AutoStart.MigrateAndCache);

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
            if (AppPaths.Sandbox) return; // no update check, no autostart state
            // First automatic update check shortly after startup, so it never competes with it.
            Native.SetTimer(Hwnd, TimerUpdateCheck, 20_000, 0);
            // Keep the cached Start-with-Windows state current (it decides what happens at sign-out).
            Native.SetTimer(Hwnd, TimerAutoStart, 5 * 60 * 1000, 0);
        }
        catch (Exception ex) { Log.Error("Startup failed", ex); }
    }

    // ---- updates ------------------------------------------------------------------------

    private const nuint TimerUpdateCheck = 50, TimerAutoStart = 51;
    private ReleaseInfo? _available;
    private bool _checking, _prompting, _updating, _restarting, _trayMenuOpen;

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_checking || _updating || _restarting) return;
        _checking = true;
        try
        {
            var latest = await Updater.GetLatestAsync();
            if (_restarting) return;
            _mgr.Document.LastUpdateCheck = DateTimeOffset.UtcNow;
            _mgr.ScheduleSave();
            if (latest is not null && Updater.IsNewer(latest.Version, Updater.Current))
            {
                _available = latest;
                if (interactive) PromptUpdate();
                else if (latest.Tag != _mgr.Document.SkippedVersion) ShowBalloon(L.T("OpenFences {0} is available", latest.Version.ToString(3)), L.T("Click here to update."));
            }
            else if (interactive)
            {
                Message(L.T("You're up to date. OpenFences {0} is the latest version.", Updater.Current.ToString(3)), Native.MB_ICONINFORMATION);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Update check failed", ex);
            if (interactive && !_restarting) Message(L.T("Couldn't check for updates:\n{0}", ex.Message), Native.MB_ICONWARNING);
        }
        finally { _checking = false; }
    }

    private void PromptUpdate()
    {
        if (_available is not { } rel || _updating || _prompting || _restarting) return;
        _prompting = true;
        int r;
        try
        {
            r = Message(
                L.T("OpenFences {0} is available (you have {1}).\n\nYes — download, verify and install now (OpenFences restarts; your fences stay)\nNo — skip this version\nCancel — remind me later",
                    rel.Version.ToString(3), Updater.Current.ToString(3)),
                Native.MB_YESNOCANCEL | Native.MB_ICONINFORMATION);
        }
        finally { _prompting = false; }
        if (_restarting || _updating) return;
        if (r == Native.IDYES) _ = InstallUpdateAsync(rel);
        else if (r == Native.IDNO) { _mgr.Document.SkippedVersion = rel.Tag; _mgr.ScheduleSave(); _available = null; }
    }

    private async Task InstallUpdateAsync(ReleaseInfo rel)
    {
        if (_updating || _restarting) return;
        _updating = true;
        try
        {
            string staged = await Updater.DownloadAndVerifyAsync(rel);
            if (_restarting) return;
            if (Updater.SwapAndRelaunch(staged))
            {
                _restarting = true;
                Log.Info($"Installing {rel.Tag}; restarting.");
                RemoveTrayIcon();
                Native.SendMessageW(Hwnd, Native.WM_CANCELMODE, 0, 0);
                Native.PostQuitMessage(0); // normal shutdown restores the desktop; the new exe waits for us
                Native.PostMessageW(Hwnd, Native.WM_CLOSE, 0, 0);
                return;
            }
            Message(L.T("OpenFences can't update itself in its current folder (no write access).\nThe download page will open instead."), Native.MB_ICONWARNING);
            Process.Start(new ProcessStartInfo { FileName = rel.PageUrl, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            if (!_restarting) Message(L.T("The update failed and nothing was changed:\n{0}", ex.Message), Native.MB_ICONWARNING);
        }
        finally
        {
            if (!_restarting) _updating = false;
        }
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
            case not (WM_QUERYENDSESSION or Native.WM_CLOSE) when _mgr is null:
                // While Run waits for the layout, Windows lets in messages that are sent rather than posted.
                handled = false;
                return 0;
            case Native.WM_TIMER when (nuint)w == TimerUpdateCheck:
                Native.KillTimer(Hwnd, TimerUpdateCheck);
                var last = _mgr.Document.LastUpdateCheck;
                if (_mgr.Document.CheckForUpdates && (last is null || DateTimeOffset.UtcNow - last > TimeSpan.FromHours(24)))
                    _ = CheckForUpdatesAsync(interactive: false);
                Native.SetTimer(Hwnd, TimerUpdateCheck, 6 * 60 * 60 * 1000, 0); // re-evaluate every 6 h (long-running sessions)
                return 0;
            case Native.WM_TIMER when (nuint)w == TimerAutoStart:
                _ = Task.Run(AutoStart.RefreshState);
                return 0;
            case Native.WM_TIMER:
                _mgr.OnTimer((nuint)w);
                return 0;
            case WM_SHELLCHANGE:
                _mgr.OnShellChange(ChangeWatcher.Decode(w, l));
                return 0;
            case WM_TRAY:
            {
                if (_restarting) return 0;
                uint ev = (uint)Native.LoWord(l);
                // Under NOTIFYICON_VERSION_4, Windows sends WM_LBUTTONUP + NIN_SELECT and
                // WM_RBUTTONUP + WM_CONTEXTMENU for a single click: handle only the v4 events.
                if (ev == Native.NIN_BALLOONUSERCLICK) PromptUpdate();
                else if (ev is Native.WM_CONTEXTMENU or Native.NIN_SELECT or Native.NIN_KEYSELECT)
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
                if (_mgr is null)
                {
                    if (!_bench) AutoStart.ScheduleStorageRestore("signed out while starting");
                    return 1;
                }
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
        if (_trayMenuOpen || _restarting) return;
        _trayMenuOpen = true;
        nint m = Native.CreatePopupMenu();
        int cmd;
        try
        {
            if (_available is { } upd)
            {
                Native.AppendMenuW(m, _updating || _prompting ? Native.MF_GRAYED : 0, 20, L.T("Update to {0} available…", upd.Version.ToString(3)));
                Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
            }
            uint early = _mgr.WindowsBuilt ? 0 : Native.MF_GRAYED; // start-up is about to create a window for every fence
            Native.AppendMenuW(m, early, 1, L.T("New fence"));
            Native.AppendMenuW(m, early, 8, L.T("New folder portal…"));
            Native.AppendMenuW(m, early | (_mgr.FencesVisible ? Native.MF_CHECKED : 0), 2, L.T("Show fences"));
            Native.AppendMenuW(m, _mgr.Document.HoverPeek ? Native.MF_CHECKED : 0, 3, L.T("Peek rolled-up fences on hover"));
            Native.AppendMenuW(m, 0, 4, L.T("Refresh desktop icons"));
            Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
            if (!AppPaths.Sandbox)
                Native.AppendMenuW(m, AutoStart.IsEnabled ? Native.MF_CHECKED : 0, 6, L.T("Start with Windows"));
            // Language names stay in their own language, so a wrong choice can always be undone.
            nint languages = Native.CreatePopupMenu(); // owned (and destroyed) by m
            string? language = _mgr.Document.Language;
            Native.AppendMenuW(languages, language is null ? Native.MF_CHECKED : 0, 30, L.T("Windows default"));
            Native.AppendMenuW(languages, language == "en" ? Native.MF_CHECKED : 0, 31, "English");
            Native.AppendMenuW(languages, language == "zh-Hans" ? Native.MF_CHECKED : 0, 32, "简体中文");
            Native.AppendMenuW(m, Native.MF_POPUP, (nuint)languages, L.T("Language"));
            Native.AppendMenuW(m, 0, 5, L.T("Open settings folder"));
            Native.AppendMenuW(m, _updating || _checking || AppPaths.Sandbox ? Native.MF_GRAYED : 0, 21,
                _updating ? L.T("Updating…") : _checking ? L.T("Checking…") : L.T("Check for updates"));
            Native.AppendMenuW(m, _mgr.Document.CheckForUpdates ? Native.MF_CHECKED : 0, 22, L.T("Check for updates automatically"));
            Native.AppendMenuW(m, 0, 7, L.T("About OpenFences {0}", Updater.Current.ToString(3)));
            Native.AppendMenuW(m, Native.MF_SEPARATOR, 0, null);
            Native.AppendMenuW(m, 0, 9, L.T("Exit (icons stay where the fences were)"));

            Native.GetCursorPos(out var pt);
            Native.SetForegroundWindow(Hwnd); // required so the menu closes when clicking elsewhere
            cmd = Native.TrackPopupMenuEx(m, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON, pt.X, pt.Y, Hwnd, 0);
        }
        finally
        {
            Native.DestroyMenu(m);
            _trayMenuOpen = false;
        }
        if (_restarting) return;
        switch (cmd)
        {
            case 1: _mgr.CreateFence(); break;
            case 2: _mgr.SetFencesVisible(!_mgr.FencesVisible); break;
            case 3: _mgr.Document.HoverPeek = !_mgr.Document.HoverPeek; _mgr.ScheduleSave(); break;
            case 4: _mgr.RefreshAllIcons(); break;
            case 5:
                Directory.CreateDirectory(Path.GetDirectoryName(LayoutStore.DefaultPath)!);
                Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(LayoutStore.DefaultPath)!, UseShellExecute = true });
                break;
            case 6:
            {
                bool want = !AutoStart.IsEnabled;
                _ = Task.Run(() => AutoStart.Set(want)); // runs schtasks: never on the UI thread
                break;
            }
            case 7:
                Process.Start(new ProcessStartInfo { FileName = "https://github.com/amemiya02/OpenFences", UseShellExecute = true });
                break;
            case 8: _mgr.CreatePortalInteractive(); break;
            case 20: PromptUpdate(); break;
            case 21: _ = CheckForUpdatesAsync(interactive: true); break;
            case 22: _mgr.Document.CheckForUpdates = !_mgr.Document.CheckForUpdates; _mgr.ScheduleSave(); break;
            case 30: SetLanguage(null); break;
            case 31: SetLanguage("en"); break;
            case 32: SetLanguage("zh-Hans"); break;
            case 9: Native.PostQuitMessage(0); break;
        }
    }

    private void SetLanguage(string? language)
    {
        _mgr.Document.Language = language;
        L.Init(language);
        _mgr.OnLanguageChanged();
        _mgr.ScheduleSave();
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

