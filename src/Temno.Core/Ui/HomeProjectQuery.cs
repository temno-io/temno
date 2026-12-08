namespace Temno.Core.Ui;

public enum HomeProjectSort
{
    LastOpened,
    Name,
    Duration,
    Size,
}

public enum HomeViewMode
{
    Grid,
    List,
}

/// <summary>
/// Pure WinUI-free search and sort projection for the Home project browser.
/// </summary>
public static class HomeProjectQuery
{
    public const string SortOpenedTag = "opened";
    public const string SortNameTag = "name";
    public const string SortDurationTag = "duration";
    public const string SortSizeTag = "size";

    public const string ViewGridTag = "grid";
    public const string ViewListTag = "list";

    public static HomeProjectSort ParseSort(string? tag) => tag?.Trim().ToLowerInvariant() switch
    {
        SortNameTag => HomeProjectSort.Name,
        SortDurationTag => HomeProjectSort.Duration,
        SortSizeTag => HomeProjectSort.Size,
        _ => HomeProjectSort.LastOpened,
    };

    public static string ToTag(HomeProjectSort sort) => sort switch
    {
        HomeProjectSort.Name => SortNameTag,
        HomeProjectSort.Duration => SortDurationTag,
        HomeProjectSort.Size => SortSizeTag,
        _ => SortOpenedTag,
    };

    public static HomeViewMode ParseViewMode(string? tag) =>
        string.Equals(tag?.Trim(), ViewListTag, StringComparison.OrdinalIgnoreCase)
            ? HomeViewMode.List
            : HomeViewMode.Grid;

    public static string ToTag(HomeViewMode mode) =>
        mode == HomeViewMode.List ? ViewListTag : ViewGridTag;

    public static List<T> Apply<T>(
        IEnumerable<T> items,
        string? query,
        HomeProjectSort sort,
        Func<T, string> nameSelector,
        Func<T, string> pathSelector,
        Func<T, DateTimeOffset> lastOpenedSelector,
        Func<T, double> durationSecondsSelector,
        Func<T, long?> sizeBytesSelector)
    {
        ArgumentNullException.ThrowIfNull(items);
        var trimmed = query?.Trim() ?? "";
        var filtered = trimmed.Length == 0
            ? items
            : items.Where(item =>
                nameSelector(item).Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || pathSelector(item).Contains(trimmed, StringComparison.OrdinalIgnoreCase));

        IOrderedEnumerable<T> ordered = sort switch
        {
            HomeProjectSort.Name => filtered
                .OrderBy(nameSelector, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(lastOpenedSelector),
            HomeProjectSort.Duration => filtered
                .OrderByDescending(durationSecondsSelector)
                .ThenBy(nameSelector, StringComparer.OrdinalIgnoreCase),
            HomeProjectSort.Size => filtered
                .OrderByDescending(item => sizeBytesSelector(item) ?? -1L)
                .ThenBy(nameSelector, StringComparer.OrdinalIgnoreCase),
            _ => filtered
                .OrderByDescending(lastOpenedSelector)
                .ThenBy(nameSelector, StringComparer.OrdinalIgnoreCase),
        };

        return ordered.ToList();
    }
}
