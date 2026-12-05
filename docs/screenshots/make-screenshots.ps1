<#
.SYNOPSIS
  Renders the README screenshots with the real app, a neutral demo layout and a generated wallpaper.

.DESCRIPTION
  Nothing personal ends up in the images: the fences show demo items kept in an isolated data
  folder (OPENFENCES_DATA_DIR), the acrylic is composed from a generated wallpaper
  (OPENFENCES_WALLPAPER), and the theme is forced per image (OPENFENCES_THEME). Each fence's last
  frame is dumped (OPENFENCES_DUMP) and composited onto the same wallpaper at the window's screen
  position, which is exactly what the desktop shows.

  A running OpenFences is stopped first (single instance; its fenced files stay in storage) and
  started again afterwards. Requires a 1920x1080 primary screen at 100 % scaling.

.EXAMPLE
  ./docs/screenshots/make-screenshots.ps1 -Exe ./publish/OpenFences.exe
#>
param(
    [Parameter(Mandatory)] [string] $Exe,
    [string] $Out = (Join-Path $PSScriptRoot '..\images'),
    [string] $Work = (Join-Path ([IO.Path]::GetTempPath()) 'OpenFences-screenshots')
)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
New-Item -ItemType Directory -Force $Out | Out-Null
if (Test-Path $Work) { Remove-Item -Recurse -Force $Work }
New-Item -ItemType Directory $Work | Out-Null

Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing.Common, System.Drawing.Primitives, System.Collections, System.Runtime, System.Runtime.InteropServices, System.Memory, System.Private.Windows.GdiPlus, System.Private.Windows.Core -TypeDefinition @'
using System; using System.Collections.Generic; using System.Drawing; using System.Drawing.Drawing2D;
using System.Drawing.Imaging; using System.IO; using System.Runtime.InteropServices; using System.Text;
public static class Shot {
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr p, IntPtr a, string c, string n);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, EnumProc p, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  delegate bool EnumProc(IntPtr h, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }

  /// Screen rectangles of the fence windows (OpenFences.Window children of the desktop view).
  public static List<Rectangle> FenceRects() {
    IntPtr dv = IntPtr.Zero;
    EnumWindows((h, l) => { var d = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null); if (d != IntPtr.Zero) { dv = d; return false; } return true; }, IntPtr.Zero);
    var list = new List<Rectangle>();
    EnumChildWindows(dv, (h, l) => {
      var sb = new StringBuilder(64); GetClassName(h, sb, 64);
      if (sb.ToString() == "OpenFences.Window" && IsWindowVisible(h) && GetWindowRect(h, out var r)) list.Add(Rectangle.FromLTRB(r.L, r.T, r.R, r.B));
      return true; }, IntPtr.Zero);
    return list;
  }

  /// Soft "bloom" wallpaper: a diagonal gradient plus a few large glows.
  public static void Wallpaper(string path, int w, int h, bool dark) {
    using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    Color a = dark ? Color.FromArgb(10, 14, 38) : Color.FromArgb(214, 226, 246);
    Color b = dark ? Color.FromArgb(32, 20, 64) : Color.FromArgb(238, 230, 250);
    using (var lg = new LinearGradientBrush(new Rectangle(0, 0, w, h), a, b, 35f)) g.FillRectangle(lg, 0, 0, w, h);
    var glows = dark
      ? new[] { (0.72f, 0.35f, 0.55f, Color.FromArgb(150, 40, 90, 220)), (0.30f, 0.80f, 0.50f, Color.FromArgb(120, 120, 50, 200)), (0.95f, 0.95f, 0.35f, Color.FromArgb(110, 0, 150, 200)) }
      : new[] { (0.72f, 0.35f, 0.55f, Color.FromArgb(150, 120, 170, 255)), (0.30f, 0.80f, 0.50f, Color.FromArgb(120, 200, 160, 255)), (0.95f, 0.95f, 0.35f, Color.FromArgb(110, 120, 220, 240)) };
    foreach (var (cx, cy, rr, c) in glows) {
      float r = rr * w; var rect = new RectangleF(cx * w - r, cy * h - r, 2 * r, 2 * r);
      using var gp = new GraphicsPath(); gp.AddEllipse(rect);
      using var pg = new PathGradientBrush(gp) { CenterColor = c, SurroundColors = new[] { Color.FromArgb(0, c) } };
      g.FillEllipse(pg, rect);
    }
    bmp.Save(path, ImageFormat.Png);
  }

  /// Composites premultiplied BGRA dumps ("W H\n" + pixels) onto the wallpaper at their window rects.
  public static void Composite(string wallpaper, string[] dumps, Rectangle[] rects, string outPath, Rectangle crop) {
    using var bg = new Bitmap(wallpaper);
    using var canvas = new Bitmap(bg.Width, bg.Height, PixelFormat.Format32bppArgb);
    using (var g = Graphics.FromImage(canvas)) g.DrawImage(bg, 0, 0, bg.Width, bg.Height);
    var data = canvas.LockBits(new Rectangle(0, 0, canvas.Width, canvas.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
    var dst = new byte[data.Stride * canvas.Height]; Marshal.Copy(data.Scan0, dst, 0, dst.Length);
    for (int i = 0; i < dumps.Length; i++) {
      var all = File.ReadAllBytes(dumps[i]); int nl = Array.IndexOf(all, (byte)'\n');
      var hdr = Encoding.ASCII.GetString(all, 0, nl).Split(' '); int w = int.Parse(hdr[0]), h = int.Parse(hdr[1]);
      var r = rects[i];
      for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) {
        int sx = r.X + x, sy = r.Y + y; if (sx < 0 || sy < 0 || sx >= canvas.Width || sy >= canvas.Height) continue;
        int s = nl + 1 + (y * w + x) * 4, d = sy * data.Stride + sx * 4; int sa = all[s + 3];
        for (int c = 0; c < 3; c++) dst[d + c] = (byte)Math.Min(255, all[s + c] + dst[d + c] * (255 - sa) / 255);
        dst[d + 3] = 255;
      }
    }
    Marshal.Copy(dst, 0, data.Scan0, dst.Length); canvas.UnlockBits(data);
    using var cropped = canvas.Clone(crop, PixelFormat.Format32bppArgb);
    cropped.Save(outPath, ImageFormat.Png);
  }
}
'@

# ---- demo items (isolated storage folder; nothing on the real desktop) ----------------------
$data = Join-Path $Work 'data'; $store = Join-Path $data 'Storage'
New-Item -ItemType Directory -Force $store | Out-Null
$sh = New-Object -ComObject WScript.Shell
function Link($name, $target, $icon) {
    $p = Join-Path $store "$name.lnk"; $s = $sh.CreateShortcut($p); $s.TargetPath = $target
    if ($icon) { $s.IconLocation = $icon }; $s.Save(); $p
}
$sys = [Environment]::SystemDirectory
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | ? { Test-Path $_ } | Select-Object -First 1
$apps = @(
    (Link 'File Explorer' "$env:WINDIR\explorer.exe"),
    (Link 'Notepad' "$sys\notepad.exe"),
    (Link 'Command Prompt' "$sys\cmd.exe"),
    (Link 'PowerShell' "$sys\WindowsPowerShell\v1.0\powershell.exe"),
    (Link 'Task Manager' "$sys\taskmgr.exe"),
    (Link 'Control Panel' "$sys\control.exe"),
    (Link 'Remote Desktop' "$sys\mstsc.exe"),
    (Link 'Registry Editor' "$env:WINDIR\regedit.exe")
)
if ($edge) { $apps = @(Link 'Microsoft Edge' $edge) + $apps }
$docs = foreach ($n in 'Q4 Report.docx', 'Budget 2027.xlsx', 'Pitch.pptx', 'Contract.pdf', 'Meeting notes.txt', 'Backup.zip') {
    $p = Join-Path $store $n; Set-Content $p 'OpenFences demo item'; $p
}
$projects = foreach ($n in 'Website', 'Design assets', 'Photos', 'Archive') { (New-Item -ItemType Directory (Join-Path $store $n)).FullName }
$games = @((Link 'Solitaire' "$sys\cmd.exe" "$sys\imageres.dll,186"))

# Distinct sizes so every dumped frame can be matched to its window.
$fences = @(
    @{ title = 'Apps';     bounds = @{ x = 1148; y = 36;  w = 344; h = 352 }; items = $apps },
    @{ title = 'Projects'; bounds = @{ x = 1512; y = 36;  w = 372; h = 226 }; items = $projects; transparency = 35 },
    @{ title = 'Work';     bounds = @{ x = 1148; y = 408; w = 344; h = 262 }; items = $docs },
    @{ title = 'Games';    bounds = @{ x = 1512; y = 282; w = 372; h = 200 }; items = $games; rolledUp = $true }
)
Add-Type -AssemblyName System.Windows.Forms
$primary = [Windows.Forms.Screen]::PrimaryScreen
$wa = $primary.WorkingArea
$placement = @{ dpi = 96; monitor = $primary.DeviceName; monitorWorkArea = @{ x = $wa.X; y = $wa.Y; w = $wa.Width; h = $wa.Height } }
@{ version = 1; checkForUpdates = $false; fences = @($fences | % { $_ + $placement }) } | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $data 'layout.json')

# ---- render ---------------------------------------------------------------------------------
$userExe = (Get-Process OpenFences -ErrorAction SilentlyContinue | Select-Object -First 1).Path
Get-Process OpenFences -ErrorAction SilentlyContinue | % { $_ | Stop-Process -Force; $_.WaitForExit(5000) | Out-Null }
$log = Join-Path $data 'openfences.log'
try {
    foreach ($theme in 'light', 'dark') {
        $wall = Join-Path $Work "wallpaper-$theme.png"; [Shot]::Wallpaper($wall, 1920, 1080, $theme -eq 'dark')
        $dump = Join-Path $Work "dump-$theme"; New-Item -ItemType Directory -Force $dump | Out-Null
        $env:OPENFENCES_DATA_DIR = $data; $env:OPENFENCES_WALLPAPER = $wall; $env:OPENFENCES_THEME = $theme; $env:OPENFENCES_DUMP = $dump
        $before = if (Test-Path $log) { @(Get-Content $log).Count } else { 0 }
        $app = Start-Process $Exe -PassThru
        'OPENFENCES_DATA_DIR', 'OPENFENCES_WALLPAPER', 'OPENFENCES_THEME', 'OPENFENCES_DUMP' | % { Remove-Item "Env:$_" }
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ($sw.Elapsed.TotalSeconds -lt 30 -and -not ((Get-Content $log -ErrorAction SilentlyContinue | Select-Object -Skip $before) -match 'Startup:')) { Start-Sleep -Milliseconds 200 }
        Start-Sleep 2   # wallpaper composition and the final repaint
        $rects = [Shot]::FenceRects()
        $dumps = Get-ChildItem $dump -Filter *.bgra | % FullName
        $pairs = foreach ($d in $dumps) {
            $hdr = ([IO.File]::ReadAllBytes($d)[0..15] | % { [char]$_ }) -join '' -split "`n" | Select-Object -First 1
            $w, $h = $hdr -split ' ' | % { [int]$_ }
            $r = $rects | ? { $_.Width -eq $w -and $_.Height -eq $h } | Select-Object -First 1
            if ($r) { [pscustomobject]@{ Dump = $d; Rect = $r } } else { Write-Warning "no window for $d ($w x $h)" }
        }
        "${theme}: $($rects.Count) fence windows, $(@($pairs).Count) frames matched"
        # Crop to the fences with a margin of wallpaper around them.
        $u = $pairs[0].Rect; foreach ($p in $pairs) { $u = [Drawing.Rectangle]::Union($u, $p.Rect) }
        $u.Inflate(56, 44); $crop = [Drawing.Rectangle]::Intersect($u, [Drawing.Rectangle]::new(0, 0, 1920, 1080))
        [Shot]::Composite($wall, [string[]]$pairs.Dump, [Drawing.Rectangle[]]$pairs.Rect, (Join-Path $Out "screenshot-$theme.png"), $crop)
        Stop-Process -Id $app.Id -Force; $app.WaitForExit(5000) | Out-Null
    }
}
finally {
    'OPENFENCES_DATA_DIR', 'OPENFENCES_WALLPAPER', 'OPENFENCES_THEME', 'OPENFENCES_DUMP' | % { Remove-Item "Env:$_" -ErrorAction SilentlyContinue }
    Get-Process OpenFences -ErrorAction SilentlyContinue | ? Path -ne $userExe | Stop-Process -Force
    if ($userExe) { Start-Process $userExe }
}

# ---- app icon -------------------------------------------------------------------------------
$ico = Join-Path $PSScriptRoot '..\..\src\OpenFences\Assets\OpenFences.ico'
# The .ico stores its 256 px frame as a PNG: copy that frame out unchanged.
$b = [IO.File]::ReadAllBytes((Resolve-Path $ico).Path)
for ($i = 0; $i -lt [BitConverter]::ToUInt16($b, 4); $i++) {
    $e = 6 + 16 * $i
    if ($b[$e] -eq 0) { [IO.File]::WriteAllBytes((Join-Path $Out 'icon.png'), $b[([BitConverter]::ToUInt32($b, $e + 12))..([BitConverter]::ToUInt32($b, $e + 12) + [BitConverter]::ToUInt32($b, $e + 8) - 1)]) }
}
Get-ChildItem $Out | % { "{0,-24} {1,8:N0} KB" -f $_.Name, ($_.Length / 1KB) }
