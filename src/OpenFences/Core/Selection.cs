namespace OpenFences.Core;

/// <summary>
/// Which items of a fence are selected and which one has the keyboard focus, with Explorer's rules for clicks,
/// keys and the selection rectangle.
/// </summary>
public sealed class Selection
{
    private IReadOnlyList<string> _items = [];
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _outsideBand;
    private int _anchor = -1;
    /// <summary>What <see cref="Click"/> still has to do with the pressed item.</summary>
    private bool _undecided, _toggles;

    /// <summary>Index of the item that keys apply to, or -1.</summary>
    public int Focus { get; private set; } = -1;
    public int Count => _selected.Count;
    public bool Contains(string item) => _selected.Contains(item);

    /// <summary>
    /// The fence shows these items now. Selection and focus stay on the same items: a portal sorts itself
    /// again at any time, and F2 must not rename another file then.
    /// </summary>
    public void Show(IReadOnlyList<string> items)
    {
        int Follow(int index) => index >= 0 && index < _items.Count ? IndexOf(items, _items[index]) : -1;
        int focus = Follow(Focus);
        Focus = focus >= 0 ? focus : Math.Min(Focus, items.Count - 1); // it is gone: its neighbour takes over
        _anchor = Follow(_anchor);
        _items = items;
        _selected.IntersectWith(items);
        _outsideBand?.IntersectWith(items);
    }

    public static int IndexOf(IReadOnlyList<string> items, string item)
    {
        for (int i = 0; i < items.Count; i++) if (items[i].Equals(item, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    public void Clear() { _selected.Clear(); _outsideBand = null; }
    public void All() => _selected.UnionWith(_items);

    /// <summary>This item and no other.</summary>
    public void Only(int index)
    {
        _selected.Clear();
        _selected.Add(_items[index]);
        Focus = _anchor = index;
    }

    public void Toggle(int index)
    {
        if (!_selected.Remove(_items[index])) _selected.Add(_items[index]);
        Focus = _anchor = index;
    }

    /// <summary>From the item where the selection began to this one.</summary>
    /// <param name="add">Keep what is selected already.</param>
    public void Range(int index, bool add)
    {
        if (!add) _selected.Clear();
        if (_anchor < 0) _anchor = Math.Max(0, Focus);
        for (int i = Math.Min(_anchor, index); i <= Math.Max(_anchor, index) && i < _items.Count; i++) _selected.Add(_items[i]);
        Focus = index;
    }

    /// <summary>
    /// The mouse button goes down on an item. If it is selected, everything stays selected at first, because
    /// this may become a drag (with Ctrl, one that copies). <see cref="Click"/> follows if it doesn't.
    /// </summary>
    public void Press(int index, bool ctrl, bool shift)
    {
        (_undecided, _toggles) = (!shift && Contains(_items[index]), ctrl);
        if (shift) Range(index, add: ctrl);
        else if (_undecided) Focus = _anchor = index;
        else if (ctrl) Toggle(index);
        else Only(index);
    }

    /// <summary>The button is up again over the pressed item, and it was no drag.</summary>
    public void Click(int index)
    {
        if (!_undecided) return;
        _undecided = false;
        if (_toggles) Toggle(index);
        else Only(index);
    }

    /// <summary>A key moves the focus. With Ctrl alone the selection stays as it is.</summary>
    public void MoveTo(int index, bool ctrl, bool shift)
    {
        if (shift) Range(index, add: ctrl);
        else if (ctrl) Focus = index;
        else Only(index);
    }

    /// <param name="keep">Ctrl or Shift: what is selected already stays, and items in the rectangle change sides.</param>
    public void BeginBand(bool keep)
    {
        if (!keep) _selected.Clear();
        _outsideBand = new HashSet<string>(_selected, StringComparer.OrdinalIgnoreCase);
        _anchor = -1;
    }

    public void Band(IEnumerable<int> inside)
    {
        if (_outsideBand is null) return;
        _selected.Clear();
        _selected.UnionWith(_outsideBand);
        foreach (int i in inside)
        {
            if (!_selected.Remove(_items[i])) _selected.Add(_items[i]);
            Focus = i;
        }
    }

    public void EndBand() => _outsideBand = null;
}

/// <summary>Turns wheel movements into whole steps. Precise wheels and touchpads report small parts of one.</summary>
public struct WheelSteps
{
    private const int Step = 120; // WHEEL_DELTA
    private int _rest;

    public int Add(int delta)
    {
        if (Math.Sign(delta) == -Math.Sign(_rest)) _rest = 0; // the other way: starts afresh
        _rest += delta;
        int steps = _rest / Step;
        _rest -= steps * Step;
        return steps;
    }
}
