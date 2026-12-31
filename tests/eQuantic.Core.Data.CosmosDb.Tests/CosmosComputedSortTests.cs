using System.Linq.Expressions;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>Cosmos DB orders by property paths alone: an order whose key is computed is refused before anything is read.</summary>
public sealed partial class CosmosComputedFilterTests
{
    private ComputedSortReads Reads(string partition, List<Shipment>? rows = null) =>
        new(Shipments, rows ?? ComputedFilterShapes.Related(), filter => InPartition(partition, filter));

    private static QueryOptions<Shipment> InPartition(string partition, Expression<Func<Shipment, bool>>? filter = null) =>
        new QueryOptions<Shipment>().Where(filter is null ? x => x.Category == partition : Within(partition, filter));

    /// <summary>Keys no path is, and what the refusal names.</summary>
    public static IEnumerable<TestCaseData> UnorderedKeys()
    {
        yield return Of("a part of a date", options => options.OrderBy(x => x.PlacedAt.Year), "x.PlacedAt.Year");
        yield return Of("a product", options => options.OrderByDescending(x => x.Total * x.Quantity), "x.Total");
        yield return Of("a text's length", options => options.OrderBy(x => x.Code.Length), "x.Code.Length");
        yield return Of("a cast that drops a fraction", options => options.OrderBy(x => (int)x.Total).ThenBy(x => x.Id), "x.Total");
        yield return Of("a cast to a float before another order", options => options.OrderBy(x => (float)x.Weight).ThenBy(x => x.Id), "x.Weight");
        yield return Of("a default", options => options.OrderBy(x => x.Discount ?? 0), "x.Discount");
        yield return Of("after a member", options => options.OrderBy(x => x.Id).ThenBy(x => -x.Quantity), "x.Quantity");
        yield return Of("nulls placed", options => options.OrderBy(x => x.Discount * 2, NullsOrder.Last), "x.Discount");
        yield return Of("a referenced document's member", options => options.OrderBy(x => x.Carrier!.Name), "Carrier.Name");
        yield return Of("a method of the application", options => options.OrderBy(x => Rank(x.Code)), "Rank");
        yield return Of("a key drawn anew", options => options.OrderBy(x => Guid.NewGuid()), "NewGuid");

        static TestCaseData Of(string text, Func<QueryOptions<Shipment>, QueryOptions<Shipment>> order, string named) =>
            new TestCaseData(order, named).SetArgDisplayNames(text);
    }

    [TestCaseSource(nameof(UnorderedKeys))]
    public async Task A_computed_order_is_refused_by_name_before_any_request(Func<QueryOptions<Shipment>, QueryOptions<Shipment>> order, string named)
    {
        var partition = await ReadingAsync(absent: false);
        CosmosTestServer.Requests.Watch(CosmosTestServer.ShipmentsContainer);
        try
        {
            foreach (var read in new Func<QueryOptions<Shipment>, Task>[]
                     {
                         options => Shipments.GetAllAsync(options), options => Shipments.GetAllAsync(options.Take(2)), options => Shipments.GetFirstAsync(options),
                         options => Shipments.GetPagedAsync(new PageRequest(1, 5), options), options => Shipments.GetMappedAsync(x => x.Id, options),
                         async options => await ((IStreamingReadRepository<Shipment>)Shipments).GetStreamAsync(options).GetAsyncEnumerator().MoveNextAsync(),
                         options => ((IContinuationReadRepository<Shipment>)Shipments).GetPageAsync(5, null, options),
                     })
            {
                var refusal = Assert.CatchAsync<NotSupportedException>(() => read(order(InPartition(partition))));
                Assert.That(refusal!.Message, Does.Contain(named));
            }

            Assert.That(CosmosTestServer.Requests.Peak, Is.Zero, "a request was sent for an order no request can ask for");
            await Shipments.GetAllAsync(InPartition(partition).OrderBy(x => (object)x.Id).Take(1));
            Assert.That(CosmosTestServer.Requests.Peak, Is.GreaterThan(0), "the requests are not counted");
        }
        finally
        {
            CosmosTestServer.Requests.Stop();
        }
    }

    [Test]
    public async Task A_key_that_reads_nothing_of_the_document_orders_nothing() =>
        await Reads(await ReadingAsync(absent: false)).OrderByNothingAsync();

    [Test]
    public async Task A_key_the_application_chooses_is_the_path_it_chose() =>
        await Reads(await ReadingAsync(absent: false)).OrderByWhatTheApplicationChoosesAsync();

    [Test]
    public async Task A_cast_alone_orders_by_what_it_gives() =>
        await Reads(await ReadingAsync(absent: false)).OrderByACastAloneAsync();

    /// <summary>A document holds every number as a double, so the member is what the cast gives and its path orders before another too.</summary>
    [Test]
    public async Task A_cast_to_a_double_is_the_members_path_wherever_it_stands()
    {
        var partition = await ReadingAsync(absent: false);

        var read = await Shipments.GetAllAsync(InPartition(partition).OrderBy(x => (double)x.Total).ThenByDescending(x => (decimal)x.Quantity).ThenBy(x => x.Id));

        var expected = ComputedFilterShapes.Rows().OrderBy(x => x.Total).ThenByDescending(x => x.Quantity).ThenBy(x => x.Id, StringComparer.Ordinal);
        Assert.That(read.Select(x => x.Id), Is.EqualTo(expected.Select(x => x.Id)));
    }

    [Test]
    public async Task A_filtered_include_is_ordered_and_cut_by_a_computed_key([Values] bool absent)
    {
        // An include reads the related rows of every partition: these have ids of their own.
        var partition = $"{Partition}-legs-{absent}";
        await WriteAsync(CosmosTestServer.LegsContainer, partition, absent, ComputedFilterShapes.Legs(partition));
        await WriteAsync(CosmosTestServer.ShipmentsContainer, partition, absent, ComputedFilterShapes.Rows(partition));

        await Reads(partition, ComputedFilterShapes.Related(partition)).OrderAnIncludeAsync();
    }

    [Test]
    public async Task Explain_says_why_a_computed_order_is_refused_and_shows_the_rest_of_the_read()
    {
        var partition = await ReadingAsync(absent: false);

        var plan = ((IExplainableRepository<Shipment>)Shipments).Explain(InPartition(partition, x => x.Quantity > 1).OrderBy(x => x.Total * x.Quantity));

        Assert.That(plan.Notes, Has.Some.Contains("refused").And.Some.Contains("x.Total * "));
        Assert.That(plan.Statement, Does.Contain("WHERE").And.Not.Contain("ORDER BY"));
    }

    private static int Rank(string code) => code.Length;
}
