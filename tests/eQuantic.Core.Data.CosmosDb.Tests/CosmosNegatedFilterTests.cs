using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using eQuantic.Core.Data.NegatedFilters.Contract;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>
///     What a negated filter answers over the documents without a value, against the Cosmos DB emulator: whether the member
///     is null or the document does not have it.
/// </summary>
[TestFixture]
public sealed class CosmosNegatedFilterTests : CosmosIntegrationTest
{
    private static readonly Dictionary<bool, string> Read = [];

    private IAsyncRepository<Parcel, string> Parcels => Resolve<IAsyncRepository<Parcel, string>>();

    /// <summary>Writes the rows as documents of a partition, a member without a value as null or not at all.</summary>
    private async Task SeedAsync(string partition, bool absent)
    {
        var rows = NegatedFilterShapes.Rows(partition);
        await WriteAsync(CosmosTestServer.ParcelsContainer, partition, absent, rows.Select(row => new Dictionary<string, object?>
        {
            ["id"] = row.Id,
            ["category"] = row.Category,
            ["name"] = row.Name,
            ["weight"] = row.Weight,
            ["grade"] = row.Grade?.ToString(),
            ["fragile"] = row.Fragile,
            ["alias"] = row.Alias,
            ["kind"] = row.Kind,
            ["code"] = row.Code,
            ["marked"] = false,
        }));
        await WriteAsync(CosmosTestServer.ParcelItemsContainer, partition, absent, rows.SelectMany(row => row.Items!).Select(item => new Dictionary<string, object?>
        {
            ["id"] = item.Id,
            ["category"] = item.Category,
            ["parcelId"] = item.ParcelId,
            ["label"] = item.Label,
            ["count"] = item.Count,
        }));
    }

    private async Task WriteAsync(string container, string partition, bool absent, IEnumerable<Dictionary<string, object?>> documents)
    {
        foreach (var document in documents)
        {
            var members = document.Where(member => !absent || member.Value is not null).ToDictionary();
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(members)));
            using var response = await Database.GetContainer(container).CreateItemStreamAsync(content, new PartitionKey(partition));
            response.EnsureSuccessStatusCode();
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

    /// <summary>Every shape Cosmos DB takes.</summary>
    public static IEnumerable<NegatedCase> Shapes() => [.. NegatedFilterShapes.Everywhere(), .. NegatedFilterShapes.AcrossARelation(), .. NegatedFilterShapes.AgainstAnotherMember()];

    [Test]
    public async Task A_negated_filter_answers_as_LINQ_to_Objects_does([ValueSource(nameof(Shapes))] NegatedCase negated, [Values] bool absent)
    {
        var partition = await ReadingAsync(absent);
        var expected = NegatedFilterShapes.Rows(partition).Where(negated.InMemory).ToList();

        var rows = await Parcels.GetFilteredAsync(negated.Filter, new QueryOptions<Parcel>().Where(x => x.Category == partition));

        Assert.That(NegatedFilterShapes.Difference(negated.Text, rows.Select(row => row.Id), expected), Is.Null);
        Assert.That(await Parcels.CountAsync(new QueryOptions<Parcel>().Where(NegatedFilterShapes.Within(partition, negated.Filter))), Is.EqualTo(expected.Count));
    }

    /// <remarks>
    ///     Each is negated once more: over a member a document does not have, a test that is not negated answers undefined
    ///     as Cosmos DB does, <c>x.Name != v</c> and <c>x.Name == null</c> too.
    /// </remarks>
    [Test]
    public async Task Any_negation_of_any_filter_answers_as_LINQ_to_Objects_does([Values] bool absent)
    {
        var partition = await ReadingAsync(absent);
        var rows = NegatedFilterShapes.Rows(partition);
        var wrong = new List<string>();
        foreach (var negated in NegatedFilterShapes.Drawn(NegatedFilterShapes.Atoms, 150))
        {
            var found = await Parcels.GetFilteredAsync(
                Expression.Lambda<Func<Parcel, bool>>(Expression.Not(negated.Filter.Body), negated.Filter.Parameters),
                new QueryOptions<Parcel>().Where(x => x.Category == partition));
            if (NegatedFilterShapes.Difference($"!({negated.Text})", found.Select(row => row.Id), rows.Where(row => !negated.InMemory(row))) is { } difference)
            {
                wrong.Add(difference);
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of 150 differ:\n{string.Join("\n", wrong.Take(10))}");
    }

    [Test]
    public async Task An_include_that_negates_loads_the_related_documents_without_a_value([Values] bool absent)
    {
        var partition = await ReadingAsync(absent);

        var rows = await Parcels.GetAllAsync(new QueryOptions<Parcel>().Where(x => x.Category == partition)
            .Include(x => x.Items, items => items.Where(i => !(i.Count == 1 && i.Label == "a"))));

        Assert.That(rows.SelectMany(row => row.Items ?? []).Select(item => item.Id), Is.EquivalentTo(
            NegatedFilterShapes.Rows(partition).SelectMany(row => row.Items!).Where(i => !(i.Count == 1 && i.Label == "a")).Select(item => item.Id)));
    }

    /// <summary>A few of the shapes the reads test: the filter of an update is each patch's condition too.</summary>
    public static IEnumerable<NegatedCase> Written() => Shapes().Where(shape => shape.Text
        is "!(a && b)" or "!(a || b)" or "!list.Contains(member)" or "!member.StartsWith(v)" or "!(member > v && b)" or "x.Items.All(a && b)"
        or "!(member equals v ignoring case && b)");

    [Test]
    public async Task A_write_by_a_negated_filter_reaches_the_rows_CSharp_answers([ValueSource(nameof(Written))] NegatedCase negated, [Values] bool absent)
    {
        await SeedAsync(Partition, absent);
        var partition = Partition;
        var expected = NegatedFilterShapes.Rows(partition).Where(negated.InMemory).ToList();
        var filter = NegatedFilterShapes.Within(partition, negated.Filter);

        Assert.That(await Parcels.UpdateManyAsync(filter, x => new Parcel { Marked = true }), Is.EqualTo(expected.Count));
        var marked = await Parcels.GetFilteredAsync(x => x.Category == partition && x.Marked);
        Assert.That(NegatedFilterShapes.Difference(negated.Text, marked.Select(row => row.Id), expected), Is.Null);

        Assert.That(await Parcels.DeleteManyAsync(filter), Is.EqualTo(expected.Count));
        var left = await Parcels.GetFilteredAsync(x => x.Category == partition);
        Assert.That(NegatedFilterShapes.Difference($"what {negated.Text} left", left.Select(row => row.Id),
            NegatedFilterShapes.Rows(partition).Where(row => !negated.InMemory(row))), Is.Null);
    }

    /// <remarks>
    ///     The rows without a value alone: the SDK reads <c>x.Weight.Value</c> as a path no document has, so a test through it
    ///     decides nothing for the others, negated or not.
    /// </remarks>
    [Test]
    public async Task A_member_read_through_Value_keeps_the_rows_without_one(
        [ValueSource(typeof(NegatedFilterShapes), nameof(NegatedFilterShapes.ThroughValue))] NegatedCase negated, [Values] bool absent)
    {
        var partition = await ReadingAsync(absent);

        var found = await Parcels.GetFilteredAsync(negated.Filter, new QueryOptions<Parcel>().Where(x => x.Category == partition));

        var ids = found.Select(row => row.Id).ToHashSet();
        Assert.That(NegatedFilterShapes.Rows(partition).Where(row => row.Weight is null && row.Fragile is null && negated.InMemory(row) && !ids.Contains(row.Id)), Is.Empty);
    }

    [Test]
    public async Task A_member_that_is_never_null_is_negated_in_the_plain_form()
    {
        var partition = await ReadingAsync(absent: false);
        string Statement(Expression<Func<Parcel, bool>> filter) =>
            ((IExplainableRepository<Parcel>)Parcels).Explain(new QueryOptions<Parcel>().Where(NegatedFilterShapes.Within(partition, filter))).Statement;

        Assert.That(Statement(x => !(x.Kind == 1 && x.Code == "x-1")), Does.Contain("NOT").And.Not.Contain("IS_"), "the form an index serves");
        Assert.That(Statement(x => !x.Code.StartsWith("x")), Does.Contain("NOT").And.Not.Contain("IS_"));
        Assert.That(Statement(x => x.Kind == 1 && x.Name == "beta"), Does.Not.Contain("IS_"), "a filter that negates nothing is as it was");
        Assert.That(Statement(x => !(x.Kind == 1 && x.Name == "beta")), Does.Contain("IS_DEFINED").And.Contain("IS_NULL"));
    }
}
