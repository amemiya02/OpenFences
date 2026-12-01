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

        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenFences", "diagnose.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sb.ToString());
        return 0;
    }
}
