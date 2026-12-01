using System.Text.Json;
using OpenFences.App;
using OpenFences.Core;
using OpenFences.Model;

namespace OpenFences.Tests;

public class DropEffectTests
{
    [Theory]
    [InlineData(DropEffects.Copy | DropEffects.Move | DropEffects.Link, DropEffects.Move)] // ordinary file
    [InlineData(DropEffects.Link, DropEffects.Link)]                                      // Recycle Bin, This PC, Network, Control Panel
    [InlineData(DropEffects.Copy | DropEffects.Link, DropEffects.Link)]                   // user's folder
    [InlineData(DropEffects.Copy, DropEffects.Copy)]
    [InlineData(DropEffects.None, DropEffects.None)]
    public void Adoption_accepts_whatever_the_source_allows(uint allowed, uint expected) =>
        Assert.Equal(expected, DropEffects.ForAdoption(allowed));
}

public class ArrivalMatcherTests
{
    private static readonly string[] Before = [@"C:\D\a.txt", @"C:\D\b.txt"];

    [Fact]
    public void Takes_expected_name_when_it_arrives()
    {
        var m = new ArrivalMatcher(Before, [@"C:\D\new.txt"], 1, startedAt: 0);
        Assert.Empty(m.Match(Before, _ => false, now: 10));
        Assert.Equal([@"C:\D\new.txt"], m.Match([.. Before, @"C:\D\new.txt"], _ => false, now: 20));
        Assert.True(m.IsDone(now: 30));
    }

    [Fact]
    public void Takes_expected_name_that_replaced_an_existing_desktop_file()
    {
        var m = new ArrivalMatcher(Before, [@"C:\D\a.txt"], 1, startedAt: 0); // "a.txt" was already on the desktop
        Assert.Empty(m.Match(Before, _ => false, 1_000));   // inside the grace period: a "(2)" copy may still come
        Assert.Equal([@"C:\D\a.txt"], m.Match(Before, _ => false, 3_500));
    }

    [Fact]
    public void Ignores_pre_existing_items_that_were_not_dropped()
    {
        var m = new ArrivalMatcher(Before, [@"C:\D\new.txt"], 1, startedAt: 0);
        Assert.Empty(m.Match(Before, _ => false, 10)); // a.txt / b.txt existed and weren't predicted
    }

    [Fact]
    public void Takes_renamed_copy_when_name_collided()
    {
        // Dropped "a.txt" from elsewhere, user chose "Keep both": the shell created "a (2).txt".
        var m = new ArrivalMatcher(Before, [@"C:\D\a.txt"], 1, startedAt: 0);
        Assert.Equal([@"C:\D\a (2).txt"], m.Match([.. Before, @"C:\D\a (2).txt"], _ => false, 10)); // the new copy, not the old a.txt
        Assert.Empty(m.Match([.. Before, @"C:\D\a (2).txt"], _ => false, 5_000));                    // and the old one never follows
    }

    [Fact]
    public void Never_takes_more_than_were_dropped_and_skips_fenced_items()
    {
        var m = new ArrivalMatcher(Before, [], 1, startedAt: 0);
        var got = m.Match([.. Before, @"C:\D\fenced.lnk", @"C:\D\x.lnk", @"C:\D\y.lnk"], n => n.EndsWith("fenced.lnk"), 10);
        Assert.Single(got);
        Assert.DoesNotContain(@"C:\D\fenced.lnk", got);
    }

    [Fact]
    public void Unknown_count_takes_all_new_items_until_expiry()
    {
        var m = new ArrivalMatcher(Before, [], null, startedAt: 0, timeoutMs: 100);
        Assert.Equal(2, m.Match([.. Before, @"C:\D\1.eml", @"C:\D\2.eml"], _ => false, 10).Count);
        Assert.Empty(m.Match([.. Before, @"C:\D\late.txt"], _ => false, 200));
        Assert.True(m.IsDone(200));
    }
}

public class TransparencyTests
{
    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0, 0)]
    [InlineData(55, 55)]
    [InlineData(140, 100)]
    public void Transparency_is_clamped(int input, int expected) => Assert.Equal(expected, FenceModel.ClampTransparency(input));

    [Fact]
    public void Old_layouts_without_transparency_load_as_solid()
    {
        string dir = Path.Combine(Path.GetTempPath(), "openfences-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "layout.json");
            File.WriteAllText(path, """{ "version": 1, "fences": [ { "title": "Old", "items": [] } ] }""");
            var doc = new LayoutStore(path).Load();
            Assert.Equal(0, doc.Fences[0].Transparency);
            Assert.True(doc.CheckForUpdates);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class UpdaterTests
{
    [Theory]
    [InlineData("v0.1.1", 0, 1, 1)]
    [InlineData("0.2.0", 0, 2, 0)]
    [InlineData("v1.0.0-beta.2", 1, 0, 0)]
    [InlineData("0.1.1+104cb33e", 0, 1, 1)]
    [InlineData("1.2", 1, 2, 0)]
    public void Parses_tags_and_informational_versions(string text, int major, int minor, int build) =>
        Assert.Equal(new Version(major, minor, build), Updater.ParseVersion(text));

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData(null)]
    public void Rejects_non_versions(string? text) => Assert.Null(Updater.ParseVersion(text));

    [Fact]
    public void Newer_is_strictly_greater()
    {
        Assert.True(Updater.IsNewer(new Version(0, 1, 1), new Version(0, 1, 0)));
        Assert.False(Updater.IsNewer(new Version(0, 1, 1), new Version(0, 1, 1)));
        Assert.False(Updater.IsNewer(new Version(0, 1, 0), new Version(0, 2, 0)));
        Assert.True(Updater.IsNewer(new Version(0, 10, 0), new Version(0, 9, 9))); // numeric, not lexical
    }

    [Fact]
    public void Parses_github_release_payload()
    {
        const string json = """
        {
          "tag_name": "v0.1.1",
          "html_url": "https://github.com/amemiya02/OpenFences/releases/tag/v0.1.1",
          "body": "notes",
          "assets": [
            { "name": "OpenFences-v0.1.1-win-x64.zip.sha256", "browser_download_url": "https://x/sha" },
            { "name": "OpenFences-v0.1.1-win-x64.zip", "browser_download_url": "https://x/zip" }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var r = Updater.ParseRelease(doc.RootElement)!;
        Assert.Equal(new Version(0, 1, 1), r.Version);
        Assert.Equal("https://x/zip", r.ZipUrl);
        Assert.Equal("https://x/sha", r.ShaUrl);
        Assert.Equal("notes", r.Notes);
    }
}
