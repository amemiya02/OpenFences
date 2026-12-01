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
                    uint done = fwd.Drop(data, 0, new Interop.POINT(101, 101), Shell.DropEffect.Copy);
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
