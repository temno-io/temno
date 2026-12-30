namespace Temno.Core.Ui;

/// <summary>
/// The edits that turn one ordered list of retained items into another. Items that keep their relative
/// order are never touched, so a scroll only adds and removes at the ends and a moved clip costs one
/// remove and one insert. WinUI-free so <c>Temno.Core.Tests</c> can reach it.
/// </summary>
/// <param name="RemoveAt">Indexes into the current list, highest first: apply them in this order.</param>
/// <param name="InsertAt">Indexes into the wanted list, lowest first: insert that item at that index, after every removal.</param>
public sealed record RetainedOrder(IReadOnlyList<int> RemoveAt, IReadOnlyList<int> InsertAt)
{
    public static RetainedOrder Unchanged { get; } = new([], []);

    public bool IsEmpty => RemoveAt.Count == 0 && InsertAt.Count == 0;

    /// <summary>Plans the edits. Each item may appear once per list.</summary>
    public static RetainedOrder Plan<T>(IReadOnlyList<T> current, IReadOnlyList<T> wanted)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(wanted);
        if (SameOrder(current, wanted)) return Unchanged;

        var wantedIndex = new Dictionary<T, int>(wanted.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (!wantedIndex.TryAdd(wanted[i], i))
                throw new ArgumentException("An item appears twice in the wanted order.", nameof(wanted));
        }

        var kept = LongestIncreasing(current, wantedIndex);
        var removeAt = new List<int>();
        for (var i = current.Count - 1; i >= 0; i--)
        {
            if (!wantedIndex.TryGetValue(current[i], out var index) || !kept[index])
                removeAt.Add(i);
        }

        var insertAt = new List<int>();
        for (var i = 0; i < wanted.Count; i++)
        {
            if (!kept[i]) insertAt.Add(i);
        }
        return new RetainedOrder(removeAt, insertAt);
    }

    private static bool SameOrder<T>(IReadOnlyList<T> a, IReadOnlyList<T> b)
        where T : class
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!ReferenceEquals(a[i], b[i])) return false;
        }
        return true;
    }

    /// <summary>Marks, by wanted index, the largest set of current items already in the wanted order.</summary>
    private static bool[] LongestIncreasing<T>(IReadOnlyList<T> current, Dictionary<T, int> wantedIndex)
        where T : class
    {
        var kept = new bool[wantedIndex.Count];
        var previous = new int[wantedIndex.Count];
        var tails = new List<int>();
        foreach (var item in current)
        {
            if (!wantedIndex.TryGetValue(item, out var index)) continue;
            var at = tails.BinarySearch(index);
            if (at >= 0) continue;
            at = ~at;
            previous[index] = at > 0 ? tails[at - 1] : -1;
            if (at == tails.Count) tails.Add(index);
            else tails[at] = index;
        }
        for (var index = tails.Count > 0 ? tails[^1] : -1; index >= 0; index = previous[index])
            kept[index] = true;
        return kept;
    }
}
