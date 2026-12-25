using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;

namespace eQuantic.Core.Data.Tests;

/// <summary>A sort key that says where the rows without one go, whichever way the sort runs.</summary>
[TestFixture]
public sealed class PlacedKeyTests
{
    [TestCase(NullsOrder.First, false, "-,a,b")]
    [TestCase(NullsOrder.Last, false, "a,b,-")]
    [TestCase(NullsOrder.First, true, "-,b,a")]
    [TestCase(NullsOrder.Last, true, "b,a,-")]
    public void Nulls_go_where_the_placement_says(NullsOrder nulls, bool descending, string expected)
    {
        Expression<Func<string?, string?>> key = text => text;
        var placed = ((Expression<Func<string?, PlacedKey>>)PlacedKey.Selector(key, nulls, descending)).Compile();
        string?[] rows = ["b", null, "a"];

        var sorted = descending ? rows.OrderByDescending(placed) : rows.OrderBy(placed);

        Assert.That(string.Join(",", sorted.Select(row => row ?? "-")), Is.EqualTo(expected));
    }

    [Test]
    public void A_key_without_a_placement_is_left_as_it_is()
    {
        Expression<Func<string?, string?>> key = text => text;

        Assert.That(PlacedKey.Selector(key, NullsOrder.Default, false), Is.SameAs(key));
    }
}
