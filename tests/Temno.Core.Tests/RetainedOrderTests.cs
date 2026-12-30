using Temno.Core.Ui;
using Xunit;

namespace Temno.Core.Tests;

public sealed class RetainedOrderTests
{
    private sealed class Item(string name)
    {
        public override string ToString() => name;
    }

    private static readonly Dictionary<char, Item> Items = "abcdefghijklmnopqrstuvwxyz".ToDictionary(c => c, c => new Item(c.ToString()));

    private static List<Item> Of(string names) => names.Select(c => Items[c]).ToList();

    private static string Apply(string current, string wanted, out RetainedOrder plan)
    {
        var live = Of(current);
        var target = Of(wanted);
        plan = RetainedOrder.Plan(live, target);
        foreach (var index in plan.RemoveAt) live.RemoveAt(index);
        foreach (var index in plan.InsertAt) live.Insert(index, target[index]);
        return string.Concat(live);
    }

    [Fact]
    public void SameOrder_PlansNothing()
    {
        Assert.Equal("abcd", Apply("abcd", "abcd", out var plan));
        Assert.True(plan.IsEmpty);
        Assert.Same(RetainedOrder.Unchanged, plan);
        Assert.True(RetainedOrder.Plan(Of(""), Of("")).IsEmpty);
    }

    [Theory]
    [InlineData("abcdef", "cdefgh", 2, 2)]   // scroll right: two leave, two arrive
    [InlineData("cdefgh", "abcdef", 2, 2)]   // scroll left
    [InlineData("", "abc", 0, 3)]
    [InlineData("abc", "", 3, 0)]
    [InlineData("abcdefgh", "bcdefgha", 1, 1)]   // first item moved to the end touches only itself
    [InlineData("abcdefgh", "habcdefg", 1, 1)]
    [InlineData("abcdefgh", "abfcdegh", 1, 1)]
    [InlineData("abc", "xyz", 3, 3)]
    [InlineData("abcde", "edcba", 4, 4)]
    public void Plan_ReachesTheWantedOrderWithTheFewestEdits(string current, string wanted, int removes, int inserts)
    {
        Assert.Equal(wanted, Apply(current, wanted, out var plan));
        Assert.Equal(removes, plan.RemoveAt.Count);
        Assert.Equal(inserts, plan.InsertAt.Count);
    }

    [Fact]
    public void Plan_HoldsForRandomOrders()
    {
        var random = new Random(501);
        for (var round = 0; round < 2000; round++)
        {
            string Draw() => string.Concat(Items.Keys.OrderBy(_ => random.Next()).Take(random.Next(0, 14)));
            var current = Draw();
            var wanted = Draw();
            Assert.Equal(wanted, Apply(current, wanted, out var plan));
            Assert.Equal(current.Except(wanted).Count() + plan.InsertAt.Count - wanted.Except(current).Count(), plan.RemoveAt.Count);
        }
    }

    [Fact]
    public void Plan_RefusesADuplicate()
        => Assert.Throws<ArgumentException>(() => RetainedOrder.Plan(Of("ab"), Of("aba")));
}
