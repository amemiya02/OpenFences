using System.Diagnostics;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;

// bench               how long a frame, a wallpaper and the lookups of a start take
// bench pictures DIR  every state of a fence as PNG files, and the pictures of the README
// Neither touches the user's files or fences: everything is made up, and no window is shown.
Thread.CurrentThread.SetApartmentState(ApartmentState.Unknown);
Thread.CurrentThread.SetApartmentState(ApartmentState.STA); // shell objects
if (args is ["pictures", var folder])
{
    folder = Directory.CreateDirectory(folder).FullName;
    using var pictures = new Pictures();
    pictures.States(folder);
    pictures.Readme(folder);
    return;
}

string dir = Directory.CreateTempSubdirectory("OpenFencesBench-").FullName;
Environment.SetEnvironmentVariable("OPENFENCES_DATA_DIR", dir);
Environment.SetEnvironmentVariable("OPENFENCES_THEME", "dark");
Console.WriteLine($"{"",-52}{"p50",10}{"p99",10}{"bytes",12}");

var rng = new Random(1);
var wallpaper = new WallpaperImage(480, 270, Enumerable.Range(0, 480 * 270).Select(_ => (uint)rng.Next() | 0xFF000000).ToArray(), new RectI(0, 0, 1920, 1080));
var pidl = Pidl.FromPath(dir)!;
var icon = new Picture(48, 48, Enumerable.Range(0, 48 * 48 * 4).Select(i => (byte)(i % 4 == 3 ? 255 : rng.Next(256))).ToArray());

using (var renderer = new Renderer { Wallpaper = wallpaper })
using (var canvas = new Canvas())
using (var window = new LayeredWindow())
{
    var painter = new FencePainter(renderer);
    foreach (int items in new[] { 12, 60, 300 })
    {
        var view = new FenceView
        {
            Metrics = new FenceMetrics(96, 48, 560, 700, items), Body = new RectI(100, 100, 560, 700), ShownHeight = 700, Title = "Fence", Theme = renderer.Theme,
            Items = Enumerable.Range(0, items).Select(i => new DesktopItem(pidl, $@"C:\{i}", $"Item {i} report draft.txt", default)).ToList(),
        };
        view.Selection.Show(view.Items.Select(i => i.ParsingName).ToList());
        void Frame() { painter.Paint(canvas, view, (_, _) => icon); canvas.Present(window.Hwnd); }
        Measure($"Frame, 560 x 700, {items} items", 1000, _ => Frame());
        if (items == 300) Measure("  while scrolling", 1000, i => { view.Scroll = i * 40 % view.Metrics.MaxScroll; Frame(); });
        if (items == 60) Measure("  while being moved", 300, i => { view.Body = new RectI(100 + i, 100, 560, 700); Frame(); });
    }
}

foreach (var (w, h, what) in new[] { (480, 270, "one Full HD screen"), (1920, 540, "two 4K screens") })
{
    var px = new uint[w * h];
    var source = Enumerable.Range(0, w * h).Select(_ => (uint)rng.Next() | 0xFF000000).ToArray();
    Measure($"Blurred wallpaper, {what}", 60, _ => { source.CopyTo(px, 0); BoxBlur.Blur(px, w, h, WallpaperComposer.BlurRadius); });
}

var doc = new LayoutDocument
{
    Fences = Enumerable.Range(0, 20).Select(f => new FenceModel { Items = new ItemList(Enumerable.Range(0, 150).Select(i => $@"C:\Users\someone\OpenFences Storage\Item {f}-{i} report draft.txt")) }).ToList(),
};
var desktop = Enumerable.Range(0, 300).Select(i => $@"C:\Users\someone\Desktop\Item {i}.txt").ToList();
Measure("Which of 300 desktop icons are among 3,000 fenced", 200, _ => { int n = 0; foreach (var d in desktop) if (doc.IsFenced(d)) n++; Trace.Assert(n == 0); });

string file = Path.Combine(dir, "icons.bin");
var names = doc.AllItems.Take(2000).ToList();
IconCache.Save(file, names.ConvertAll(n => new CachedIcon(n, 48, icon, 1)));
var cache = IconCache.Load(file);
Measure("2,000 icons of the last session found", 100, _ => { foreach (var n in names) cache.Find(n, 1); });
Directory.Delete(dir, recursive: true);

static void Measure(string what, int times, Action<int> step)
{
    for (int i = 0; i < Math.Min(times, 50); i++) step(i);
    var ms = new double[times];
    long bytes = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < times; i++)
    {
        long start = Stopwatch.GetTimestamp();
        step(i);
        ms[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    bytes = (GC.GetAllocatedBytesForCurrentThread() - bytes) / times;
    Array.Sort(ms);
    Console.WriteLine($"{what,-52}{ms[times / 2],7:F3} ms{ms[times * 99 / 100],7:F3} ms{bytes,12:N0}");
}

internal sealed class LayeredWindow : Win32Window
{
    public LayeredWindow() => Create(Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW, Native.WS_POPUP, 0, 0, 1, 1, 0);
    protected override nint OnMessage(uint msg, nint w, nint l, out bool handled) { handled = false; return 0; }
}
