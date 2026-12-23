using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Model;
using OpenFences.Rendering;
using OpenFences.Shell;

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

    public static void Begin() => s_begun = new StartupPrefetch();

    /// <summary>What <see cref="Begin"/> started.</summary>
    public static StartupPrefetch Take() => Interlocked.Exchange(ref s_begun, null) ?? new StartupPrefetch();

    /// <summary>Lets work that isn't urgent keep out of the way until the fences are on screen.</summary>
    public static void WaitUntilShown() => s_shown.Wait(TimeSpan.FromSeconds(20));
    public static void SignalShown() => s_shown.Set();

    public Task<LoadedLayout> Layout { get; }
    public Task<Renderer> Renderer { get; }
    public Task<WallpaperImage> Wallpaper { get; }
    public Task<DesktopStorage?> Storage { get; }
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
    public sealed record CheckedItem(ItemFacts Facts, List<(int Size, Picture Px)> Icons);

    public static string IconCachePath => AppPaths.File("iconcache.bin");

    private Task<IconCache>? _icons; // several MB: gone when every item has been looked up
    private readonly ConcurrentQueue<CheckedItem> _checked = new();
    private int _signalled;

    /// <summary>Called on a worker thread when <see cref="TakeChecked"/> has something new.</summary>
    public Action? OnChecked { get; set; }

    private readonly StringBuilder _times = new();

    private StartupPrefetch()
    {
        Mark("entry");
        Layout = OnThread("Layout", () =>
        {
            var store = new LayoutStore(LayoutStore.DefaultPath);
            var doc = store.Load();
            return new LoadedLayout(store, doc, doc.Fences.Select(m => (m.Title, m.Dpi, m.Items.ToArray())).ToList());
        });
        Renderer = OnThread("Fonts", BuildRenderer);
        Wallpaper = WallpaperComposer.ComposeAsync();
        Wallpaper.ContinueWith(_ => Mark("Wallpaper"), TaskContinuationOptions.ExecuteSynchronously);
        Storage = OnThread("Storage", DesktopStorage.Create);
        _icons = OnThread("Icon cache", () => IconCache.Load(IconCachePath));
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
        _icons = null;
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
        var icons = new List<(int, Picture)>();
        if (!facts.Locked && _icons?.GetAwaiter().GetResult() is { } cache)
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
        PopupMenu.FollowTheme();
        try
        {
            r.WarmUp(Layout.GetAwaiter().GetResult().Fences.SelectMany(f =>
            {
                var m = new FenceMetrics(f.Dpi, 48, 400, 300, f.Items.Length);
                TileKey Text(TileKind kind, string text, float size) => new(kind, m.Px(200), m.Px(40), size, r.Theme.Text, null, text);
                return f.Items.Select(i => Text(TileKind.Label, Path.GetFileNameWithoutExtension(i), m.LabelText))
                    .Append(Text(TileKind.Title, f.Title, m.TitleText)).Append(Text(TileKind.Glyph, "\uE712", m.Glyph));
            }));
        }
        catch (Exception ex) { Log.Error("Warming up the renderer failed", ex); } // only an optimisation; the fences report a real problem themselves
        return r;
    }
}
