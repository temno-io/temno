using Temno.Core.Ui;
using Xunit;

namespace Temno.Core.Tests;

public sealed class HomeProjectQueryTests
{
    private sealed record FakeProject(string Name, string Path, DateTimeOffset LastOpened, double Duration, long? SizeBytes);

    private static readonly FakeProject[] Sample =
    [
        new("Zebra", @"C:\Projects\Zebra.temno", new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), 30, 500_000),
        new("Alpha", @"D:\Archive\Alpha.temno", new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero), 120, 50_000),
        new("Beta", @"C:\Projects\Beta.temno", new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero), 60, 2_000_000),
        new("Missing", @"C:\Projects\Missing.temno", new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero), 0, null),
    ];

    private static List<FakeProject> Run(string? query, HomeProjectSort sort) =>
        HomeProjectQuery.Apply(
            Sample,
            query,
            sort,
            p => p.Name,
            p => p.Path,
            p => p.LastOpened,
            p => p.Duration,
            p => p.SizeBytes);

    [Fact]
    public void SortBy_Opened_Name_Duration_And_Size_OrderDeterministically()
    {
        Assert.Equal(["Alpha", "Missing", "Beta", "Zebra"], Run("", HomeProjectSort.LastOpened).Select(p => p.Name));
        Assert.Equal(["Alpha", "Beta", "Missing", "Zebra"], Run("", HomeProjectSort.Name).Select(p => p.Name));
        Assert.Equal(["Alpha", "Beta", "Zebra", "Missing"], Run("", HomeProjectSort.Duration).Select(p => p.Name));
        Assert.Equal(["Beta", "Zebra", "Alpha", "Missing"], Run("", HomeProjectSort.Size).Select(p => p.Name));
    }

    [Fact]
    public void Search_MatchesNameOrPath_CaseInsensitive()
    {
        Assert.Equal(["Alpha"], Run("archive", HomeProjectSort.Name).Select(p => p.Name));
        Assert.Equal(["Beta"], Run("BETA", HomeProjectSort.Name).Select(p => p.Name));
        Assert.Empty(Run("nonexistent", HomeProjectSort.LastOpened));
    }

    [Fact]
    public void ParseAndSerialize_TagsRoundTripWithSafeDefaults()
    {
        Assert.Equal(HomeProjectSort.Size, HomeProjectQuery.ParseSort(HomeProjectQuery.ToTag(HomeProjectSort.Size)));
        Assert.Equal(HomeProjectSort.LastOpened, HomeProjectQuery.ParseSort("unknown"));
        Assert.Equal(HomeViewMode.List, HomeProjectQuery.ParseViewMode(HomeProjectQuery.ToTag(HomeViewMode.List)));
        Assert.Equal(HomeViewMode.Grid, HomeProjectQuery.ParseViewMode(null));
    }
}
