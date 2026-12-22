using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;
using Vortice;
using Vortice.Mathematics;

namespace OpenFences.App;

/// <summary>
/// Reads everything start-up needs from disk in parallel, from the first moment of the process.
///
/// Right after sign-in nothing is in the file cache and a dozen programs compete for the disk. Loading
/// fonts, resolving items and checking every shortcut's target one after another on the UI thread made
/// each sign-in start take 4–12 s, against 0.3 s for a warm one. Here each of them has its own thread,
/// and the UI thread only waits for what it needs next. Nothing here changes a file or the layout.
/// </summary>
internal sealed class StartupPrefetch
{
    private static StartupPrefetch? s_begun;
    private static readonly ManualResetEventSlim s_shown = new();
    private static readonly DateTime s_processStart = Process.GetCurrentProcess().StartTime;

    public static long SinceProcessStart() => (long)(DateTime.Now - s_processStart).TotalMilliseconds;

    /// <param name="withItems">False for benchmarks: they use neither the storage folder nor the icon cache.</param>
    public static StartupPrefetch Begin(bool withItems) => s_begun = new StartupPrefetch(withItems);

    /// <summary>What <see cref="Begin"/> started, or a new one without items.</summary>
    public static StartupPrefetch Take() => Interlocked.Exchange(ref s_begun, null) ?? new StartupPrefetch(withItems: false);

    /// <summary>Lets work that isn't urgent keep out of the way until the fences are on screen.</summary>
    public static void WaitUntilShown() => s_shown.Wait(TimeSpan.FromSeconds(20));
    public static void SignalShown() => s_shown.Set();

    public Task<LoadedLayout> Layout { get; }
    public Task<Renderer> Renderer { get; }
    public Task<WallpaperImage> Wallpaper { get; }
    public Task<DesktopStorage?> Storage { get; }
    public Task<IconCache?> IconCache { get; }
    /// <summary>The files in the storage folder, resolved. Reconciling may have moved some since.</summary>
    public Task<Dictionary<string, DesktopItem>> Items { get; }
    /// <summary>Completes when every item's shortcut and icon have been checked, see <see cref="TakeChecked"/>.</summary>
    public Task Checked { get; }

    /// <summary>
    /// The layout. The document belongs to the UI thread, which changes it as soon as it has it; the
    /// background steps use the copy in <paramref name="Fences"/>.
    /// </summary>
    public sealed record LoadedLayout(LayoutStore Store, LayoutDocument Document, List<(string Title, uint Dpi, string[] Items)> Fences);

    /// <summary>An item as it is on disk, with last session's icons if they are still right.</summary>
    public sealed record CheckedItem(ItemFacts Facts, List<(int Size, IconPixels Px)> Icons);

    private readonly ConcurrentQueue<CheckedItem> _checked = new();
    private int _signalled;

    /// <summary>Called on a worker thread when <see cref="TakeChecked"/> has something new.</summary>
    public Action? OnChecked { get; set; }

    private readonly StringBuilder _times = new();

    private StartupPrefetch(bool withItems)
    {
        Mark("entry");
        Layout = OnThread("Layout", () =>
        {
            var store = new LayoutStore(LayoutStore.DefaultPath);
            var doc = store.Load(readOnly: !withItems); // a benchmark may run beside a live instance
            return new LoadedLayout(store, doc, doc.Fences.Select(m => (m.Title, m.Dpi, m.Items.ToArray())).ToList());
        });
        Renderer = OnThread("Fonts", BuildRenderer);
        Wallpaper = WallpaperComposer.ComposeAsync();
        Wallpaper.ContinueWith(_ => Mark("Wallpaper"), TaskContinuationOptions.ExecuteSynchronously);
        if (!withItems)
        {
            Storage = Task.FromResult<DesktopStorage?>(null);
            IconCache = Task.FromResult<IconCache?>(null);
            Items = Task.FromResult(new Dictionary<string, DesktopItem>());
            Checked = Task.CompletedTask;
            return;
        }
        Storage = OnThread("Storage", DesktopStorage.Create);
        IconCache = OnThread("Icon cache", () => (IconCache?)Shell.IconCache.Load(AppPaths.File("iconcache.bin")));
        Items = OnThread("Items", ResolveItems);
        Checked = CheckItemsAsync();
    }

    /// <summary>When each background step was ready, for the log.</summary>
    public string Times { get { lock (_times) return _times.ToString(); } }

    private void Mark(string step)
    {
        lock (_times) _times.Append(_times.Length > 0 ? ", " : "").Append($"{step.ToLowerInvariant()} +{SinceProcessStart()} ms");
    }

    private Task<T> OnThread<T>(string step, Func<T> f, bool mark = true)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try
            {
                var result = f();
                if (mark) Mark(step);
                done.SetResult(result);
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true, Name = "OpenFences.Start " + step };
        t.SetApartmentState(ApartmentState.STA); // shell objects
        t.Start();
        return done.Task;
    }

    // ---- items ------------------------------------------------------------------------------

    private Dictionary<string, DesktopItem> ResolveItems()
    {
        var items = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
        if (Storage.GetAwaiter().GetResult() is not { } storage) return items;
        using var folder = FolderParser.Open(storage.Dir);
        foreach (var p in storage.List())
            if (DesktopStorage.Resolve(p, folder) is { } item) items[p] = item;
        return items;
    }

    private async Task CheckItemsAsync()
    {
        var fences = (await Layout.ConfigureAwait(false)).Fences;
        var storage = await Storage.ConfigureAwait(false);
        // Fenced items first: their icons are what the user is waiting for. The shortcuts on the desktop
        // are compared with the fenced ones in the first refresh.
        var paths = fences.SelectMany(f => f.Items).Concat(DesktopShortcuts())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int next = -1;
        // Many threads: they mostly wait for the disk, or for a shortcut's target on a sleeping drive.
        var workers = Enumerable.Range(1, Math.Min(8, paths.Count)).Select(n => OnThread($"Check {n}", () =>
        {
            for (int i; (i = Interlocked.Increment(ref next)) < paths.Count;) Check(paths[i], storage);
            return true;
        }, mark: false)).ToList();
        await Task.WhenAll(workers).ConfigureAwait(false);
        Mark("Checks");
    }

    private static IEnumerable<string> DesktopShortcuts()
    {
        foreach (var dir in new[] { ShellOps.DesktopDirectory(), ShellOps.PublicDesktopDirectory() })
        {
            string[] files;
            try { files = dir is null ? [] : Directory.GetFiles(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var f in files) if (DesktopStorage.IsShortcut(f)) yield return f;
        }
    }

    private void Check(string path, DesktopStorage? storage)
    {
        var facts = ItemFacts.Read(path);
        if (facts.Stamp == 0) return; // virtual, or gone
        var icons = new List<(int, IconPixels)>();
        if (!facts.Locked && IconCache.GetAwaiter().GetResult() is { } cache)
        {
            icons = cache.Find(path, facts.Stamp);
            // After a normal exit the file is back on the desktop; the cache knows it by its place in storage.
            if (icons.Count == 0 && storage is not null && storage.IsMovable(path))
                icons = cache.Find(Path.Combine(storage.Dir, Path.GetFileName(path)), facts.Stamp);
        }
        _checked.Enqueue(new CheckedItem(facts, icons));
        if (Interlocked.Exchange(ref _signalled, 1) == 0) OnChecked?.Invoke();
    }

    /// <summary>The items checked since the last call.</summary>
    public IEnumerable<CheckedItem> TakeChecked()
    {
        Interlocked.Exchange(ref _signalled, 0); // before looking, so that a later item signals again
        while (_checked.TryDequeue(out var item)) yield return item;
    }

    // ---- rendering --------------------------------------------------------------------------

    /// <summary>
    /// Creates the renderer and draws every title and item name once, off-screen: that loads Direct2D's
    /// rasteriser, the text and symbol fonts and the fallback fonts these names need (Chinese, emoji).
    /// </summary>
    private Renderer BuildRenderer()
    {
        var r = new Renderer();
        try { WarmUp(r, Layout.GetAwaiter().GetResult().Fences); }
        catch (Exception ex) // only an optimisation; the fences report a real problem themselves
        {
            Log.Error("Warming up the renderer failed", ex);
            r.ResetDevice();
        }
        return r;
    }

    private static void WarmUp(Renderer r, List<(string Title, uint Dpi, string[] Items)> fences)
    {
        using var surface = new LayeredSurface();
        surface.EnsureSize(400, 100);
        var rt = r.Target;
        rt.BindDC(surface.Dc, new RawRect(0, 0, 400, 100));
        rt.BeginDraw();
        r.NoiseBrush();
        var box = new Rect(0, 0, 400, 100);
        var ink = r.Brush(new Color4(1, 1, 1, 1));
        // The text sizes a fence uses. If they differ one day, this only costs the time it was meant to save.
        foreach (var (title, dpi, items) in fences)
        {
            float s = dpi / 96f;
            rt.DrawText(title, r.Format(TextKind.Title, 13 * s), box, ink);
            rt.DrawText("\uE712", r.Format(TextKind.Glyph, 11 * s), box, ink);
            foreach (var item in items)
                rt.DrawText(Path.GetFileNameWithoutExtension(item), r.Format(TextKind.Label, 12 * s), box, ink);
        }
        if (rt.EndDraw().Failure) r.ResetDevice();
    }
}
