using System.Collections;

namespace OpenFences.Model;

/// <summary>
/// The items of a fence in display order. A path is in it at most once, whatever its case, and looking one
/// up doesn't walk the list.
/// </summary>
public sealed class ItemList : ICollection<string>, IReadOnlyList<string>
{
    private readonly List<string> _order = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    public ItemList() { }
    public ItemList(IEnumerable<string> items) { foreach (var item in items) Add(item); }

    public int Count => _order.Count;
    public string this[int index] => _order[index];
    bool ICollection<string>.IsReadOnly => false;

    public bool Contains(string item) => _names.Contains(item);
    public int IndexOf(string item) => Contains(item) ? _order.FindIndex(n => Same(n, item)) : -1;

    public void Add(string item) => Insert(Count, item);

    /// <summary>Does nothing if the item is there already.</summary>
    public void Insert(int index, string item)
    {
        if (_names.Add(item)) _order.Insert(index, item);
    }

    public bool Remove(string item)
    {
        if (!_names.Remove(item)) return false;
        _order.RemoveAt(_order.FindIndex(n => Same(n, item)));
        return true;
    }

    public int RemoveAll(Predicate<string> match)
    {
        int removed = _order.RemoveAll(match);
        if (removed > 0) Reindex();
        return removed;
    }

    /// <summary>The item goes on under a new path, in its old place. Another entry of that path is dropped.</summary>
    public bool Replace(string item, string path)
    {
        if (!Contains(item)) return false;
        if (!Same(item, path)) Remove(path);
        _order[IndexOf(item)] = path;
        _names.Remove(item);
        _names.Add(path);
        return true;
    }

    /// <summary>Puts the items in this order. Must be the same items.</summary>
    public void Reorder(IReadOnlyList<string> order)
    {
        if (order.Count != Count || !_names.SetEquals(order)) throw new ArgumentException("Not the same items.", nameof(order));
        _order.Clear();
        _order.AddRange(order);
    }

    public void Clear() { _order.Clear(); _names.Clear(); }
    public void CopyTo(string[] array, int arrayIndex) => _order.CopyTo(array, arrayIndex);
    /// <summary>For the crash handler: it may run while the UI thread edits the fence.</summary>
    public string[] ToArray() => _order.ToArray();
    public List<string>.Enumerator GetEnumerator() => _order.GetEnumerator();
    IEnumerator<string> IEnumerable<string>.GetEnumerator() => _order.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _order.GetEnumerator();

    private void Reindex() { _names.Clear(); _names.UnionWith(_order); }
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
