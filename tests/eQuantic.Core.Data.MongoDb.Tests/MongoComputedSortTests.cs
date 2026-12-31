using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>An order whose key is computed runs in MongoDB, whether a member without a value is null in the document or not in it.</summary>
public sealed partial class MongoComputedFilterTests
{
    private static ComputedSortReads Reads(IServiceScope scope) => new(Shipments(scope), ComputedFilterShapes.Related(),
        filter => filter is null ? new QueryOptions<Shipment>() : new QueryOptions<Shipment>().Where(filter));

    /// <summary>Every order over the document's own members.</summary>
    public static IEnumerable<ComputedSort> Sorts() => ComputedSortShapes.OwnMembers();

    [TestCaseSource(nameof(Sorts))]
    public async Task A_computed_order_gives_the_documents_as_LINQ_to_Objects_does(ComputedSort sort)
    {
        foreach (var absent in new[] { false, true })
        {
            using var scope = await ReadingAsync(absent);
            await Reads(scope).AreOrderedAsync(sort);
        }
    }

    [Test]
    public async Task A_computed_order_places_its_nulls_where_it_says([Values] bool absent, [Values] bool descending,
        [Values(NullsOrder.First, NullsOrder.Last)] NullsOrder nulls)
    {
        using var scope = await ReadingAsync(absent);
        await Reads(scope).PlaceNullsAsync(Sorts(), descending, nulls);
    }

    [Test]
    public async Task A_window_and_a_page_are_cut_from_the_computed_order([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        await Reads(scope).CutTheOrderAsync();
    }

    [Test]
    public async Task A_key_that_reads_nothing_of_the_document_orders_nothing()
    {
        using var scope = await ReadingAsync(absent: false);
        await Reads(scope).OrderByNothingAsync();
    }

    [Test]
    public async Task A_filtered_include_is_ordered_and_cut_by_a_computed_key()
    {
        using var scope = await ReadingAsync(absent: false);
        await Reads(scope).OrderAnIncludeAsync();
    }

    /// <summary>What is no part of the documents ordered, or is computed by the application, and what the refusal names.</summary>
    public static IEnumerable<TestCaseData> UnorderedKeys()
    {
        yield return Of("a method of the application", options => options.OrderBy(x => Rank(x.Code)), "Rank");
        yield return Of("a referenced document's member", options => options.OrderBy(x => x.Carrier!.Name), "Carrier.Name");
        yield return Of("a referenced document's member computed", options => options.OrderBy(x => x.Carrier!.Name!.Length), "Carrier.Name");
        yield return Of("a test of a reference", options => options.OrderBy(x => x.Carrier == null ? 0 : 1), "Carrier");
        yield return Of("a key drawn anew", options => options.OrderBy(x => Guid.NewGuid()), "NewGuid");
        yield return Of("after an order it computes", options => options.OrderBy(x => x.Total * x.Quantity).ThenBy(x => Rank(x.Code)), "Rank");

        static TestCaseData Of(string text, Func<QueryOptions<Shipment>, QueryOptions<Shipment>> order, string named) =>
            new TestCaseData(order, named).SetArgDisplayNames(text);
    }

    [TestCaseSource(nameof(UnorderedKeys))]
    public async Task An_order_MongoDB_does_not_compute_is_refused_by_name(Func<QueryOptions<Shipment>, QueryOptions<Shipment>> order, string named)
    {
        using var scope = await ReadingAsync(absent: false);

        var refusal = Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetAllAsync(order(new QueryOptions<Shipment>()).Take(2)));

        Assert.That(refusal!.Message, Does.Contain(named).And.Contain("MongoDB cannot order by"));
    }

    [Test]
    public async Task Explain_says_what_a_computed_order_costs_and_a_member_sorts_by_itself()
    {
        using var scope = await ReadingAsync(absent: false);
        var repository = (IExplainableRepository<Shipment>)Shipments(scope);

        var computed = repository.Explain(new QueryOptions<Shipment>().OrderBy(x => x.Total * x.Quantity));
        var plain = repository.Explain(new QueryOptions<Shipment>().OrderBy(x => (object)x.Total).ThenBy(x => (long)x.Quantity));

        Assert.That(computed.Notes, Has.Some.Contains("computed").And.Some.Contains("index"));
        Assert.That(computed.ClientEvaluation, Is.False);
        Assert.That(plain.Notes, Has.None.Contains("computed"));
        Assert.That(plain.Statement, Does.Contain("$sort").And.Not.Contain("$addFields").And.Not.Contain("$project"));
    }

    private static int Rank(string code) => code.Length;
}
