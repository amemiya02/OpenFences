using System.Runtime.CompilerServices;

namespace OpenFences.Tests;

internal static class TestSetup
{
    /// <summary>Tests must never write the real layout or log: isolate AppPaths before anything reads it.</summary>
    [ModuleInitializer]
    internal static void Isolate() =>
        Environment.SetEnvironmentVariable("OPENFENCES_DATA_DIR", Path.Combine(Path.GetTempPath(), "OpenFencesTests-data"));
}
