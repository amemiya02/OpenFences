namespace OpenFences.App;

/// <summary>
/// Where OpenFences keeps its files. OPENFENCES_DATA_DIR redirects everything (layout, log,
/// reports) so test and benchmark runs can never touch a real user's layout.
/// </summary>
public static class AppPaths
{
    public static string DataDir { get; } =
        Environment.GetEnvironmentVariable("OPENFENCES_DATA_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenFences");

    public static string File(string name) => Path.Combine(DataDir, name);
}
