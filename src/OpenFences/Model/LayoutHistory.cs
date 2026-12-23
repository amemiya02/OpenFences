namespace OpenFences.Model;

/// <summary>
/// What the user can take back: which items were in which fence, in which order, before an action, and the
/// fence it removed. Files that have moved since are followed. Only for this session. UI thread.
/// </summary>
public sealed class LayoutHistory(LayoutDocument doc)
{
    private const int MaxSteps = 30;

    /// <param name="Before">All fences and their items before the action.</param>
    /// <param name="Added">Items that weren't in any fence before.</param>
    private sealed record Step(string Label, List<(FenceModel Fence, ItemList Items)> Before)
    {
        public ItemList Added { get; } = [];
    }

    private readonly List<Step> _steps = [];
    private Step? _running;

    /// <summary>Names the action that <see cref="Undo"/> takes back; null = there is none.</summary>
    public string? Next => _steps.Count > 0 ? _steps[^1].Label : null;

    /// <summary>
    /// The user has done something since that isn't recorded, such as deleting a file: "undo" without saying
    /// what would take back the wrong thing.
    /// </summary>
    public bool IsStale { get; private set; }

    public void MarkStale() => IsStale = true;

    /// <summary>Runs an action that changes which items are in which fence.</summary>
    public void Record(string label, Action action)
    {
        if (_running is not null) { action(); return; } // part of a larger one
        var step = _running = new Step(label, doc.Fences.ConvertAll(f => (f, new ItemList(f.Items))));
        try { action(); }
        finally { _running = null; }
        foreach (var item in doc.AllItems)
            if (!step.Before.Exists(b => b.Items.Contains(item))) step.Added.Add(item);
        bool same = step.Added.Count == 0 && step.Before.TrueForAll(b => doc.Fences.Contains(b.Fence) && b.Items.SequenceEqual(b.Fence.Items));
        if (same) return;
        _steps.Add(step);
        IsStale = false;
        if (_steps.Count > MaxSteps) _steps.RemoveAt(0);
    }

    /// <summary>A file has another path now, so that is where it is taken back from.</summary>
    public void Renamed(string from, string to)
    {
        foreach (var step in _running is null ? _steps : [.. _steps, _running])
        {
            foreach (var (_, items) in step.Before) items.Replace(from, to);
            step.Added.Replace(from, to);
        }
    }

    /// <summary>
    /// Takes the last action back. What got into a fence by other means since then stays there, after the
    /// others.
    /// </summary>
    /// <param name="exists">Whether an item can be shown: those that are gone don't come back.</param>
    /// <param name="release">Takes items out of their fences and puts them back on the desktop.</param>
    public void Undo(Func<string, bool> exists, Action<IReadOnlyList<string>> release)
    {
        if (_steps.Count == 0 || _running is not null) return;
        var step = _steps[^1];
        _steps.RemoveAt(_steps.Count - 1);
        var added = step.Added.Where(doc.IsFenced).ToList();
        if (added.Count > 0) release(added);
        for (int i = 0; i < step.Before.Count; i++)
        {
            var (fence, before) = step.Before[i];
            if (!doc.Fences.Contains(fence)) doc.Fences.Insert(Math.Min(i, doc.Fences.Count), fence);
            doc.Place(before.Where(p => fence.Items.Contains(p) || exists(p)).ToList(), fence, 0);
        }
    }
}
