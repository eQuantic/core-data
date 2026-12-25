using System.Linq.Expressions;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Tests;

/// <summary>What a filter evaluated in memory answers over nulls: the same as the stores that compute it themselves.</summary>
[TestFixture]
public sealed class NullPropagationTests
{
    /// <summary>The shapes every store is asked of a row's own members.</summary>
    public static IEnumerable<ComputedCase> Shapes() =>
        [.. ComputedFilterShapes.Numbers(), .. ComputedFilterShapes.Mathematics(), .. ComputedFilterShapes.Texts(), .. ComputedFilterShapes.Dated()];

    [TestCaseSource(nameof(Shapes))]
    public void A_filter_in_memory_answers_as_the_stores_do(ComputedCase computed)
    {
        var rows = ComputedFilterShapes.Related();
        foreach (var filter in new[] { computed, computed.Negated() })
        {
            var found = rows.Where(PredicateNormalizer.CompileResidual<Shipment>(filter.Filter));
            Assert.That(ComputedFilterShapes.Difference(filter.Text, found.Select(row => row.Id), rows.Where(filter.InMemory)), Is.Null);
        }
    }

    [Test]
    public void Any_combination_in_memory_answers_as_the_stores_do()
    {
        var rows = ComputedFilterShapes.Related();
        foreach (var drawn in ComputedFilterShapes.Drawn(Shapes().ToList(), 300))
        {
            var found = rows.Where(PredicateNormalizer.CompileResidual<Shipment>(drawn.Filter));
            Assert.That(ComputedFilterShapes.Difference(drawn.Text, found.Select(row => row.Id), rows.Where(drawn.InMemory)), Is.Null);
        }
    }

    [Test]
    public void What_is_read_off_a_null_is_null_however_deep()
    {
        var unset = new Shipment();

        Assert.That(Holds(x => x.Name!.Trim().Substring(1).ToUpper().Replace("A", "b").Length > 0), Is.False);
        Assert.That(Holds(x => !(x.Name!.Trim().Substring(1).ToUpper().Replace("A", "b").Length > 0)), Is.True);
        Assert.That(Holds(x => x.ShippedAt!.Value.AddDays(1).Date.Year == 2026), Is.False);
        Assert.That(Holds(x => (int)x.Packs! == 0), Is.False, "a cast of a null, which C# throws for");
        Assert.That(Holds(x => (x.Packs!.Value + 1) * 2 != 4), Is.True, "a null is unequal to any number");
        Assert.That(Holds(x => x.Fragile!.Value), Is.False);
        Assert.That(Holds(x => !x.Fragile!.Value), Is.True);
        Assert.That(Holds(x => x.Name!.StartsWith("a") == false), Is.True, "a test of no text is false, not null");
        Assert.That(Holds(x => x.Code.Contains(x.Name!)), Is.False, "no text looked for");
        Assert.That(Holds(x => x.Packs.GetValueOrDefault() == 0), Is.True, "what C# itself reads off a null");
        Assert.That(Holds(x => Doubled(x.Packs!.Value) == 0), Is.False, "a method of the application's is not called without its argument");
        Assert.That(Holds(x => (x.Name + x.Packs) == ""), Is.True, "a null adds nothing to a text");

        Assert.Throws<NullReferenceException>(() => Holds(x => x.Carrier!.Name == null), "a relation nobody loaded is no null");

        bool Holds(Expression<Func<Shipment, bool>> filter) => PredicateNormalizer.CompileResidual<Shipment>(filter)(unset);
    }

    [Test]
    public void A_value_is_computed_once_however_long_the_chain()
    {
        var calls = 0;
        Func<string?, string?> counted = text =>
        {
            calls++;
            return text;
        };
        Expression<Func<string?, string?>> count = text => counted(text);
        var row = Expression.Parameter(typeof(Shipment), "x");
        Expression chain = Expression.Invoke(count, Expression.Property(row, nameof(Shipment.Name)));
        for (var depth = 0; depth < 20; depth++)
        {
            chain = Expression.Call(chain, nameof(string.Trim), null);
        }

        var filter = Expression.Lambda<Func<Shipment, bool>>(Expression.Equal(chain, Expression.Constant("a")), row);

        Assert.That(PredicateNormalizer.CompileResidual<Shipment>(filter)(new Shipment { Name = " a " }), Is.True);
        Assert.That(calls, Is.EqualTo(1));
    }

    private static int Doubled(int value) => value * 2;
}
