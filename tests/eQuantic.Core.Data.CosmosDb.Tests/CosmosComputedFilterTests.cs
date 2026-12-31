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
using Microsoft.Azure.Cosmos.Linq;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>
///     A filter that computes runs in Cosmos DB, and answers as C# does, whether a member without a value is null in the
///     document or not in it.
/// </summary>
[TestFixture]
public sealed partial class CosmosComputedFilterTests : CosmosIntegrationTest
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
            // One test may read both.
            partition = $"{Partition}-{(absent ? "absent" : "null")}";
            await SeedAsync(partition, absent);
            Read[absent] = partition;
        }

        return partition;
    }

    [Test]
    public async Task A_double_no_float_has_is_compared_as_the_float_C_sharp_casts_it_to()
    {
        var partition = $"{Partition}-extremes";
        await WriteAsync(CosmosTestServer.ShipmentsContainer, partition, absent: false, ComputedFilterShapes.Extremes());
        Assert.Multiple(async () =>
        {
            foreach (var filter in ComputedFilterShapes.AskedOfExtremes())
            {
                var found = await Shipments.GetFilteredAsync(Within(partition, filter));
                Assert.That(ComputedFilterShapes.Difference(filter.ToString(), found.Select(row => row.Id), ComputedFilterShapes.Extremes().Where(filter.Compile())), Is.Null);
            }
        });
    }

    /// <summary>The serializer writes a float with its own digits, an increment leaves a double's, and another writer may leave any.</summary>
    [Test]
    public async Task A_float_is_found_by_what_it_reads_as_whatever_digits_the_document_has()
    {
        var partition = $"{Partition}-digits";
        var halfway = ((double)0.1f + MathF.BitIncrement(0.1f)) / 2;
        double?[] held = [0.1, 0.1f, Math.BitDecrement(halfway), Math.BitIncrement(halfway), 0.3, 0.1 + 0.2, 0.3f, 0, 1e-50, 1e-45, 2.5, -2.5, float.MaxValue, float.MinValue, null];
        foreach (var (number, index) in held.Select((number, index) => (number, index)))
        {
            var row = ComputedFilterShapes.Rows()[0];
            (row.Id, row.Draft) = ($"digits{index}", 0.1f);
            var document = JsonSerializer.SerializeToNode(row, CosmosEntitySerializer.BuildOptions())!.AsObject();
            document["category"] = partition;
            document[document.Single(member => string.Equals(member.Key, nameof(Shipment.Keel), StringComparison.OrdinalIgnoreCase)).Key] = number;
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(document.ToJsonString()));
            using var response = await Database.GetContainer(CosmosTestServer.ShipmentsContainer).CreateItemStreamAsync(content, new PartitionKey(partition));
            response.EnsureSuccessStatusCode();
        }

        var rows = (await Shipments.GetFilteredAsync(x => x.Category == partition)).ToList();
        Assert.That(rows.Select(row => row.Keel).Distinct().Count(), Is.EqualTo(10), "several of them read as one float");
        foreach (var value in new[] { 0.1f, MathF.BitIncrement(0.1f), 0.3f, 0f, 2.5f, -2.5f, float.MaxValue, float.MinValue, 7f })
        {
            foreach (var filter in new Expression<Func<Shipment, bool>>[]
                     {
                         x => x.Keel == value, x => x.Keel != value, x => x.Keel > value, x => x.Keel >= value, x => x.Keel < value, x => x.Keel <= value,
                         x => !(x.Keel == value), x => !(x.Keel > value), x => !(x.Keel >= value), x => !(x.Keel < value), x => !(x.Keel <= value),
                         x => new float?[] { value, null }.Contains(x.Keel), x => !new float?[] { value, 2.5f }.Contains(x.Keel), x => x.Keel == x.Draft, x => x.Keel != x.Draft,
                     })
            {
                Assert.That((await Shipments.GetFilteredAsync(Within(partition, filter))).Select(row => row.Id), Is.EquivalentTo(rows.Where(filter.Compile()).Select(row => row.Id)), $"{filter} of {value:R}");
            }
        }

        // A short list is asked for by ranges, and a long one is not; JSON has no NaN, which equals no document's.
        foreach (var length in new[] { 1, 40, 1000, 5000 })
        {
            var tenths = Enumerable.Range(1, length).Select(tenth => (float?)(tenth / 10f)).Append(float.NaN).Append(0f).Append(float.Epsilon).Append(float.PositiveInfinity).ToArray();
            var orNone = tenths.Append(null).ToArray();
            var doubles = Enumerable.Range(1, length).Select(tenth => (double)(tenth / 10f)).Append(double.NaN).ToArray();
            foreach (var filter in new Expression<Func<Shipment, bool>>[]
                     {
                         x => tenths.Contains(x.Keel), x => !tenths.Contains(x.Keel), x => orNone.Contains(x.Keel), x => !orNone.Contains(x.Keel), x => doubles.Contains(x.Draft),
                         x => tenths.Contains(x.Keel * 2f), x => x.Keel * 2f == x.Keel * 3f, x => x.Keel * 2f == float.NegativeInfinity, x => new[] { float.NaN }.Contains(x.Draft), x => new[] { float.PositiveInfinity }.Contains(x.Draft),
                         x => new[] { 0.2, double.PositiveInfinity }.Contains((double)x.Draft * 2), x => new[] { 0.1f, float.PositiveInfinity }.Contains(x.Keel ?? x.Draft),
                     })
            {
                Assert.That((await Shipments.GetFilteredAsync(Within(partition, filter))).Select(row => row.Id),
                    Is.EquivalentTo(rows.Where(filter.Compile()).Select(row => row.Id)), $"{filter} of {length}");
            }
        }

        // Found as nothing, and then as what the increment made of it.
        var none = rows.Count(row => row.Keel == 0f);
        Assert.That(await Shipments.UpdateManyAsync(Within(partition, x => x.Keel == 0f), x => new Shipment { Keel = x.Keel + 0.1f }), Is.EqualTo(none).And.EqualTo(2));
        Assert.That(await Shipments.CountAsync(new QueryOptions<Shipment>().Where(Within(partition, x => x.Keel == 0.1f))), Is.EqualTo(rows.Count(row => row.Keel == 0.1f) + none));
    }

    /// <summary>Every shape Cosmos DB takes: a relation is read by its keys first, so its documents are tested against values only.</summary>
    public static IEnumerable<ComputedCase> Shapes() =>
    [
        .. ComputedFilterShapes.Numbers(), .. ComputedFilterShapes.Mathematics(), .. ComputedFilterShapes.Texts(), .. ComputedFilterShapes.Dated(),
        .. ComputedFilterShapes.AcrossAReference().Where(AgainstValues),
    ];

    private static bool AgainstValues(ComputedCase shape) => shape.Text == "a reference's member computed" || shape.Text.StartsWith("guarded", StringComparison.Ordinal);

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

    /// <summary>A date is compared by its clock here, whatever its kind, beside the member and beside what is computed from it.</summary>
    [Test]
    public async Task A_date_beside_a_computed_one_is_what_it_is_beside_the_member_itself([Values] DateTimeKind kind, [Values] bool absent)
    {
        // A plain x.ShippedAt == null leaves out the documents without the member, so it is asked of those that have it.
        var (partition, whole) = (await ReadingAsync(absent), await ReadingAsync(absent: false));
        foreach (var (text, computed, plain) in ComputedFilterShapes.BesideAValue(kind))
        {
            var expected = (await Shipments.GetFilteredAsync(Within(whole, plain))).ToList();
            Assert.That(expected, Has.Count.InRange(1, ComputedFilterShapes.Rows().Count - 1), $"{text}: what no row, or every row, passes proves nothing");
            Assert.That(ComputedFilterShapes.Difference(text, (await Shipments.GetFilteredAsync(Within(partition, computed))).Select(row => row.Id), expected), Is.Null);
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
        foreach (var computed in ComputedFilterShapes.AcrossAReference().Where(shape => !AgainstValues(shape)))
        {
            var refusal = Assert.CatchAsync<NotSupportedException>(() => Shipments.GetFilteredAsync(computed.Filter), computed.Text);
            Assert.That(refusal!.Message, Does.Contain("entity's own members").Or.Contain("another set"), computed.Text);
        }
    }

    /// <summary>What has no exact form here, each beside a word its refusal says.</summary>
    private static IEnumerable<(Expression<Func<Shipment, bool>> Filter, string Reason)> Inexact() =>
    [
        (x => x.PlacedAt.Millisecond == 0, "Millisecond"),
        (x => !(x.PlacedAt.Millisecond == 0), "Millisecond"),
        (x => (x.ShippedAt!.Value - x.PlacedAt).TotalDays > 1, "TotalDays"),
        (x => x.Name!.IndexOf("o") + (int)x.Total > 3, "the fraction C# drops"),
        (x => x.Quantity / (x.Name!.IndexOf("o") + 2) > 1, "the fraction C# drops"),
        (x => Math.Round(x.Total * x.Name!.IndexOf("o")) == 2, "away from zero"),
        (x => x.Name![0] == 'o', "Substring"),
        (x => x.Name!.Trim().StartsWith(null!), "null"),
        (x => x.Quantity > 100 || !x.Name!.Trim().Contains(null!), "null"),
    ];

    /// <summary>The SDK takes each of these, and answers it wrongly without a word.</summary>
    [Test]
    public async Task What_the_SDK_would_answer_wrongly_is_refused_by_every_read_and_before_any_write()
    {
        var partition = await ReadingAsync(absent: false);
        foreach (var (filter, reason) in Inexact())
        {
            foreach (var run in new Func<Task>[]
                     {
                         () => Shipments.GetFilteredAsync(filter), () => Shipments.CountAsync(new QueryOptions<Shipment>().Where(filter)),
                         () => Shipments.UpdateManyAsync(Within(partition, filter), x => new Shipment { Marked = true }), () => Shipments.DeleteManyAsync(Within(partition, filter)),
                     })
            {
                Assert.That(Assert.CatchAsync<NotSupportedException>(() => run(), filter.ToString())!.Message, Does.Contain(reason), filter.ToString());
            }
        }

        var rows = (await Shipments.GetFilteredAsync(x => x.Category == partition)).ToList();
        Assert.That(rows, Has.Count.EqualTo(ComputedFilterShapes.Rows().Count));
        Assert.That(rows.Any(row => row.Marked), Is.False);
    }

    [Test]
    public async Task What_the_SDK_alone_knows_is_left_to_it()
    {
        var partition = await ReadingAsync(absent: false);
        var rows = ComputedFilterShapes.Related();

        var found = await Shipments.GetFilteredAsync(x => x.Category == partition && x.Name!.IndexOf("o") == 1 && x.Total * 2 > 3);
        Assert.That(ComputedFilterShapes.Difference("IndexOf beside a clause that computes", found.Select(row => row.Id),
            rows.Where(row => row.Name?.IndexOf('o') == 1 && row.Total * 2 > 3)), Is.Null);
        Assert.That(found, Is.Not.Empty);

        var matched = await Shipments.GetFilteredAsync(x => x.Category == partition && x.Name.RegexMatch("^o\\d$"));
        Assert.That(ComputedFilterShapes.Difference("RegexMatch", matched.Select(row => row.Id), rows.Where(row => row.Name == "o1")), Is.Null);
    }

    /// <summary>The application's own query is the SDK's to run, so what this provider would have written out is refused there.</summary>
    [Test]
    public void A_filter_put_on_the_application_s_own_query_is_refused_where_the_SDK_would_answer_it_wrongly()
    {
        var own = Database.GetContainer(CosmosTestServer.ShipmentsContainer).GetItemLinqQueryable<Shipment>();

        foreach (var filter in new Expression<Func<Shipment, bool>>[] { x => x.PlacedAt.Year == 2026, x => (int)x.Total == 10, x => x.Quantity / 2 == 1, x => Math.Round(x.Total) == 2 })
        {
            Assert.That(() => own.ApplyQueryOptions(new QueryOptions<Shipment>().Where(filter)),
                Throws.TypeOf<NotSupportedException>().With.Message.Contain("Read through the repository"), filter.ToString());
        }

        Assert.That(() => own.ApplyQueryOptions(new QueryOptions<Shipment>().Where(x => x.Total * 2 > 3 && x.Name!.ToLower() == "o1")), Throws.Nothing);
        Assert.That(() => own.Where(x => x.PlacedAt.Year == 2026).ApplyQueryOptions(new QueryOptions<Shipment>().Where(x => x.Quantity > 1)), Throws.Nothing,
            "what the application wrote itself is its own");
        var voyages = Database.GetContainer(CosmosTestServer.ContainerName).GetItemLinqQueryable<Voyage>();
        Assert.That(() => voyages.Where(x => x.Via >= Channel.Sms && x.LeftAt.Year == 2026).ApplyQueryOptions(new QueryOptions<Voyage>().Where(x => x.Total > 1)), Throws.Nothing,
            "with an order of labels in it, which this provider writes out");
        Assert.That(() => voyages.ApplyQueryOptions(new QueryOptions<Voyage>().Where(x => x.Via >= Channel.Sms && x.LeftAt.Year == 2026)), Throws.TypeOf<NotSupportedException>());
        Assert.That(ComputedFilterShapes.Rows().AsQueryable().ApplyQueryOptions(new QueryOptions<Shipment>().Where(x => x.PlacedAt.Year == 2026)).Count(),
            Is.GreaterThan(0), "a query in memory computes as C# does");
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
