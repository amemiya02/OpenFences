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
        var host = new AppHost();
        try
        {
            host.Create(Native.WS_EX_TOOLWINDOW, Native.WS_POPUP, 0, 0, 0, 0, 0, "OpenFences");
            host._sync = new Win32SyncContext(host.Hwnd);
            SynchronizationContext.SetSynchronizationContext(host._sync);
            try { host._mgr = new FenceManager(host.Hwnd, host._sync); }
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
            _ = host.StartAsync();
            // Off the UI thread: runs schtasks. A sandbox must not touch the real task.
            if (!AppPaths.Sandbox) _ = Task.Run(AutoStart.MigrateAndCache);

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

    private async Task StartAsync()
    {
        try
        {
            await _mgr.StartAsync();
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
            OpenWithShell(rel.PageUrl);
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
                else
                {
                    _mgr.OnThemeMayHaveChanged();
                    _mgr.OnMonitorsMayHaveChanged(); // the taskbar moved
                }
                return 0;
            case Native.WM_DWMCOLORIZATIONCOLORCHANGED or Native.WM_THEMECHANGED:
                _mgr.OnThemeMayHaveChanged();
                return 0;
            case Native.WM_DISPLAYCHANGE or Native.WM_DPICHANGED:
                _mgr.OnMonitorsMayHaveChanged();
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
                    AutoStart.ScheduleStorageRestore("signed out while starting");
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
        Action? run;
        try
        {
            Native.GetCursorPos(out var at);
            Native.SetForegroundWindow(Hwnd); // required so the menu closes when clicking elsewhere
            run = TrayMenu().Choose(Hwnd, at);
        }
        finally { _trayMenuOpen = false; }
        if (!_restarting) run?.Invoke();
    }

    private PopupMenu TrayMenu()
    {
        var doc = _mgr.Document;
        bool ready = _mgr.WindowsBuilt; // or start-up is about to create a window for every fence
        var menu = new PopupMenu();
        if (_available is { } update)
            menu.Add(L.T("Update to {0} available…", update.Version.ToString(3)), PromptUpdate, enabled: !_updating && !_prompting).Line();
        menu.Add(L.T("New fence"), () => _mgr.CreateFence(), ready)
            .Add(L.T("New folder portal…"), () => _mgr.CreatePortal(), ready);
        if (_mgr.UndoLabel is { } undo) menu.Add(L.T("Undo: {0}", undo), _mgr.Undo, ready);
        return menu.Line()
            .Add(L.T("Show fences"), () => _mgr.SetFencesVisible(!_mgr.FencesVisible), ready, _mgr.FencesVisible)
            .Add(L.T("Refresh desktop icons"), _mgr.RefreshAllIcons, ready)
            .Line()
            .Add(L.T("Settings"), SettingsMenu(doc))
            .Add(L.T("About OpenFences {0}", Updater.Current.ToString(3)), () => OpenWithShell("https://github.com/amemiya02/OpenFences"))
            .Line()
            .Add(L.T("Exit (icons stay where the fences were)"), () => Native.PostQuitMessage(0));
    }

    private PopupMenu SettingsMenu(LayoutDocument doc)
    {
        // Language names stay in their own language, so a wrong choice can always be undone.
        var languages = new PopupMenu();
        foreach (var (name, language) in new[] { (L.T("Windows default"), null), ("English", "en"), ("简体中文", "zh-Hans") })
            languages.Add(name, () => SetLanguage(language), check: doc.Language == language);
        var menu = new PopupMenu();
        if (!AppPaths.Sandbox)
        {
            bool want = !AutoStart.IsEnabled;
            menu.Add(L.T("Start with Windows"), () => Task.Run(() => AutoStart.Set(want)), check: !want); // runs schtasks: never on the UI thread
        }
        return menu
            .Add(L.T("Peek rolled-up fences on hover"), () => { doc.HoverPeek = !doc.HoverPeek; _mgr.ScheduleSave(); }, check: doc.HoverPeek)
            .Add(L.T("Language"), languages)
            .Line()
            .Add(L.T("Check for updates automatically"), () => { doc.CheckForUpdates = !doc.CheckForUpdates; _mgr.ScheduleSave(); }, check: doc.CheckForUpdates)
            .Add(_updating ? L.T("Updating…") : _checking ? L.T("Checking…") : L.T("Check for updates"),
                () => _ = CheckForUpdatesAsync(interactive: true), enabled: !_updating && !_checking && !AppPaths.Sandbox)
            .Line()
            .Add(L.T("Open settings folder"), () => OpenWithShell(Path.GetDirectoryName(LayoutStore.DefaultPath)!));
    }

    private static void OpenWithShell(string target) => Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });

    private void SetLanguage(string? language)
    {
        _mgr.Document.Language = language;
        L.Init(language);
        _mgr.InvalidateAll();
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

