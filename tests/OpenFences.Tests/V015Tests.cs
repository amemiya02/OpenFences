using System.Xml.Linq;
using OpenFences.App;
using OpenFences.Rendering;
using OpenFences.Shell;

namespace OpenFences.Tests;

public sealed class IconCacheTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "OpenFencesTests-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Picture? Find(string path, string item, int size) =>
        IconCache.Load(path).Find(item, ItemFacts.Read(item).Stamp).Where(i => i.Size == size).Select(i => i.Px).SingleOrDefault();

    private static Picture Px(byte v) => new(2, 2, Enumerable.Repeat(v, 16).ToArray());

    [Fact]
    public void RoundTrip_ReturnsTheSavedPixels()
    {
        string item = Path.Combine(_dir, "a.lnk");
        File.WriteAllText(item, "x");
        string path = Path.Combine(_dir, "iconcache.bin");
        IconCache.Save(path, [new CachedIcon(item, 48, Px(7))]);
        var got = Find(path, item, 48);
        Assert.NotNull(got);
        Assert.Equal(Px(7).Bgra, got.Bgra);
        Assert.Null(Find(path, item, 32)); // other size: not cached
    }

    [Fact]
    public void ChangedFile_InvalidatesItsEntry()
    {
        string item = Path.Combine(_dir, "a.lnk");
        File.WriteAllText(item, "x");
        string path = Path.Combine(_dir, "iconcache.bin");
        IconCache.Save(path, [new CachedIcon(item, 48, Px(7))]);
        File.WriteAllText(item, "a different, longer shortcut");
        Assert.Null(Find(path, item, 48));
    }

    [Fact]
    public void VirtualItems_AreCachedByName()
    {
        const string thisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
        string path = Path.Combine(_dir, "iconcache.bin");
        IconCache.Save(path, [new CachedIcon(thisPc, 48, Px(3))]);
        Assert.NotNull(Find(path, thisPc, 48));
    }

    [Fact]
    public void CorruptOrMissingFile_IsAnEmptyCache()
    {
        string path = Path.Combine(_dir, "iconcache.bin");
        Assert.Empty(IconCache.Load(path).Find("x", 0));
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7]);
        Assert.Empty(IconCache.Load(path).Find("x", 0));
        File.WriteAllBytes(path, BitConverter.GetBytes(0x4349464Fu).Concat(BitConverter.GetBytes(1)).Concat(BitConverter.GetBytes(5)).ToArray()); // truncated
        Assert.Empty(IconCache.Load(path).Find("x", 0));
    }
}

public sealed class AutoStartTaskTests
{
    [Fact]
    public void TaskXml_IsValidAndEscapesPaths()
    {
        string xml = AutoStart.TaskXml(@"PC\Tom & Jerry", @"E:\Tools & Apps\OpenFences.exe");
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal(@"E:\Tools & Apps\OpenFences.exe", doc.Descendants(ns + "Command").Single().Value);
        Assert.Equal(@"PC\Tom & Jerry", doc.Descendants(ns + "LogonTrigger").Single().Element(ns + "UserId")!.Value);
        var settings = doc.Descendants(ns + "Settings").Single();
        Assert.Equal("PT0S", settings.Element(ns + "ExecutionTimeLimit")!.Value);   // never stopped after 72 h
        Assert.Equal("4", settings.Element(ns + "Priority")!.Value);                // normal, not below-normal
        Assert.Equal("false", settings.Element(ns + "StopIfGoingOnBatteries")!.Value);
        Assert.Equal("LeastPrivilege", doc.Descendants(ns + "RunLevel").Single().Value);
    }
}

public sealed class AutoStartStateTests
{
    private const string Exe = @"C:\Users\张三\Apps\OpenFences.exe";

    [Fact]
    public void OurTask_IsRecognisedByAnAsciiMarker_EvenForNonAsciiPaths()
    {
        // schtasks prints the XML in the console code page: the path itself may arrive garbled.
        string xml = AutoStart.TaskXml(@"PC\张三", Exe).Replace("张三", "??");
        Assert.Equal((true, true), AutoStart.ParseTask(xml, Exe));
    }

    [Fact]
    public void DisabledTask_IsOursButNotEnabled()
    {
        string xml = AutoStart.TaskXml(@"PC\me", Exe).Replace("<Enabled>true</Enabled>", "<Enabled>false</Enabled>");
        Assert.Equal((true, false), AutoStart.ParseTask(xml, Exe));
    }

    [Fact]
    public void TaskOfAnotherInstall_IsNotOurs()
    {
        string xml = AutoStart.TaskXml(@"PC\me", @"D:\Other\OpenFences.exe");
        Assert.Equal((false, false), AutoStart.ParseTask(xml, Exe));
    }

    [Fact]
    public void Marker_IsCaseInsensitiveAndAscii()
    {
        Assert.Equal(AutoStart.Marker(Exe), AutoStart.Marker(Exe.ToLowerInvariant()));
        Assert.All(AutoStart.Marker(Exe), c => Assert.True(c < 128));
    }
}

public sealed class IconCacheCorruptionTests
{
    [Fact]
    public void BadStringLength_IsAnEmptyCacheAndTheFileIsRemoved()
    {
        string path = Path.Combine(Path.GetTempPath(), "OpenFencesTests-" + Guid.NewGuid().ToString("N") + ".bin");
        // magic, version, 1 entry, then a 7-bit length prefix that never terminates (FormatException).
        var bytes = BitConverter.GetBytes(0x4349464Fu).Concat(BitConverter.GetBytes(1)).Concat(BitConverter.GetBytes(1))
            .Concat(Enumerable.Repeat((byte)0xFF, 8)).ToArray();
        File.WriteAllBytes(path, bytes);
        Assert.Empty(IconCache.Load(path).Find("x", 0));
        Assert.False(File.Exists(path));
    }
}
