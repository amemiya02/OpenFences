using System.Text;
using OpenFences.Desktop;
using OpenFences.Fences;
using OpenFences.Rendering;

namespace OpenFences.App;

/// <summary>
/// `OpenFences --diagnose`: read-only health check of every integration point (desktop window
/// discovery, Explorer's IFolderView, wallpaper composition, monitors). Moves nothing.
/// Writes a report to %LOCALAPPDATA%\OpenFences\diagnose.txt.
/// </summary>
internal static class Diagnostics
{
    /// <summary>
    /// `--probe-drop path...`: for each file, builds the IDataObject Explorer would hand us and runs the
    /// fence's external-drop path up to DragEnter/DragOver (never Drop). Reports every HRESULT.
    /// </summary>
    public static unsafe int ProbeDrop(IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        bool commit = args.Contains("--commit"); // really drop, then show what the fence would adopt
        foreach (var path in args.Where(a => a != "--commit"))
        {
            sb.Append($"{path}\n");
            if (Interop.Native.SHParseDisplayName(path, 0, out nint abs, 0, out _) is int hrParse and < 0) { sb.Append($"  parse FAILED 0x{hrParse:X8}\n"); continue; }
            int hr = Interop.Native.SHBindToParent(abs, typeof(Interop.IShellFolder).GUID, out nint pFolder, out nint child);
            if (hr < 0) { sb.Append($"  bind FAILED 0x{hr:X8}\n"); continue; }
            var folder = Interop.ComHelper.Wrap<Interop.IShellFolder>(pFolder);
            uint attrs = 0x7; // SFGAO_CANCOPY | SFGAO_CANMOVE | SFGAO_CANLINK → the drag source's allowed effects
            folder.GetAttributesOf(1, &child, ref attrs);
            sb.Append($"  SFGAO allowed: copy={(attrs & 1) != 0} move={(attrs & 2) != 0} link={(attrs & 4) != 0}\n");
            nint data;
            hr = folder.GetUIObjectOf(0, 1, &child, new Guid("0000010E-0000-0000-C000-000000000046"), 0, out data);
            sb.Append($"  data object hr=0x{hr:X8}\n");
            if (hr < 0) continue;
            var names = Shell.ShellOps.NamesFromDataObject(data);
            sb.Append($"  names: {string.Join(" | ", names)}\n");
            using (var fwd = new Shell.DesktopDropForwarder(0))
            {
                uint eff = fwd.DragEnter(data, 0, new Interop.POINT(100, 100), Shell.DropEffect.Copy | Shell.DropEffect.Move | Shell.DropEffect.Link);
                sb.Append($"  forwarder: createView hr=0x{fwd.LastHr:X8} DragEnter effect={eff}\n");
                eff = fwd.DragOver(0, new Interop.POINT(101, 101), Shell.DropEffect.Copy | Shell.DropEffect.Move | Shell.DropEffect.Link);
                sb.Append($"  DragOver effect={eff}  expected desktop names: {string.Join(" | ", fwd.ExpectedDesktopNames(names))}\n");
                if (!commit) fwd.DragLeave();
                else
                {
                    using var bridge = new Desktop.DesktopBridge();
                    var before = bridge.SnapshotAsync().GetAwaiter().GetResult().Items.Select(i => i.ParsingName).ToList();
                    sb.Append($"  before-snapshot already lists the expected name: {before.Contains(fwd.ExpectedDesktopNames(names).FirstOrDefault() ?? "", StringComparer.OrdinalIgnoreCase)}\n");
                    var matcher = new Core.ArrivalMatcher(before, fwd.ExpectedDesktopNames(names), names.Count > 0 ? names.Count : null, Environment.TickCount64, timeoutMs: 15_000);
                    // Allow what Explorer allows when dragging from a folder (copy|move|link): on the
                    // same volume the shell performs an *optimized move*.
                    uint done = fwd.Drop(data, 0, new Interop.POINT(101, 101), Shell.DropEffect.Copy | Shell.DropEffect.Move | Shell.DropEffect.Link);
                    sb.Append($"  Drop effect={done}\n");
                    List<string> adopted = [];
                    string firstExpected = fwd.ExpectedDesktopNames(names).FirstOrDefault() ?? "";
                    var t0 = Environment.TickCount64;
                    while (adopted.Count == 0 && !matcher.IsDone(Environment.TickCount64))
                    {
                        Interop.Native.PumpFor(250);
                        var now = bridge.SnapshotAsync().GetAwaiter().GetResult().Items.Select(i => i.ParsingName).ToList();
                        adopted.AddRange(matcher.Match(now, _ => false, Environment.TickCount64));
                        sb.Append($"    t+{Environment.TickCount64 - t0,5} ms  onDisk={File.Exists(firstExpected)}  inView={now.Contains(firstExpected, StringComparer.OrdinalIgnoreCase)}  viewCount={now.Count}\n");
                    }
                    sb.Append($"  ADOPTED: {string.Join(" | ", adopted)}\n");
                }
            }
            System.Runtime.InteropServices.Marshal.Release(data);
            Interop.ComHelper.Dispose(folder);
            Interop.Native.CoTaskMemFree(abs);
        }
        string outPath = AppPaths.File("probe-drop.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, sb.ToString());
        return 0;
    }

    /// <summary>
    /// `--probe-park "&lt;desktop item parsing name&gt;" x,y [x,y ...]`: positions one desktop item at
    /// each point and reads the position back immediately and over the next seconds, to learn which
    /// positions Explorer accepts and whether it later moves the icon back.
    /// </summary>
    public static unsafe int ProbePark(string[] args)
    {
        var sb = new StringBuilder();
        string name = args[0];
        using var bridge = new Desktop.DesktopBridge();
        var snap = bridge.SnapshotAsync().GetAwaiter().GetResult();
        var h = Desktop.DesktopWindows.Find();
        Interop.Native.GetClientRect(h.ListView, out var rc);
        Interop.Native.GetWindowRect(h.ListView, out var wr);
        sb.AppendLine($"listview client={rc} window={wr} flags=0x{snap.FolderFlags:X} spacing={snap.Spacing} items={snap.Items.Count}");
        // FS-level notifications may be broken (see --probe-notify): announce the file explicitly.
        Interop.Native.SHChangeNotifyPath(0x2 /*SHCNE_CREATE*/, name);
        s_probeListView = h.ListView;
        Interop.Native.GetWindowThreadProcessId(h.ListView, out uint explorerPid);
        nint hook = Interop.Native.SetWinEventHook(0x0001 /*EVENT_MIN*/, 0x7FFFFFFF /*EVENT_MAX*/, 0,
            &ProbeWinEvent, explorerPid, 0, Interop.Native.WINEVENT_OUTOFCONTEXT);
        sb.AppendLine($"winevent hook installed: {hook != 0}");
        var item = snap.Items.FirstOrDefault(i => i.ParsingName.Equals(name, StringComparison.OrdinalIgnoreCase));
        var waitStart = Environment.TickCount64;
        while (item is null && Environment.TickCount64 - waitStart < 20_000)
        {
            Interop.Native.PumpFor(250);
            item = bridge.SnapshotAsync().GetAwaiter().GetResult().Items.FirstOrDefault(i => i.ParsingName.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        sb.AppendLine($"item appeared in Explorer's view after {Environment.TickCount64 - waitStart} ms");
        if (item is null) { sb.AppendLine($"item not found: {name}"); goto done; }
        sb.AppendLine($"start position {item.Position}");
        const uint mask = Desktop.DesktopBridge.FWF_AUTOARRANGE | Desktop.DesktopBridge.FWF_SNAPTOGRID;
        uint oldFlags = bridge.SetFolderFlagsAsync(mask, 0).GetAwaiter().GetResult();
        sb.AppendLine($"auto-arrange/snap switched off for the probe (were 0x{oldFlags & mask:X})");
        foreach (var spec in args.Skip(1))
        {
            if (spec == "refresh")
            {
                // What a desktop refresh (F5) does to a parked icon, and which events it raises.
                s_listViewEvents.Clear();
                Interop.Native.PostMessageW(h.DefView, Interop.Native.WM_COMMAND, 0x7103, 0);
                Interop.Native.PumpFor(2500);
                var after = bridge.SnapshotAsync().GetAwaiter().GetResult().Items.First(i => i.ParsingName.Equals(name, StringComparison.OrdinalIgnoreCase)).Position;
                sb.AppendLine($"after desktop refresh: position={after}  listview events: " +
                    string.Join(", ", s_listViewEvents.GroupBy(e => e).Select(g => $"0x{g.Key:X4}×{g.Count()}")));
                continue;
            }
            var parts = spec.Split(',');
            var target = new Interop.POINT(int.Parse(parts[0]), int.Parse(parts[1]));
            s_locationEvents = 0;
            var got = bridge.PositionAsync([(item.Pidl, target)]).GetAwaiter().GetResult()[0];
            Interop.Native.PumpFor(200);
            sb.Append($"target {target,-14} immediate={got} listviewLocationEvents={s_locationEvents}");
            foreach (int ms in new[] { 500, 2000, 5000 })
            {
                Interop.Native.PumpFor(ms == 500 ? 500 : ms == 2000 ? 1500 : 3000);
                var now = bridge.SnapshotAsync().GetAwaiter().GetResult().Items.First(i => i.ParsingName.Equals(name, StringComparison.OrdinalIgnoreCase)).Position;
                sb.Append($"  t+{ms}ms={now}");
            }
            sb.AppendLine();
        }
        bridge.PositionAsync([(item.Pidl, item.Position)]).GetAwaiter().GetResult();
        bridge.SetFolderFlagsAsync(mask, oldFlags & mask).GetAwaiter().GetResult();
        sb.AppendLine($"restored to {item.Position}, flags restored to 0x{oldFlags & mask:X}");
        sb.AppendLine($"winevents seen from Explorer in total: {s_allEvents}, location events on any window: {s_anyLocation}");
        Interop.Native.UnhookWinEvent(hook);
    done:
        File.WriteAllText(AppPaths.File("probe-park.txt"), sb.ToString());
        return 0;
    }

    /// <summary>
    /// `--probe-refresh &lt;layout.json&gt; [count]`: refreshes the desktop (like F5) several times while
    /// sampling the fenced icons' positions every 25 ms, and reports for each refresh how many
    /// fenced icons became visible and for how long. Run while OpenFences is active.
    /// </summary>
    public static int ProbeRefresh(string layoutPath, int count)
    {
        var sb = new StringBuilder();
        var doc = new Model.LayoutStore(layoutPath).Load();
        var names = doc.Fences.SelectMany(f => f.Items).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var bridge = new Desktop.DesktopBridge();
        var h = Desktop.DesktopWindows.Find();
        Interop.Native.GetClientRect(h.ListView, out var rc);
        var pidls = bridge.SnapshotAsync().GetAwaiter().GetResult().Items.Where(i => names.Contains(i.ParsingName)).Select(i => i.Pidl).ToList();
        sb.AppendLine($"watching {pidls.Count} fenced icons");
        int Visible() => bridge.AuditAsync(pidls).GetAwaiter().GetResult().Positions
            .Count(p => p is { } q && q.X < rc.Right && q.Y < rc.Bottom && q.X > -100 && q.Y > -100);
        sb.AppendLine($"before: {Visible()} visible");
        for (int r = 1; r <= count; r++)
        {
            Interop.Native.PostMessageW(h.DefView, Interop.Native.WM_COMMAND, 0x7103, 0);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int max = 0; long firstSeen = -1, lastSeen = -1;
            while (sw.ElapsedMilliseconds < 5000)
            {
                int v = Visible();
                if (v > 0) { if (firstSeen < 0) firstSeen = sw.ElapsedMilliseconds; lastSeen = sw.ElapsedMilliseconds; max = Math.Max(max, v); }
                else if (firstSeen >= 0 && sw.ElapsedMilliseconds - lastSeen > 1000) break;
                Interop.Native.PumpFor(25);
            }
            sb.AppendLine(max == 0
                ? $"refresh {r}: no fenced icon ever visible"
                : $"refresh {r}: up to {max} fenced icons visible, from +{firstSeen} ms to +{lastSeen} ms ({lastSeen - firstSeen + 25} ms on screen)");
            Interop.Native.PumpFor(1500);
        }
        sb.AppendLine($"after: {Visible()} visible");
        File.WriteAllText(AppPaths.File("probe-refresh.txt"), sb.ToString());
        return 0;
    }

    /// <summary>
    /// `--probe-flags snap|arrange|off`: switches Explorer's desktop align-to-grid / auto-arrange
    /// (exactly what View → Align icons to grid does), to reproduce what users and other programs do.
    /// </summary>
    public static int ProbeFlags(string mode)
    {
        using var bridge = new Desktop.DesktopBridge();
        const uint mask = Desktop.DesktopBridge.FWF_AUTOARRANGE | Desktop.DesktopBridge.FWF_SNAPTOGRID;
        uint value = mode switch { "snap" => Desktop.DesktopBridge.FWF_SNAPTOGRID, "arrange" => mask, _ => 0 };
        uint old = bridge.SetFolderFlagsAsync(mask, value).GetAwaiter().GetResult();
        File.WriteAllText(AppPaths.File("probe-flags.txt"), $"flags 0x{old & mask:X} -> 0x{value:X}");
        return 0;
    }

    private static nint s_probeListView;
    private static int s_locationEvents, s_allEvents, s_anyLocation;
    private static readonly List<uint> s_listViewEvents = [];

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static void ProbeWinEvent(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        s_allEvents++;
        if (hwnd == s_probeListView) s_listViewEvents.Add(ev);
        if (ev == Interop.Native.EVENT_OBJECT_LOCATIONCHANGE) s_anyLocation++;
        if (hwnd == s_probeListView && ev == Interop.Native.EVENT_OBJECT_LOCATIONCHANGE) s_locationEvents++;
    }

    /// <summary>
    /// `--probe-notify`: registers for shell change notifications on the desktop (same as the app),
    /// creates and deletes a test file with plain file I/O, and reports what arrives. Read-only
    /// apart from that temporary file.
    /// </summary>
    public static unsafe int ProbeNotify()
    {
        var sb = new StringBuilder();
        var events = new List<string>();
        var win = new NotifyProbeWindow(events);
        string desk = Shell.ShellOps.DesktopDirectory()!;
        string file = Path.Combine(desk, "OpenFences-notify-probe.txt");
        using var root = new Shell.ChangeWatcher(win.Hwnd, Interop.Native.WM_APP + 7);
        using var dir = new Shell.ChangeWatcher(win.Hwnd, Interop.Native.WM_APP + 8, desk);
        sb.AppendLine($"registered: root={root.IsRegistered} dir={dir.IsRegistered}");

        void Step(string label, Action act)
        {
            events.Clear();
            act();
            Interop.Native.PumpFor(3000);
            sb.AppendLine($"{label}: {events.Count} event(s)");
            foreach (var e in events) sb.AppendLine("  " + e);
        }
        Step("A/B plain File.WriteAllText", () => File.WriteAllText(file, "temporary; safe to delete"));
        Step("C explicit SHChangeNotify(CREATE)", () => Interop.Native.SHChangeNotifyPath(0x2 /*SHCNE_CREATE*/, file));
        Step("plain File.Delete", () => File.Delete(file));

        // Same test in a non-desktop folder: is the fault Desktop-specific or shell-wide?
        string other = Path.Combine(Path.GetTempPath(), "OpenFences-notify-probe-dir");
        Directory.CreateDirectory(other);
        using (var otherWatch = new Shell.ChangeWatcher(win.Hwnd, Interop.Native.WM_APP + 8, other))
        {
            sb.AppendLine($"temp-folder watch registered: {otherWatch.IsRegistered}");
            Step("temp folder: plain File.WriteAllText", () => File.WriteAllText(Path.Combine(other, "x.txt"), "x"));
        }
        Directory.Delete(other, recursive: true);
        win.Dispose();
        File.WriteAllText(AppPaths.File("probe-notify.txt"), sb.ToString());
        return 0;
    }

    private sealed class NotifyProbeWindow : Win32Window
    {
        private readonly List<string> _events;
        public NotifyProbeWindow(List<string> events)
        {
            _events = events;
            Create(Interop.Native.WS_EX_TOOLWINDOW, Interop.Native.WS_POPUP, 0, 0, 0, 0, 0, "notify-probe");
        }
        protected override nint OnMessage(uint msg, nint w, nint l, out bool handled)
        {
            handled = false;
            if (msg != Interop.Native.WM_APP + 7 && msg != Interop.Native.WM_APP + 8) return 0;
            var c = Shell.ChangeWatcher.Decode(w, l);
            _events.Add($"[{(msg == Interop.Native.WM_APP + 7 ? "root" : "dir ")}] event=0x{c.Event:X} {c.Name1} {c.Name2}");
            handled = true;
            return 0;
        }
    }

    public static int Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"OpenFences diagnose  {DateTime.Now:u}  OS {Environment.OSVersion.Version}  .NET {Environment.Version}");

        var h = DesktopWindows.Find();
        sb.AppendLine($"Progman=0x{h.Progman:X} DefView=0x{h.DefView:X} ListView=0x{h.ListView:X} valid={h.IsValid}");

        foreach (var m in FenceManager.Monitors())
            sb.AppendLine($"Monitor {m.Device} bounds={m.Bounds} work={m.WorkArea} dpi={m.Dpi} primary={m.Primary}");

        using (var bridge = new DesktopBridge())
        {
            try
            {
                var snap = bridge.SnapshotAsync().GetAwaiter().GetResult();
                sb.AppendLine($"Desktop items={snap.Items.Count} spacing={snap.Spacing} iconSize={snap.IconSize} folderFlags=0x{snap.FolderFlags:X} " +
                              $"autoArrange={(snap.FolderFlags & DesktopBridge.FWF_AUTOARRANGE) != 0} snapToGrid={(snap.FolderFlags & DesktopBridge.FWF_SNAPTOGRID) != 0}");
                foreach (var it in snap.Items)
                    sb.AppendLine($"  {it.Position,-14} {it.DisplayName}  <{it.ParsingName}>");
            }
            catch (Exception ex) { sb.AppendLine($"Desktop snapshot FAILED: {ex}"); }
        }

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var wp = WallpaperComposer.ComposeAsync().GetAwaiter().GetResult();
            sb.AppendLine($"Wallpaper {wp.Width}x{wp.Height} (1/{wp.Scale}) virtual={wp.Virtual} in {sw.ElapsedMilliseconds} ms, center pixel=0x{wp.Pixels[wp.Pixels.Length / 2]:X8}");
        }
        catch (Exception ex) { sb.AppendLine($"Wallpaper FAILED: {ex}"); }

        string path = AppPaths.File("diagnose.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sb.ToString());
        return 0;
    }
}
