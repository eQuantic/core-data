using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Azure.Cosmos;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>
///     A filter that computes runs in Cosmos DB, and answers as C# does, whether a member without a value is null in the
///     document or not in it.
/// </summary>
[TestFixture]
public sealed class CosmosComputedFilterTests : CosmosIntegrationTest
{
    private static readonly Dictionary<bool, string> Read = [];

    private IAsyncRepository<Shipment, string> Shipments => Resolve<IAsyncRepository<Shipment, string>>();

    private async Task SeedAsync(string partition, bool absent)
    {
        await WriteAsync(CosmosTestServer.CarriersContainer, partition, absent, ComputedFilterShapes.Carriers());
        await WriteAsync(CosmosTestServer.LegsContainer, partition, absent, ComputedFilterShapes.Legs());
        await WriteAsync(CosmosTestServer.ShipmentsContainer, partition, absent, ComputedFilterShapes.Rows());
    }

    /// <summary>Writes the rows as the provider's serializer does, a member without a value as null or not at all.</summary>
    private async Task WriteAsync<T>(string container, string partition, bool absent, IEnumerable<T> rows)
    {
        var options = CosmosEntitySerializer.BuildOptions();
        var removed = 0;
        var kept = 0;
        await Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (row, cancellationToken) =>
        {
            var document = JsonSerializer.SerializeToNode(row, options)!.AsObject();
            document["category"] = partition;
            foreach (var member in document.Where(member => member.Value is null).Select(member => member.Key).ToList())
            {
                Interlocked.Increment(ref kept);
                if (absent)
                {
                    document.Remove(member);
                    Interlocked.Increment(ref removed);
                }
            }

            using var content = new MemoryStream(Encoding.UTF8.GetBytes(document.ToJsonString()));
            using var response = await Database.GetContainer(container).CreateItemStreamAsync(content, new PartitionKey(partition), cancellationToken: cancellationToken);
            response.EnsureSuccessStatusCode();
        });
        if (typeof(T) == typeof(Shipment))
        {
            Assert.That(kept, Is.GreaterThan(0), "the serializer writes a member without a value as null");
            Assert.That(removed, Is.EqualTo(absent ? kept : 0));
        }
    }

    /// <summary>The partition the reads share, which no test writes to.</summary>
    private async Task<string> ReadingAsync(bool absent)
    {
        if (!Read.TryGetValue(absent, out var partition))
        {
            await SeedAsync(Partition, absent);
            Read[absent] = partition = Partition;
        }

        return partition;
    }

    /// <summary>Every shape Cosmos DB takes: a relation is read by its keys first, so its documents are tested against values only.</summary>
    public static IEnumerable<ComputedCase> Shapes() =>
    [
        .. ComputedFilterShapes.Numbers(), .. ComputedFilterShapes.Mathematics(), .. ComputedFilterShapes.Texts(), .. ComputedFilterShapes.Dated(),
        .. ComputedFilterShapes.AcrossAReference().Where(shape => shape.Text == "a reference's member computed"),
    ];

    private static Expression<Func<Shipment, bool>> Within(string partition, Expression<Func<Shipment, bool>> filter)
    {
        Expression<Func<Shipment, bool>> within = x => x.Category == partition;
        var category = new Parameter(within.Parameters[0], filter.Parameters[0]).Visit(within.Body);
        return Expression.Lambda<Func<Shipment, bool>>(Expression.AndAlso(category, filter.Body), filter.Parameters);
    }

    private sealed class Parameter(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    [Test]
    public async Task A_computed_filter_answers_as_LINQ_to_Objects_does([ValueSource(nameof(Shapes))] ComputedCase computed, [Values] bool absent)
    {
        var partition = await ReadingAsync(absent);
        var rows = ComputedFilterShapes.Related();
        foreach (var filter in new[] { computed, computed.Negated() })
        {
            var found = await Shipments.GetFilteredAsync(filter.Filter, new QueryOptions<Shipment>().Where(x => x.Category == partition));
            Assert.That(ComputedFilterShapes.Difference(filter.Text, found.Select(row => row.Id), rows.Where(filter.InMemory)), Is.Null);
        }
    }

    [Test]
    public async Task Any_combination_of_computed_filters_answers_as_LINQ_to_Objects_does([Values] bool absent)
    {
        var partition = await ReadingAsync(absent);
        var rows = ComputedFilterShapes.Related();
        var wrong = new List<string>();
        foreach (var drawn in ComputedFilterShapes.Drawn(Shapes().ToList(), 150))
        {
            var found = await Shipments.GetFilteredAsync(drawn.Filter, new QueryOptions<Shipment>().Where(x => x.Category == partition));
            if (ComputedFilterShapes.Difference(drawn.Text, found.Select(row => row.Id), rows.Where(drawn.InMemory)) is { } difference)
            {
                wrong.Add(difference);
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of 150 differ:\n{string.Join("\n", wrong.Take(5))}");
    }

    [Test]
    public async Task A_related_document_beside_the_entity_s_own_members_is_refused()
    {
        await ReadingAsync(absent: false);
        foreach (var computed in ComputedFilterShapes.AcrossAReference().Where(shape => shape.Text != "a reference's member computed"))
        {
            var refusal = Assert.CatchAsync<NotSupportedException>(() => Shipments.GetFilteredAsync(computed.Filter), computed.Text);
            Assert.That(refusal!.Message, Does.Contain("entity's own members").Or.Contain("another set"), computed.Text);
        }
    }

    /// <summary>One shape of each kind: a write by a filter renders it as a read does, and an update's as each patch's condition too.</summary>
    public static IEnumerable<ComputedCase> Written() => Shapes().Where(shape => shape.Text
        is "two dates" or "a product" or "a cast of a decimal" or "Trim" or "Year of two members" or "Math.Round to 2" or "Year in a list");

    [TestCaseSource(nameof(Written))]
    public async Task An_update_and_a_delete_by_a_computed_filter_write_the_rows_CSharp_answers(ComputedCase computed)
    {
        var partition = Partition;
        await SeedAsync(partition, absent: false);
        var expected = ComputedFilterShapes.Related().Where(computed.InMemory).ToList();
        var filter = Within(partition, computed.Filter);

        Assert.That(await Shipments.UpdateManyAsync(filter, x => new Shipment { Marked = true }), Is.EqualTo(expected.Count));
        var marked = await Shipments.GetFilteredAsync(x => x.Category == partition && x.Marked);
        Assert.That(ComputedFilterShapes.Difference(computed.Text, marked.Select(row => row.Id), expected), Is.Null);

        Assert.That(await Shipments.DeleteManyAsync(filter), Is.EqualTo(expected.Count));
        Assert.That(await Shipments.CountAsync(new QueryOptions<Shipment>().Where(x => x.Category == partition)),
            Is.EqualTo(ComputedFilterShapes.Rows().Count - expected.Count));
    }
}
