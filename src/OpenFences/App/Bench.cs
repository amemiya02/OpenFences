using System.Diagnostics;
using System.Text;
using OpenFences.Fences;

namespace OpenFences.App;

/// <summary>
/// `OpenFences --bench`: renders the first fence filled with every desktop item many times and
/// reports where frame time goes: our managed code issuing draw calls, Direct2D rasterisation
/// (EndDraw) and UpdateLayeredWindow, plus managed allocations and GC counts.
/// Read-only for the desktop: bench mode never parks icons or changes Explorer settings.
/// </summary>
internal sealed class PerfRecorder
{
    private readonly List<(double Managed, double Raster, double Present, long Alloc)> _frames = [];
    public bool Enabled { get; set; }

    public void Record(long t0, long tDraw, long tRaster, long tEnd, long alloc0)
    {
        if (!Enabled) return;
        double ms(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
        _frames.Add((ms(t0, tDraw), ms(tDraw, tRaster), ms(tRaster, tEnd), GC.GetAllocatedBytesForCurrentThread() - alloc0));
    }

    public static async Task RunAsync(FenceManager mgr, Func<IReadOnlyList<FenceWindow>> fences)
    {
        var sb = new StringBuilder();
        var proc = Process.GetCurrentProcess();
        sb.AppendLine($"startup→ready {(DateTime.Now - proc.StartTime).TotalMilliseconds:F0} ms");

        await Task.Delay(2500); // let the icon thread finish
        var f = fences()[0];
        int items = mgr.ItemsOf(f.Model).Count;

        for (int i = 0; i < 50; i++) f.Render(); // warm-up (JIT tiering, D2D caches)
        var perf = mgr.Perf!;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        perf.Enabled = true;
        const int N = 1000;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < N; i++) f.Render();
        sw.Stop();
        perf.Enabled = false;

        var fr = perf._frames;
        double P(Func<(double, double, double, long), double> sel, double q)
        {
            var v = fr.Select(sel).OrderBy(x => x).ToArray();
            return v[(int)Math.Min(v.Length - 1, q * v.Length)];
        }
        proc.Refresh();
        sb.AppendLine($"fence {f.Body.W}x{f.Body.H}px, {items} items, {N} frames in {sw.Elapsed.TotalMilliseconds:F0} ms ({N / sw.Elapsed.TotalSeconds:F0} fps)");
        sb.AppendLine($"managed draw-call code  p50 {P(x => x.Item1, .5):F3} ms  p99 {P(x => x.Item1, .99):F3} ms");
        sb.AppendLine($"D2D rasterise (EndDraw) p50 {P(x => x.Item2, .5):F3} ms  p99 {P(x => x.Item2, .99):F3} ms");
        sb.AppendLine($"UpdateLayeredWindow     p50 {P(x => x.Item3, .5):F3} ms  p99 {P(x => x.Item3, .99):F3} ms");
        sb.AppendLine($"managed alloc/frame     avg {fr.Average(x => x.Alloc):F0} B");
        sb.AppendLine($"GC during bench         gen0 {GC.CollectionCount(0) - g0}  gen1 {GC.CollectionCount(1) - g1}  gen2 {GC.CollectionCount(2) - g2}");
        sb.AppendLine($"working set {proc.WorkingSet64 / 1048576.0:F1} MB  private {proc.PrivateMemorySize64 / 1048576.0:F1} MB  managed heap {GC.GetTotalMemory(false) / 1048576.0:F1} MB  GC committed {GC.GetGCMemoryInfo().TotalCommittedBytes / 1048576.0:F1} MB");
        sb.AppendLine($"modules loaded {proc.Modules.Count}, threads {proc.Threads.Count}");

        // Cost of one C# → COM call through Vortice (a native C++ virtual call is ~1–2 ns).
        var brush = mgr.Renderer.Brush(new Vortice.Mathematics.Color4(1, 1, 1, 1));
        const int Calls = 2_000_000;
        for (int i = 0; i < 10_000; i++) brush.Opacity = 1f;
        var cs = Stopwatch.StartNew();
        for (int i = 0; i < Calls; i++) brush.Opacity = (i & 1) == 0 ? 1f : 0.5f;
        cs.Stop();
        sb.AppendLine($"C#→COM call (ID2D1Brush::SetOpacity) {cs.Elapsed.TotalNanoseconds / Calls:F1} ns/call");

        // Pure managed per-frame logic: grid layout + hit testing for this fence.
        var grid = new OpenFences.Core.FenceGrid(84, 110, f.Body.W - 12, items);
        var ms2 = Stopwatch.StartNew();
        int acc = 0;
        for (int i = 0; i < 1_000_000; i++) { var c = grid.Cell(i % Math.Max(1, items)); acc += grid.HitTest(c.X + 1, c.Y + 1); }
        ms2.Stop();
        sb.AppendLine($"managed layout (Cell + HitTest) {ms2.Elapsed.TotalNanoseconds / 1_000_000:F1} ns/item  [{acc}]");
        sb.AppendLine($"render target: {Environment.GetEnvironmentVariable("OPENFENCES_RENDER") ?? "software (default)"}");

        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenFences", "bench.txt");
        File.WriteAllText(path, sb.ToString());
    }
}
