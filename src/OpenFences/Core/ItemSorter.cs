using System.Globalization;

namespace OpenFences.Core;

public enum SortMode { Name = 0, Type = 1, Modified = 2 }

public readonly record struct ItemSortKey(string Name, bool IsDirectory, string Extension, DateTime ModifiedUtc);

public static class ItemSorter
{
    /// <summary>
    /// Name: natural (file2 before file10), culture-aware, ignoring case. Type: extension, then name.
    /// Modified: newest first, then name. Stable.
    /// </summary>
    public static List<T> Sort<T>(IEnumerable<T> items, Func<T, ItemSortKey> key, SortMode mode, bool foldersFirst)
    {
        var text = Comparer<string>.Create(static (a, b) =>
            CultureInfo.CurrentCulture.CompareInfo.Compare(a, b, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering));

        var keyed = items.Select(item => (Item: item, Key: key(item))).ToList();
        var ordered = keyed.OrderBy(x => foldersFirst && !x.Key.IsDirectory);
        ordered = mode switch
        {
            // A dot in a folder name isn't a file type.
            SortMode.Type => ordered.ThenBy(x => x.Key.IsDirectory ? "" : x.Key.Extension, text),
            SortMode.Modified => ordered.ThenByDescending(x => x.Key.ModifiedUtc),
            _ => ordered,
        };
        return ordered.ThenBy(x => x.Key.Name, text).Select(x => x.Item).ToList();
    }
}
