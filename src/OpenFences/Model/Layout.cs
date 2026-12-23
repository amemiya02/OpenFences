using System.Text.Json;
using System.Text.Json.Serialization;
using OpenFences.Core;

namespace OpenFences.Model;

public sealed class FenceModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "New fence";
    public RectI Bounds { get; set; }
    public string? Monitor { get; set; }
    public RectI MonitorWorkArea { get; set; }
    public uint Dpi { get; set; } = 96;
    public bool RolledUp { get; set; }
    /// <summary>Desktop-absolute parsing names, in display order.</summary>
    public ItemList Items { get; set; } = [];
    /// <summary>Icon size in logical pixels; 0 = follow the desktop's icon size.</summary>
    public int IconSize { get; set; }
    /// <summary>Background transparency in percent: 0 = solid acrylic, 100 = only icons and labels.</summary>
    public int Transparency { get; set; }
    /// <summary>Non-null = folder portal: the fence shows this folder and <see cref="Items"/> stays empty.</summary>
    public string? FolderPath { get; set; }
    [JsonIgnore]
    public bool IsPortal => FolderPath is not null;
    /// <summary>Display order of a portal.</summary>
    public SortMode Sort { get; set; }
    /// <summary>Kinds of new desktop items this fence collects.</summary>
    public ItemKinds Collect { get; set; }
    /// <summary>Name patterns of new desktop items this fence collects, see <see cref="NamePattern"/>.</summary>
    public string? CollectPattern { get; set; }
    /// <summary>Inactive for portals: they never take files.</summary>
    [JsonIgnore]
    public CollectRule Rule => IsPortal ? default : new(Collect, CollectPattern);
    /// <summary>"#RRGGBB", or null for the default colour.</summary>
    public string? Tint { get; set; }

    public static int ClampTransparency(int percent) => Math.Clamp(percent, 0, 100);
}

public sealed class LayoutDocument
{
    public int Version { get; set; } = 1;
    public List<FenceModel> Fences { get; set; } = [];
    /// <summary>Desktop folder flags captured before OpenFences changed them; restored on exit.</summary>
    public uint? OriginalFolderFlags { get; set; }
    /// <summary>Peek a rolled-up fence open while hovering it.</summary>
    public bool HoverPeek { get; set; } = true;
    /// <summary>Check GitHub releases for a newer version (at most once a day).</summary>
    public bool CheckForUpdates { get; set; } = true;
    public DateTimeOffset? LastUpdateCheck { get; set; }
    /// <summary>A version the user chose to skip.</summary>
    public string? SkippedVersion { get; set; }
    /// <summary>UI language: null = Windows language, "en" or "zh-Hans".</summary>
    public string? Language { get; set; }
    /// <summary>
    /// Entries may name files in storage that are on the desktop. Written before files go back there and
    /// removed afterwards: found at a start, the exit was cut off (or the layout is an older one).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReturningFiles { get; set; }

    // ---- which item is in which fence: in one at most ----

    public FenceModel? OwnerOf(string item)
    {
        foreach (var m in Fences) if (m.Items.Contains(item)) return m;
        return null;
    }

    public bool IsFenced(string item) => OwnerOf(item) is not null;

    [JsonIgnore]
    public IEnumerable<string> AllItems => Fences.SelectMany(m => m.Items);

    /// <summary>Puts items into a fence at a place in its list, and takes them out of every other place.</summary>
    public void Place(IReadOnlyList<string> items, FenceModel fence, int index)
    {
        index = Math.Clamp(index, 0, fence.Items.Count);
        foreach (var item in items)
        {
            if (fence.Items.IndexOf(item) is >= 0 and var old && old < index) index--;
            Release(item);
        }
        foreach (var item in items)
        {
            int before = fence.Items.Count;
            fence.Items.Insert(index, item);
            index += fence.Items.Count - before; // the same item twice in the drop
        }
    }

    public void Release(string item)
    {
        foreach (var m in Fences) m.Items.Remove(item);
    }

    /// <summary>The item goes on under a new path, in its old place. No other entry keeps that path.</summary>
    public bool Rename(string from, string to)
    {
        if (OwnerOf(from) is not { } fence) return false;
        foreach (var m in Fences) if (m != fence) m.Items.Remove(to);
        return fence.Items.Replace(from, to);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LayoutDocument))]
internal sealed partial class LayoutJson : JsonSerializerContext;

/// <summary>
/// Crash-safe persistence: writes go to a temp file followed by an atomic replace, and are
/// debounced so dragging a fence doesn't hammer the disk. The layout before the last save is kept as
/// layout.json.bak, so a damaged file costs one change, not all fences.
/// </summary>
public sealed class LayoutStore
{
    private readonly string _path;
    private readonly int _lockedRetryMs;
    private readonly object _saving = new(); // the crash handler saves from any thread

    /// <param name="lockedRetryMs">How long <see cref="Load"/> waits for another program (a virus scanner) to let go of the file.</param>
    public LayoutStore(string path, int lockedRetryMs = 3_000) => (_path, _lockedRetryMs) = (path, lockedRetryMs);

    public static string DefaultPath =>
        App.AppPaths.File("layout.json");

    /// <summary>The last <see cref="Load"/> had to fall back to layout.json.bak.</summary>
    public bool RecoveredFromBackup { get; private set; }

    private string BackupPath => _path + ".bak";

    // layout.json as this instance last read or wrote it, and whether it is a layout with fences.
    private (long Length, DateTime Written)? _checked;
    private bool _checkedGood;

    /// <exception cref="IOException">The file is there but can't be read: better to fail than to start without the fences.</exception>
    public LayoutDocument Load()
    {
        RecoveredFromBackup = false;
        if (File.Exists(_path))
        {
            var stamp = Stamp(_path);
            var doc = ReadPatiently(_path);
            (_checked, _checkedGood) = (stamp, doc?.Fences.Count > 0);
            if (doc is not null) return doc;
            KeepDamaged();
        }
        // Starting empty would send every stored file back to the desktop, so prefer the last good copy.
        if (File.Exists(BackupPath) && ReadPatiently(BackupPath) is { } backup)
        {
            RecoveredFromBackup = true;
            return backup;
        }
        return new LayoutDocument();
    }

    public void Save(LayoutDocument doc)
    {
        lock (_saving)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tmp = _path + ".tmp";
            using (var s = File.Create(tmp))
            {
                JsonSerializer.Serialize(s, doc, LayoutJson.Default.LayoutDocument);
                // Without this a power cut can leave the renamed file full of zeros.
                s.Flush(flushToDisk: true);
            }
            var stamp = Stamp(tmp);
            // A damaged layout, or one without fences, must never replace a backup that still has some.
            if (CurrentIsGood()) KeepAsBackup();
            File.Move(tmp, _path, overwrite: true);
            (_checked, _checkedGood) = (stamp, doc.Fences.Count > 0);
        }
    }

    /// <summary>Whether layout.json is a layout with fences right now. Only read again if another program changed it.</summary>
    private bool CurrentIsGood()
    {
        try
        {
            if (Stamp(_path) is not { } now) return false;
            if (now != _checked) (_checkedGood, _checked) = (Read(_path)?.Fences.Count > 0, now);
            return _checkedGood;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// layout.json gets a second name, layout.json.bak, and loses the first one when the new layout is
    /// renamed over it. It stays in place until then, and nothing is written to the disk twice.
    /// </summary>
    private void KeepAsBackup()
    {
        try
        {
            string tmp = BackupPath + ".tmp";
            File.Delete(tmp);
            if (!Interop.Native.CreateHardLinkW(tmp, _path, 0)) File.Copy(_path, tmp); // FAT has no hard links
            File.Move(tmp, BackupPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: saving the layout itself matters more.
        }
    }

    /// <summary>For the user, instead of silently overwriting it. Best effort: it must not get in the way of recovering.</summary>
    private void KeepDamaged()
    {
        try { File.Copy(_path, _path + ".corrupt", overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Log.Error("Keeping a copy of the damaged layout failed", e); }
    }

    private static (long Length, DateTime Written)? Stamp(string path) =>
        new FileInfo(path) is { Exists: true } f ? (f.Length, f.LastWriteTimeUtc) : null;

    private LayoutDocument? ReadPatiently(string path)
    {
        long giveUp = Environment.TickCount64 + _lockedRetryMs;
        while (true)
        {
            try { return Read(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && Environment.TickCount64 < giveUp) { Thread.Sleep(50); }
        }
    }

    /// <summary>Null when the content is not a layout. I/O errors propagate.</summary>
    private static LayoutDocument? Read(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var doc = JsonSerializer.Deserialize(s, LayoutJson.Default.LayoutDocument);
            // The deserializer accepts null anywhere, the fences don't.
            return doc?.Fences is { } fences && fences.All(m => m is { Title: not null, Items: { } items } && !items.Contains(null!)) ? doc : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
