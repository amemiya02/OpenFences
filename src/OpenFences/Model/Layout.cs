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
    public List<string> Items { get; set; } = [];
    /// <summary>Icon size in logical pixels; 0 = follow the desktop's icon size.</summary>
    public int IconSize { get; set; }
    /// <summary>Background transparency in percent: 0 = solid acrylic, 100 = only icons and labels.</summary>
    public int Transparency { get; set; }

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
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LayoutDocument))]
internal sealed partial class LayoutJson : JsonSerializerContext;

/// <summary>
/// Crash-safe persistence: writes go to a temp file followed by an atomic replace, and are
/// debounced so dragging a fence doesn't hammer the disk.
/// </summary>
public sealed class LayoutStore
{
    private readonly string _path;

    public LayoutStore(string path) => _path = path;

    public static string DefaultPath =>
        App.AppPaths.File("layout.json");

    public LayoutDocument Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                using var s = File.OpenRead(_path);
                return JsonSerializer.Deserialize(s, LayoutJson.Default.LayoutDocument) ?? new LayoutDocument();
            }
        }
        catch (JsonException)
        {
            // Keep the unreadable file for the user instead of silently overwriting it.
            File.Copy(_path, _path + ".corrupt", overwrite: true);
        }
        return new LayoutDocument();
    }

    public void Save(LayoutDocument doc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string tmp = _path + ".tmp";
        using (var s = File.Create(tmp))
            JsonSerializer.Serialize(s, doc, LayoutJson.Default.LayoutDocument);
        File.Move(tmp, _path, overwrite: true);
    }
}
