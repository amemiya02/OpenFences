using System.Numerics;
using System.Runtime.InteropServices;
using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Rendering;
using OpenFences.Shell;
using Vortice.Mathematics;
using Vortice.WIC;
using RectI = OpenFences.Core.RectI;

/// <summary>
/// Paints fences with the app's own painter into PNG files: the two pictures of the README, and a sheet with
/// every state a fence can be in for each theme and scaling. Needs no running app and shows nothing of the
/// user's desktop: items and wallpaper are made up.
/// </summary>
internal sealed class Pictures : IDisposable
{
    private readonly string _files = Directory.CreateTempSubdirectory("OpenFencesPictures-").FullName;
    private readonly Dictionary<(string, int), Picture?> _icons = [];
    private readonly Renderer _renderer = new();
    private readonly Canvas _canvas = new();
    private readonly FencePainter _painter;
    private uint[] _screen = [];
    private int _width, _height;

    public Pictures() => _painter = new FencePainter(_renderer);

    public void Dispose()
    {
        _canvas.Dispose();
        _renderer.Dispose();
        Directory.Delete(_files, recursive: true);
    }

    private static readonly Color4 s_accent = new(0f, 0.47f, 0.83f, 1f);

    public void Readme(string folder)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows), system = Environment.SystemDirectory;
        DesktopItem App(string name, string file) => new(Pidl.FromPath(file)!, file, name, default);
        DesktopItem[] apps =
        [
            App("File Explorer", $@"{windows}\explorer.exe"), App("Notepad", $@"{system}\notepad.exe"), App("Command Prompt", $@"{system}\cmd.exe"),
            App("PowerShell", $@"{system}\WindowsPowerShell\v1.0\powershell.exe"), App("Task Manager", $@"{system}\taskmgr.exe"),
            App("Control Panel", $@"{system}\control.exe"), App("Remote Desktop", $@"{system}\mstsc.exe"), App("Registry Editor", $@"{windows}\regedit.exe"),
        ];
        foreach (bool dark in new[] { true, false })
        {
            Wallpaper(860, 700, dark);
            Fence(56, 44, 344, 352, "Apps", dark, apps);
            Fence(420, 44, 372, 226, "Projects", dark, Folders("Website", "Design assets", "Photos", "Archive"), v => v.Opacity = v.RestingOpacity = 0.65f);
            Fence(56, 416, 344, 240, "Work", dark, Files("Q4 Report.docx", "Budget 2027.xlsx", "Pitch.pptx", "Contract.pdf", "Meeting notes.txt", "Backup.zip"));
            Fence(420, 290, 372, 200, "Games", dark, Files("Solitaire.txt"), v => (v.RolledUp, v.ShownHeight) = (true, v.Metrics.Title));
            Save(Path.Combine(folder, dark ? "screenshot-dark.png" : "screenshot-light.png"));
        }
    }

    public void States(string folder)
    {
        foreach (uint dpi in new uint[] { 96, 144, 192 })
            foreach (string name in new[] { "dark", "light", "contrast" })
            {
                int Px(int at100) => (int)(at100 * dpi / 96);
                bool dark = name != "light";
                Wallpaper(Px(1260), Px(760), dark);
                int n = 0;
                void Add(string title, int w, int h, DesktopItem[] items, Action<FenceView>? change = null)
                {
                    int column = n % 4, row = n++ / 4;
                    Fence(Px(16 + column * 312), Px(16 + row * 248), Px(w), Px(h), title, dark, items, v =>
                    {
                        if (name == "contrast") v.Theme = Theme.Contrast(new Color4(0, 0, 0), new Color4(1, 1, 1), new Color4(0.1f, 0.92f, 1f));
                        change?.Invoke(v);
                    }, dpi);
                }
                var few = Files("Q4 Report.docx", "Budget 2027.xlsx", "Pitch.pptx", "An extraordinarily long name that never ends (2).pdf", "超长的中文文件名测试项目计划书.txt");
                var many = Files(Enumerable.Range(1, 40).Select(i => $"Item {i}.txt").ToArray());
                void Select(FenceView v, int count) { for (int i = 0; i < count; i++) v.Selection.Toggle(i); }
                Add("At rest", 296, 232, few);
                Add("Selected, with the keyboard", 296, 232, few, v => { Select(v, 2); (v.Focused, v.ShowFocus) = (true, true); });
                Add("Selected, elsewhere", 296, 232, few, v => Select(v, 2));
                Add("Mouse over an item", 296, 232, few, v => (v.Hovered, v.Hover) = (true, new FenceHit(FencePart.Item, Item: 1)));
                Add("Files dragged over it", 296, 232, few, v => (v.DropTarget, v.InsertAt) = (true, 1));
                Add("Selection rectangle", 296, 232, few, v => { Select(v, 1); (v.Hovered, v.Focused, v.Band) = (true, true, new RectI(Px(6), Px(60), Px(180), Px(90))); });
                Add("Scrolled, thumb held", 296, 232, many, v => (v.Hovered, v.ThumbHeld, v.Scroll) = (true, true, Px(300)));
                Add("Empty", 296, 232, [], v => v.Message = new FenceMessage("\uE710", "Drag desktop icons here"));
                Add("Folder not available", 296, 232, [], v => (v.IsPortal, v.Hovered, v.Hover, v.Message) =
                    (true, true, new FenceHit(FencePart.Action), new FenceMessage("\uE783", "Folder not available", @"D:\Some folder\that was here\yesterday", "Change folder…")));
                Add("Rolled up", 296, 232, many, v => (v.RolledUp, v.ShownHeight) = (true, v.Metrics.Title));
                Add("Rolled up, mouse over a button", 296, 232, many, v => (v.RolledUp, v.ShownHeight, v.Hovered, v.Hover) = (true, v.Metrics.Title, true, new FenceHit(FencePart.MenuButton)));
                Add("Tint", 296, 232, few, v => v.Theme = v.Theme.WithTint("#C2410C"));
                Save(Path.Combine(folder, $"states-{name}-{dpi * 100 / 96}.png"));
            }
    }

    // ---- making it up -----------------------------------------------------------------------

    private DesktopItem[] Files(params string[] names) => Items(names, p => File.WriteAllText(p, ""));
    private DesktopItem[] Folders(params string[] names) => Items(names, p => Directory.CreateDirectory(p));

    private DesktopItem[] Items(string[] names, Action<string> make) => names.Select(name =>
    {
        string path = Path.Combine(_files, name);
        if (!Path.Exists(path)) make(path);
        return new DesktopItem(Pidl.FromPath(path)!, path, name, default);
    }).ToArray();

    /// <summary>A gradient with a few large glows, once sharp for the screen and once blurred for the fences.</summary>
    private void Wallpaper(int width, int height, bool dark)
    {
        (_width, _height) = (width, height);
        var (from, to) = dark ? (new Vector3(38, 14, 10), new Vector3(64, 20, 32)) : (new Vector3(246, 226, 214), new Vector3(250, 230, 238));
        (float X, float Y, float R, float Strength, Vector3 Color)[] glows = dark
            ? [(0.72f, 0.35f, 0.55f, 0.6f, new(220, 90, 40)), (0.30f, 0.80f, 0.50f, 0.5f, new(200, 50, 120)), (0.95f, 0.95f, 0.35f, 0.45f, new(200, 150, 0))]
            : [(0.72f, 0.35f, 0.55f, 0.6f, new(255, 170, 120)), (0.30f, 0.80f, 0.50f, 0.5f, new(255, 160, 200)), (0.95f, 0.95f, 0.35f, 0.45f, new(240, 220, 120))];
        uint At(float x, float y)
        {
            var c = from + (to - from) * Math.Clamp((x + y) / (width + height), 0, 1);
            foreach (var g in glows)
            {
                float dx = (x - g.X * width) / (g.R * width), dy = (y - g.Y * height) / (g.R * width);
                c += (g.Color - c) * (g.Strength * MathF.Max(0, 1 - MathF.Sqrt(dx * dx + dy * dy)));
            }
            return 0xFF000000 | (uint)c.Z << 16 | (uint)c.Y << 8 | (uint)c.X;
        }
        _screen = new uint[width * height];
        for (int i = 0; i < _screen.Length; i++) _screen[i] = At(i % width + 0.5f, i / width + 0.5f);
        const int Scale = WallpaperImage.Scale;
        int w = width / Scale, h = height / Scale;
        var small = new uint[w * h];
        for (int i = 0; i < small.Length; i++) small[i] = At((i % w + 0.5f) * Scale, (i / w + 0.5f) * Scale);
        BoxBlur.Blur(small, w, h, WallpaperComposer.BlurRadius);
        _renderer.Wallpaper = new WallpaperImage(w, h, small, new RectI(0, 0, width, height));
    }

    private void Fence(int x, int y, int w, int h, string title, bool dark, DesktopItem[] items, Action<FenceView>? change = null, uint dpi = 96)
    {
        var view = new FenceView
        {
            Metrics = new FenceMetrics(dpi, (int)(48 * dpi / 96), w, h, items.Length), Body = new RectI(x, y, w, h), ShownHeight = h,
            Title = title, Theme = dark ? Theme.Dark(s_accent) : Theme.Light(s_accent), Items = items,
        };
        view.Selection.Show(items.Select(i => i.ParsingName).ToList());
        change?.Invoke(view);
        _painter.Paint(_canvas, view, (item, size) => CollectionsMarshal.GetValueRefOrAddDefault(_icons, (item.ParsingName, size), out _) ??= IconLoader.Load(item.Pidl, size)?.FitTo(size));
        for (int row = 0; row < _canvas.Height; row++)
        {
            var under = _screen.AsSpan((y - view.Metrics.Shadow + row) * _width + x - view.Metrics.Shadow, _canvas.Width);
            Canvas.Over(_canvas.Row(row), under);
        }
    }

    private void Save(string file)
    {
        using var wic = new IWICImagingFactory();
        using var stream = wic.CreateStream(file, FileAccess.Write);
        using var png = wic.CreateEncoder(ContainerFormat.Png, stream);
        using var frame = png.CreateNewFrame(out _);
        frame.Initialize();
        frame.SetSize((uint)_width, (uint)_height);
        var opaque = PixelFormat.Format24bppBGR;
        frame.SetPixelFormat(ref opaque);
        var bytes = new byte[_width * _height * 3];
        for (int i = 0; i < _screen.Length; i++) (bytes[i * 3], bytes[i * 3 + 1], bytes[i * 3 + 2]) = ((byte)_screen[i], (byte)(_screen[i] >> 8), (byte)(_screen[i] >> 16));
        frame.WritePixels((uint)_height, (uint)(_width * 3), bytes);
        frame.Commit();
        png.Commit();
        Console.WriteLine(file);
    }
}
