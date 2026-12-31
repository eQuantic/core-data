using System.Linq.Expressions;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>CQL orders by clustering columns alone: an order whose key is computed is refused, unless the read opts into sorting here.</summary>
public sealed partial class CassandraComputedFilterTests
{
    private static QueryOptions<Shipment> InPartition(Expression<Func<Shipment, bool>>? filter = null) =>
        new QueryOptions<Shipment>().Where(filter is null ? x => x.Category == Partition : Within(filter));

    private static ComputedSortReads Reads(IServiceScope scope) => new(Shipments(scope), ComputedFilterShapes.Related(Partition),
        filter => InPartition(filter).AllowFiltering().AllowClientEvaluation());

    /// <summary>Every order over the row's own members.</summary>
    public static IEnumerable<ComputedSort> Sorts() => ComputedSortShapes.OwnMembers();

    [TestCaseSource(nameof(Sorts))]
    public async Task Behind_the_opt_in_a_computed_order_gives_the_rows_as_LINQ_to_Objects_does(ComputedSort sort)
    {
        using var scope = await ReadingAsync();
        await Reads(scope).AreOrderedAsync(sort);
    }

    [Test]
    public async Task Behind_the_opt_in_a_computed_order_places_its_nulls_where_it_says([Values] bool descending, [Values(NullsOrder.First, NullsOrder.Last)] NullsOrder nulls)
    {
        using var scope = await ReadingAsync();
        await Reads(scope).PlaceNullsAsync(Sorts(), descending, nulls);
    }

    [Test]
    public async Task Behind_the_opt_in_a_window_and_a_page_are_cut_from_the_computed_order()
    {
        using var scope = await ReadingAsync();
        await Reads(scope).CutTheOrderAsync();
    }

    [Test]
    public async Task A_key_that_reads_nothing_of_the_row_orders_nothing_and_needs_no_opt_in()
    {
        using var scope = await ReadingAsync();
        await (Reads(scope) with { Options = InPartition }).OrderByNothingAsync();

        var customized = await Shipments(scope).GetAllAsync(InPartition().WithAfterCustomization(set => set.OrderBy(x => 1).ThenByDescending(x => x.Id).Take(9)));
        Assert.That(customized.Select(x => x.Id), Is.EqualTo(ComputedFilterShapes.Rows(Partition).OrderByDescending(x => x.Id, StringComparer.Ordinal).Take(9).Select(x => x.Id)));
    }

    [Test]
    public async Task A_key_the_application_chooses_is_the_clustering_column_and_needs_no_opt_in()
    {
        using var scope = await ReadingAsync();
        await (Reads(scope) with { Options = InPartition }).OrderByWhatTheApplicationChoosesAsync();

        var byId = true;
        var customized = await Shipments(scope).GetAllAsync(InPartition().WithAfterCustomization(set => set.OrderByDescending(x => byId ? x.Id : x.Code).Take(9)));
        Assert.That(customized.Select(x => x.Id), Is.EqualTo(ComputedFilterShapes.Rows(Partition).OrderByDescending(x => x.Id, StringComparer.Ordinal).Take(9).Select(x => x.Id)));
    }

    [Test]
    public async Task Behind_the_opt_in_a_cast_alone_orders_by_what_it_gives()
    {
        using var scope = await ReadingAsync();
        await Reads(scope).OrderByACastAloneAsync();
    }

    [Test]
    public async Task A_filtered_include_is_ordered_and_cut_by_a_computed_key()
    {
        using var scope = await ReadingAsync();
        await Reads(scope).OrderAnIncludeAsync();
    }

    /// <summary>Keys CQL does not order by, and what the refusal names.</summary>
    public static IEnumerable<TestCaseData> UnorderedKeys()
    {
        yield return Of("a product", options => options.OrderBy(x => x.Total * x.Quantity), "x.Total");
        yield return Of("a part of a date", options => options.OrderByDescending(x => x.PlacedAt.Year), "x.PlacedAt.Year");
        yield return Of("a clustering column computed", options => options.OrderBy(x => x.Id.Length), "x.Id.Length");
        yield return Of("after the clustering column", options => options.OrderBy(x => x.Id).ThenBy(x => x.Discount ?? 0), "x.Discount");
        yield return Of("a method of the application", options => options.OrderBy(x => Rank(x.Code)), "Rank");
        yield return Of("a key drawn anew", options => options.OrderBy(x => Guid.NewGuid()), "NewGuid");

        static TestCaseData Of(string text, Func<QueryOptions<Shipment>, QueryOptions<Shipment>> order, string named) =>
            new TestCaseData(order, named).SetArgDisplayNames(text);
    }

    [TestCaseSource(nameof(UnorderedKeys))]
    public async Task Without_the_opt_in_a_computed_order_is_refused_by_name(Func<QueryOptions<Shipment>, QueryOptions<Shipment>> order, string named)
    {
        using var scope = await ReadingAsync();

        foreach (var read in new Func<QueryOptions<Shipment>, Task>[]
                 {
                     options => Shipments(scope).GetAllAsync(options), options => Shipments(scope).GetFirstAsync(options),
                     options => Shipments(scope).GetPagedAsync(new PageRequest(1, 5), options), options => Shipments(scope).GetMappedAsync(x => x.Id, options),
                 })
        {
            var refusal = Assert.ThrowsAsync<NotSupportedException>(() => read(order(InPartition())));
            Assert.That(refusal!.Message, Does.Contain(named).And.Contain("AllowClientEvaluation"));
        }

        Assert.That((await Shipments(scope).GetAllAsync(order(InPartition()).AllowClientEvaluation())).Select(x => x.Id),
            Is.EquivalentTo(ComputedFilterShapes.Rows(Partition).Select(x => x.Id)));
        var notes = ((IExplainableRepository<Shipment>)Shipments(scope)).Explain(order(InPartition())).Notes;
        Assert.That(notes, Has.Some.Contains(named).And.Some.Contains("client-side"));
    }

    [Test]
    public async Task A_related_rows_member_is_refused_by_name_with_the_opt_in_too()
    {
        using var scope = await ReadingAsync();

        foreach (var order in new Func<QueryOptions<Shipment>, QueryOptions<Shipment>>[]
                 {
                     options => options.OrderBy(x => x.Carrier!.Name), options => options.OrderBy(x => x.Carrier!.Name!.Length - x.Quantity),
                     options => options.OrderBy(x => x.Quantity).ThenBy(x => x.Carrier!.Name ?? "none"),
                 })
        {
            var refusal = Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetAllAsync(order(InPartition()).AllowClientEvaluation()));
            Assert.That(refusal!.Message, Does.Contain("Carrier.Name"));
        }

        var tested = Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetAllAsync(InPartition().OrderBy(x => x.Legs!.Count).AllowClientEvaluation()));
        Assert.That(tested!.Message, Does.Contain("Legs"));
    }

    [Test]
    public async Task A_clustering_column_under_a_cast_that_changes_nothing_is_ordered_by_CQL()
    {
        using var scope = await ReadingAsync();

        var plan = ((IExplainableRepository<Shipment>)Shipments(scope)).Explain(InPartition().OrderByDescending(x => (object)x.Id).ThenBy(x => 1));

        Assert.That(plan.Statement, Does.EndWith("ORDER BY Id DESC"));
        Assert.That(plan.Notes, Has.None.Contains("client-side"));
    }

    private static int Rank(string code) => code.Length;
}
