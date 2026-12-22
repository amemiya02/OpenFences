using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using OpenFences.App;

namespace OpenFences.Tests;

public class L10nTests
{
    // ---- the table matches the source ---------------------------------------------------

    private static readonly Regex Call = new(@"\bL\.T\(");
    private static readonly Regex LiteralCall = new(@"\bL\.T\(\s*""(?<key>(?:\\.|[^""\\\r\n])*)""(?=\s*[,)])");

    private static string SourceDir([CallerFilePath] string testFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "..", "src"));

    /// <summary>Every key used in src, with the file that uses it, plus calls whose key isn't a literal.</summary>
    private static (Dictionary<string, string> Keys, List<string> NotLiteral) Scan()
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var notLiteral = new List<string>();
        var sep = Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(SourceDir(), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{sep}obj{sep}") || file.Contains($"{sep}bin{sep}")) continue;
            // Comments may mention L.T("…") without being a use.
            string code = string.Join('\n', File.ReadLines(file).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            var literals = LiteralCall.Matches(code);
            foreach (Match m in literals) keys.TryAdd(Regex.Unescape(m.Groups["key"].Value), Path.GetFileName(file));
            if (Call.Count(code) != literals.Count) notLiteral.Add(Path.GetFileName(file));
        }
        return (keys, notLiteral);
    }

    private static string Show(string s) => "\"" + s.Replace("\n", "\\n").Replace("\"", "\\\"") + "\"";

    [Fact]
    public void Every_key_is_a_string_literal() => Assert.Empty(Scan().NotLiteral);

    [Fact]
    public void Every_key_has_a_translation()
    {
        var keys = Scan().Keys;
        Assert.NotEmpty(keys);
        var missing = keys.Where(k => !L.Chinese.ContainsKey(k.Key)).Select(k => $"{k.Value}: {Show(k.Key)}").ToList();
        Assert.True(missing.Count == 0, "No Chinese translation for:\n" + string.Join('\n', missing));
    }

    [Fact]
    public void Every_translation_is_used()
    {
        var keys = Scan().Keys;
        var unused = L.Chinese.Keys.Where(k => !keys.ContainsKey(k)).Select(Show).ToList();
        Assert.True(unused.Count == 0, "Table entries nobody uses:\n" + string.Join('\n', unused));
    }

    [Fact]
    public void Placeholders_match()
    {
        static string Holes(string s) => string.Join(",",
            Regex.Matches(s.Replace("{{", "").Replace("}}", ""), @"\{\d+[^{}]*\}").Select(m => m.Value).Order(StringComparer.Ordinal));
        var wrong = L.Chinese.Where(p => Holes(p.Key) != Holes(p.Value)).Select(p => $"{Show(p.Key)} -> {Show(p.Value)}").ToList();
        Assert.True(wrong.Count == 0, "Different placeholders:\n" + string.Join('\n', wrong));
    }

    // ---- language choice ----------------------------------------------------------------

    [Theory]
    [InlineData(null, "zh-CN", true)]
    [InlineData(null, "zh-TW", true)]
    [InlineData(null, "en-US", false)]
    [InlineData(null, "fr-FR", false)]
    [InlineData("", "zh-CN", true)]
    [InlineData("en", "zh-CN", false)]
    [InlineData("zh-Hans", "en-US", true)]
    public void Setting_overrides_the_Windows_language(string? setting, string windows, bool chinese)
    {
        try
        {
            L.Init(setting, CultureInfo.GetCultureInfo(windows));
            Assert.Equal(chinese, L.IsChinese);
            Assert.Equal(chinese ? "新建栅栏" : "New fence", L.T("New fence"));
        }
        finally { L.Init("en"); } // the language is process-wide
    }

    [Fact]
    public void Unknown_keys_come_back_unchanged()
    {
        try
        {
            L.Init("zh-Hans");
            string unknown = "no such key";
            Assert.Equal(unknown, L.T(unknown));
            Assert.Equal("no such key 7", L.T(unknown + " {0}", 7));
        }
        finally { L.Init("en"); }
    }
}
