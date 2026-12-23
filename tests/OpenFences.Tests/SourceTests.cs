using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace OpenFences.Tests;

/// <summary>Rules for the source code that the compiler doesn't check. Each of them was broken more than once.</summary>
public partial class SourceTests
{
    private static string SourceDir([CallerFilePath] string testFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "..", "src"));

    /// <summary>File name and code without comment lines of everything in src.</summary>
    internal static List<(string File, string Code)> Files()
    {
        char sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(SourceDir(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}"))
            .Select(f => (Path.GetFileName(f), Comment().Replace(File.ReadAllText(f).ReplaceLineEndings("\n"), ""))).ToList();
    }

    [GeneratedRegex(@"(?<=^|\s)//[^\n]*")] private static partial Regex Comment();
    [GeneratedRegex(@"\w+")] private static partial Regex Word();
    // Fields of structs are left out: Windows wants them, used or not.
    [GeneratedRegex(@"^ +(?![^\n]*\boverride\b)(?:\[[^\]\n]*\] *)*(?:(?:public|internal|private|protected|static|unsafe|partial|async|sealed|virtual|abstract) +)+[\w<>?,\[\]*.() ]+? \**(\w+) *(?:<\w+>)?\(", RegexOptions.Multiline)]
    private static partial Regex Method();
    [GeneratedRegex(@"\b(?:const|static readonly) +[\w<>?,\[\]*. ]+?((?: +\w+ *=[^;=]*?,?)+);")] private static partial Regex Constants();
    [GeneratedRegex(@"(?:^|,)\s*(\w+)\s*=")] private static partial Regex Name();
    [GeneratedRegex(@"new Color4\(\s*[\d.]|(?:Vortice\.Mathematics\.)?Colors\.\w")] private static partial Regex FixedColour();

    [Fact]
    public void Nothing_is_declared_that_the_app_does_not_use()
    {
        var files = Files();
        var uses = files.SelectMany(f => Word().Matches(f.Code)).CountBy(m => m.Value).ToDictionary();
        var unused = files.SelectMany(f => Method().Matches(f.Code).Select(m => m.Groups[1].Value)
                .Concat(Constants().Matches(f.Code).SelectMany(m => Name().Matches(m.Groups[1].Value)).Select(m => m.Groups[1].Value))
                .Where(name => uses[name] == 1 && name != "Main").Select(name => $"{f.File}: {name}")).Distinct().ToList();
        Assert.True(unused.Count == 0, "Remove these, with what only they need:\n" + string.Join('\n', unused));
    }

    [Fact]
    public void Colours_come_from_the_theme()
    {
        var fixedOnes = Files().Where(f => f.File != "Theme.cs").SelectMany(f => FixedColour().Matches(f.Code).Select(m => $"{f.File}: {m.Value}…")).ToList();
        Assert.True(fixedOnes.Count == 0, "These would ignore dark mode, contrast themes and the accent colour:\n" + string.Join('\n', fixedOnes));
    }
}
