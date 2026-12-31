using System.Linq.Expressions;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Read;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.ComputedFilters.Contract;

/// <summary>
///     An order whose key is computed runs in the database, and gives the rows in the order C# gives the keys, on every
///     relational engine. No read here allows client evaluation but the ones that say so.
/// </summary>
public abstract partial class ComputedFilterContract
{
    /// <summary>Whether the database puts a null after every value when it orders by one, ascending.</summary>
    protected virtual bool SortsNullsLast => false;

    /// <summary>How the database orders texts: by their characters' codes, where a column says it compares so.</summary>
    /// <param name="scope">The scope that reads the database.</param>
    /// <param name="texts">The texts to order.</param>
    protected virtual Task<IComparer<string>> TextOrderAsync(IServiceScope scope, IReadOnlyCollection<string> texts) =>
        Task.FromResult<IComparer<string>>(StringComparer.Ordinal);

    private Task<IComparer<string>> TextOrderAsync(IServiceScope scope, ComputedSort sort) =>
        TextOrderAsync(scope, InMemory().Select(sort.InMemory).OfType<string>().Distinct().ToList());

    private bool NullsFirst(bool descending) => SortsNullsLast == descending;

    /// <summary>Every order over the row's own members, and with a referenced row's.</summary>
    public static IEnumerable<ComputedSort> Sorts() => [.. ComputedSortShapes.OwnMembers(), .. ComputedSortShapes.AcrossAReference()];

    [TestCaseSource(nameof(Sorts))]
    public async Task A_computed_order_gives_the_rows_as_LINQ_to_Objects_does(ComputedSort sort)
    {
        using var scope = await ReadingAsync();
        var rows = InMemory();
        Assert.That(rows.Select(sort.InMemory).Distinct().Count(), Is.InRange(2, rows.Count - 1), "a key that is one for every row, or another for each, proves nothing");

        var texts = await TextOrderAsync(scope, sort);
        foreach (var descending in new[] { false, true })
        {
            var read = await Shipments(scope).GetAllAsync(sort.AddTo(new QueryOptions<Shipment>(), descending).ThenBy(x => x.Id));

            var expected = sort.Order(rows, descending, NullsFirst(descending), texts).ThenBy(row => row.Id, StringComparer.Ordinal);
            Assert.That(ComputedSortShapes.Difference(sort.Text + (descending ? ", descending" : ""), read, expected, sort.InMemory), Is.Null);
        }
    }

    [Test]
    public async Task A_computed_order_places_its_nulls_where_it_says([Values] bool descending, [Values(NullsOrder.First, NullsOrder.Last)] NullsOrder nulls)
    {
        using var scope = await ReadingAsync();
        foreach (var sort in Sorts().Where(sort => InMemory().Any(row => sort.InMemory(row) is null)))
        {
            var read = await Shipments(scope).GetAllAsync(sort.AddTo(new QueryOptions<Shipment>(), descending, nulls).ThenBy(x => x.Id));

            var expected = sort.Order(InMemory(), descending, nulls == NullsOrder.First, await TextOrderAsync(scope, sort)).ThenBy(row => row.Id, StringComparer.Ordinal);
            Assert.That(ComputedSortShapes.Difference(sort.Text, read, expected, sort.InMemory), Is.Null);
        }
    }

    [Test]
    public async Task A_window_and_a_page_are_cut_from_the_computed_order()
    {
        using var scope = await ReadingAsync();
        QueryOptions<Shipment> Ordered() => new QueryOptions<Shipment>().OrderByDescending(x => x.Total * x.Quantity).ThenBy(x => x.Code.Length).ThenBy(x => x.Id);
        var expected = InMemory().OrderByDescending(x => x.Total * x.Quantity).ThenBy(x => x.Code.Length).ThenBy(x => x.Id, StringComparer.Ordinal).Select(x => x.Id).ToList();

        var window = await Shipments(scope).GetAllAsync(Ordered().Skip(5).Take(7));
        Assert.That(window.Select(x => x.Id), Is.EqualTo(expected.Skip(5).Take(7)));

        var skipped = await Shipments(scope).GetAllAsync(Ordered().Skip(150));
        Assert.That(skipped.Select(x => x.Id), Is.EqualTo(expected.Skip(150)));

        var page = await Shipments(scope).GetPagedAsync(new PageRequest(3, 10), Ordered().Where(x => x.Quantity > 0));
        var kept = InMemory().Where(x => x.Quantity > 0).OrderByDescending(x => x.Total * x.Quantity).ThenBy(x => x.Code.Length).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
        Assert.That(page.Items.Select(x => x.Id), Is.EqualTo(kept.Skip(20).Take(10).Select(x => x.Id)));
        Assert.That(page.TotalCount, Is.EqualTo(kept.Count));

        var first = await Shipments(scope).GetFirstAsync(Ordered().Where(x => x.Quantity > 0));
        Assert.That(first?.Id, Is.EqualTo(kept[0].Id));

        var mapped = await Shipments(scope).GetMappedAsync(x => x.Id, Ordered().Take(4));
        Assert.That(mapped, Is.EqualTo(expected.Take(4)));
    }

    [Test]
    public async Task A_key_that_reads_nothing_of_the_row_orders_nothing()
    {
        using var scope = await ReadingAsync();
        var none = 1;
        var expected = InMemory().OrderByDescending(x => x.Id, StringComparer.Ordinal).Select(x => x.Id).ToList();

        var read = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().OrderBy(x => 1).ThenByDescending(x => none + 1).ThenByDescending(x => x.Id).ThenBy(x => "same").Take(9));
        Assert.That(read.Select(x => x.Id), Is.EqualTo(expected.Take(9)));

        // Nothing is left to order by, which an engine that pages by an order alone needs.
        Assert.That(await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().OrderBy(x => 1).Take(3)), Has.Exactly(3).Items);
        var customized = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithAfterCustomization(set => set.OrderBy(x => 1).ThenByDescending(x => x.Id).Take(9)));
        Assert.That(customized.Select(x => x.Id), Is.EqualTo(expected.Take(9)));
    }

    [Test]
    public async Task A_cast_that_changes_no_value_and_a_member_order_as_the_column_does()
    {
        using var scope = await ReadingAsync();
        var quote = scope.ServiceProvider.GetRequiredService<SqlDialect>();
        string Order(QueryOptions<Shipment> options)
        {
            var statement = ((IExplainableRepository<Shipment>)Shipments(scope)).Explain(options).Statement;
            return statement[(statement.IndexOf(" ORDER BY ", StringComparison.Ordinal) + 10)..];
        }

        Assert.That(Order(new QueryOptions<Shipment>().OrderBy(x => x.Total)), Is.EqualTo($"{quote.Quote("total")} ASC"));
        Assert.That(Order(new QueryOptions<Shipment>().OrderBy(x => (long)x.Quantity)), Is.EqualTo($"{quote.Quote("quantity")} ASC"));
        Assert.That(Order(new QueryOptions<Shipment>().OrderBy(x => (decimal?)x.Total)), Is.EqualTo($"{quote.Quote("total")} ASC"));
        Assert.That(Order(new QueryOptions<Shipment>().OrderByDescending(x => (int)x.State)), Is.EqualTo($"{quote.Quote("state")} DESC"));
        Assert.That(Order(new QueryOptions<Shipment>().OrderBy(x => x.ShippedAt!.Value)), Is.EqualTo($"{quote.Quote("shipped_at")} ASC"));
    }

    [Test]
    public async Task A_filtered_include_is_ordered_and_cut_by_a_computed_key()
    {
        using var scope = await ReadingAsync();

        var ordered = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Include(x => x.Legs, legs => legs.OrderByDescending(leg => leg.Distance * leg.Distance).ThenBy(leg => leg.Id)));
        var cut = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Include(x => x.Legs, legs => legs.OrderByDescending(leg => leg.Distance * leg.Distance).ThenBy(leg => leg.Id).Take(2)));
        var skipped = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Include(x => x.Legs, legs => legs.OrderBy(leg => leg.CarrierId ?? "z").ThenBy(leg => -leg.Distance).ThenBy(leg => 1).ThenBy(leg => leg.Id).Skip(1)));

        var expected = InMemory().ToDictionary(row => row.Id, row => row.Legs!.OrderByDescending(leg => leg.Distance * leg.Distance).ThenBy(leg => leg.Id, StringComparer.Ordinal).Select(leg => leg.Id).ToList());
        Assert.That(expected.Values.Any(legs => !legs.SequenceEqual(legs.Order(StringComparer.Ordinal))), Is.True, "legs already in the order of their ids prove nothing");
        Assert.Multiple(() =>
        {
            foreach (var row in ordered)
            {
                Assert.That(row.Legs!.Select(leg => leg.Id), Is.EqualTo(expected[row.Id]));
            }

            foreach (var row in cut)
            {
                Assert.That(row.Legs!.Select(leg => leg.Id), Is.EqualTo(expected[row.Id].Take(2)));
            }

            foreach (var row in skipped)
            {
                Assert.That(row.Legs!.Select(leg => leg.Id), Is.EqualTo(InMemory().Single(other => other.Id == row.Id).Legs!
                    .OrderBy(leg => leg.CarrierId ?? "z", StringComparer.Ordinal).ThenBy(leg => -leg.Distance).ThenBy(leg => leg.Id, StringComparer.Ordinal).Skip(1).Select(leg => leg.Id)));
            }
        });
    }

    /// <summary>Customizations whose order is computed, each of them whole in the store.</summary>
    public static IEnumerable<TestCaseData> OrderedCustomizations()
    {
        yield return Of("a filter after a limit", set => set.OrderByDescending(x => x.Total * x.Quantity).ThenBy(x => x.Id).Take(30).Where(x => x.Quantity > 0));
        yield return Of("a part of a date, then a cast", set => set.OrderBy(x => x.PlacedAt.Month).ThenByDescending(x => (int)x.Total).ThenBy(x => x.Id).Skip(10).Take(40));
        yield return Of("the last ones", set => set.OrderBy(x => Math.Abs(x.Total)).ThenBy(x => x.Id).TakeLast(12));
        yield return Of("the other way round", set => set.OrderBy(x => x.Code.Length + x.Quantity).ThenBy(x => x.Id).Reverse());
        yield return Of("a run while a test holds", set => set.OrderBy(x => x.Discount ?? 0).ThenBy(x => x.Id).TakeWhile(x => x.Discount != 3m));
        yield return Of("a referenced row's member computed", set => set.OrderBy(x => x.Carrier!.Name ?? "none").ThenBy(x => x.Id).Take(50));
        yield return Of("a set inside a test", set => set.Where(x => set.OrderByDescending(other => other.Total * other.Quantity).ThenBy(other => other.Id).Take(20).Any(other => other.Id == x.Id)).OrderBy(x => x.Id));

        static TestCaseData Of(string text, Func<IQueryable<Shipment>, IQueryable<Shipment>> customization) => new TestCaseData(customization).SetArgDisplayNames(text);
    }

    [TestCaseSource(nameof(OrderedCustomizations))]
    public async Task A_customizations_computed_order_runs_in_the_store(Func<IQueryable<Shipment>, IQueryable<Shipment>> customization)
    {
        using var scope = await ReadingAsync();
        var options = new QueryOptions<Shipment>().WithAfterCustomization(customization);

        var read = await Shipments(scope).GetAllAsync(options);

        // A missing reference reads as null in the store, where C# would throw.
        var rows = InMemory();
        rows.ForEach(row => row.Carrier ??= new Carrier());
        var expected = customization(rows.OrderBy(row => row.Id, StringComparer.Ordinal).AsQueryable()).Select(row => row.Id).ToList();
        Assert.That(expected, Is.Not.Empty.And.Count.LessThanOrEqualTo(rows.Count));
        Assert.That(read.Select(row => row.Id), Is.EqualTo(expected));
        Assert.That(((IExplainableRepository<Shipment>)Shipments(scope)).Explain(options).ClientEvaluation, Is.False);
    }

    [Test]
    public async Task An_order_no_store_computes_is_refused_by_name_and_runs_behind_the_opt_in()
    {
        using var scope = await ReadingAsync();
        QueryOptions<Shipment> Ranked() => new QueryOptions<Shipment>().OrderByDescending(x => Ranks.Of(x.Code)).ThenBy(x => x.Total * x.Quantity).ThenBy(x => x.Id);
        var expected = InMemory().OrderByDescending(x => Ranks.Of(x.Code)).ThenBy(x => x.Total * x.Quantity).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();

        var refusal = Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetAllAsync(Ranked().Take(2)));
        Assert.That(refusal!.Message, Does.Contain("Of(x.Code)").And.Contain("AllowClientEvaluation"));
        Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetPagedAsync(new PageRequest(1, 5), Ranked()));

        var top = await Shipments(scope).GetAllAsync(Ranked().Skip(1).Take(9).AllowClientEvaluation());
        Assert.That(top.Select(x => x.Id), Is.EqualTo(expected.Skip(1).Take(9).Select(x => x.Id)));

        var page = await Shipments(scope).GetPagedAsync(new PageRequest(2, 10), Ranked().Where(x => x.Quantity > 0).AllowClientEvaluation());
        var kept = expected.Where(x => x.Quantity > 0).ToList();
        Assert.That(page.Items.Select(x => x.Id), Is.EqualTo(kept.Skip(10).Take(10).Select(x => x.Id)));
        Assert.That(page.TotalCount, Is.EqualTo(kept.Count));

        // An order changes no count, and what is not ordered needs no opt-in.
        Assert.That(await Shipments(scope).CountAsync(Ranked()), Is.EqualTo(expected.Count));

        var plan = ((IExplainableRepository<Shipment>)Shipments(scope)).Explain(Ranked().AllowClientEvaluation());
        Assert.That(plan.ClientEvaluation, Is.True);
    }

    [Test]
    public async Task A_key_drawn_anew_for_each_row_is_refused_and_not_left_out()
    {
        using var scope = await ReadingAsync();

        var refusal = Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().OrderBy(x => Guid.NewGuid())));

        Assert.That(refusal!.Message, Does.Contain("NewGuid"));
        var drawn = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().OrderBy(x => Guid.NewGuid()).AllowClientEvaluation());
        Assert.That(drawn.Select(x => x.Id), Is.EquivalentTo(InMemory().Select(x => x.Id)).And.Not.EqualTo(InMemory().Select(x => x.Id)));
    }

    [Test]
    public async Task Explain_says_what_a_computed_order_costs()
    {
        using var scope = await ReadingAsync();
        var repository = (IExplainableRepository<Shipment>)Shipments(scope);

        var computed = repository.Explain(new QueryOptions<Shipment>().OrderBy(x => x.Total * x.Quantity));
        var plain = repository.Explain(new QueryOptions<Shipment>().OrderBy(x => x.Total));

        Assert.That(computed.Notes, Has.Some.Contains("computed").And.Some.Contains("index"));
        Assert.That(computed.ClientEvaluation, Is.False);
        Assert.That(plain.Notes, Has.None.Contains("computed"));
    }

    private static class Ranks
    {
        public static int Of(string code) => code switch { "o1" => 3, "x-2" => 5, _ => 1 };
    }
}
