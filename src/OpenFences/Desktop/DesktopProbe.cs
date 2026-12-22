using OpenFences.Core;
using OpenFences.Interop;

namespace OpenFences.Desktop;

/// <summary>
/// Tells the auto-collector whether a new desktop item is still being written. Opens files, so it
/// runs on a worker thread.
/// </summary>
internal sealed class DesktopProbe
{
    public const int MaxNested = 300;

    private readonly Dictionary<string, long> _last = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when the item is gone or hidden.</summary>
    public CollectProbe? Probe(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) return null;
            bool dir = (attributes & FileAttributes.Directory) != 0;
            var files = new List<string>();
            bool tooBig = false;
            long stamp = dir ? FolderStamp(path, (attributes & FileAttributes.ReparsePoint) != 0, files, out tooBig) : FileStamp(new FileInfo(path), files);
            if (tooBig)
            {
                _last.Remove(path);
                return new CollectProbe(dir, stamp, Busy: true, TooBig: true);
            }

            // The exclusive open below could get in the way of the program that is writing the item,
            // so it is only tried once nothing has changed since the previous look.
            bool settling = !_last.TryGetValue(path, out long before) || before != stamp;
            _last[path] = stamp;
            return new CollectProbe(dir, stamp, Busy: !settling && !files.All(Native.CanOpenExclusively));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _last.Remove(path);
            if (ex is FileNotFoundException or DirectoryNotFoundException) return null;
            return new CollectProbe(false, 0, Busy: true); // can't look inside: leave it alone
        }
    }

    /// <summary>
    /// Still being written: changed since the last question (or asked for the first time), or open in a
    /// program. A folder with more than <see cref="MaxNested"/> entries always counts as in use.
    /// </summary>
    public bool IsInUse(string path)
    {
        bool asked = _last.TryGetValue(path, out long before);
        return Probe(path) is { } now && (now.Busy || !asked || now.Stamp != before);
    }

    /// <summary>Drops what is known about items that are no longer candidates.</summary>
    public void Forget(Func<string, bool> gone)
    {
        foreach (var p in _last.Keys.Where(gone).ToList()) _last.Remove(p);
    }

    private static long FileStamp(FileInfo f, List<string> files)
    {
        files.Add(f.FullName);
        return unchecked(f.LastWriteTimeUtc.Ticks * 31 + f.Length);
    }

    /// <summary>A folder's own time doesn't change when something deeper inside does: look at the contents.</summary>
    /// <param name="tooBig">More than <see cref="MaxNested"/> entries: no telling whether the rest is still being written.</param>
    private static long FolderStamp(string path, bool isLink, List<string> files, out bool tooBig)
    {
        tooBig = false;
        long stamp = Directory.GetLastWriteTimeUtc(path).Ticks;
        if (isLink) return stamp; // a junction's target isn't on the desktop
        int left = MaxNested;
        var folders = new Queue<string>([path]);
        while (left > 0 && folders.TryDequeue(out var folder))
            foreach (var e in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }))
            {
                if (left-- <= 0) { tooBig = true; return stamp; }
                stamp = unchecked(stamp * 31 + (e is FileInfo f ? FileStamp(f, files) : e.LastWriteTimeUtc.Ticks));
                if (e is DirectoryInfo && (e.Attributes & FileAttributes.ReparsePoint) == 0) folders.Enqueue(e.FullName);
            }
        tooBig = folders.Count > 0;
        return stamp;
    }
}
