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
///     What a filter answers over the documents without a value, against the Cosmos DB emulator, whether the member is null or
///     the document does not have it: a filter that negates, and one that reads the member through <c>Value</c>,
///     <c>HasValue</c> or a default, negated or not. What the same reads answer in a map, a sort and an aggregate is here too.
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
    public static IEnumerable<NegatedCase> Shapes() => [.. NegatedFilterShapes.Everywhere(), .. NegatedFilterShapes.AcrossARelation(), .. NegatedFilterShapes.AgainstAnotherMember(), .. NegatedFilterShapes.Nullables(),
        .. NegatedFilterShapes.ComputedPresence()];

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
        foreach (var negated in NegatedFilterShapes.Drawn(NegatedFilterShapes.DocumentAtoms, 150))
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
        or "!(member equals v ignoring case && b)" or "member.Value > v" or "flag.Value" or "!flag.Value" or "member.HasValue" or "member.HasValue == false"
        or "(member ?? v) < w" or "!((member ?? v) < w && b)" or "(text ?? other ?? v) == w" or "flag ?? v" or "(label ?? v) >= w");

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

    [Test]
    public async Task A_map_reads_a_member_through_HasValue_Value_and_a_default([Values] bool absent)
    {
        var partition = await ReadingAsync(absent);
        var rows = NegatedFilterShapes.Rows(partition);
        QueryOptions<Parcel> All() => new QueryOptions<Parcel>().Where(x => x.Category == partition);

        Assert.That(await Parcels.GetMappedAsync(x => x.Weight.HasValue, All()), Is.EquivalentTo(rows.Select(x => x.Weight.HasValue)));
        Assert.That(await Parcels.GetMappedAsync(x => x.Weight ?? 0, All()), Is.EquivalentTo(rows.Select(x => x.Weight ?? 0)));
        Assert.That(await Parcels.GetMappedAsync(x => new { x.Id, Weight = x.Weight ?? -1, Named = x.Name ?? "none", Known = x.Fragile.HasValue }, All()),
            Is.EquivalentTo(rows.Select(x => new { x.Id, Weight = x.Weight ?? -1, Named = x.Name ?? "none", Known = x.Fragile.HasValue })));
        Assert.That(await Parcels.GetMappedAsync(x => x.Weight!.Value, All().Where(x => x.Category == partition && x.Weight.HasValue)),
            Is.EquivalentTo(rows.Where(x => x.Weight.HasValue).Select(x => x.Weight!.Value)));
        Assert.That(await ((IDistinctReadRepository<Parcel>)Parcels).GetDistinctAsync(x => x.Weight ?? 0, x => x.Category == partition),
            Is.EquivalentTo(new[] { 0, 3, 7 }));
    }

    [Test]
    public async Task A_sort_reads_a_member_through_Value([Values] bool absent)
    {
        var partition = await ReadingAsync(absent);
        var rows = NegatedFilterShapes.Rows(partition);
        QueryOptions<Parcel> All() => new QueryOptions<Parcel>().Where(x => x.Category == partition);

        var ascending = await Parcels.GetAllAsync(All().OrderBy(x => x.Weight!.Value));
        var descending = await Parcels.GetAllAsync(All().OrderByDescending(x => x.Weight!.Value));
        var last = await Parcels.GetAllAsync(All().OrderBy(x => x.Weight!.Value, NullsOrder.Last));
        var labels = await Parcels.GetAllAsync(All().OrderBy(x => x.Grade!.Value));

        Assert.That(ascending.Select(x => x.Weight), Is.EqualTo(rows.OrderBy(x => x.Weight).Select(x => x.Weight)));
        Assert.That(descending.Select(x => x.Weight), Is.EqualTo(rows.OrderByDescending(x => x.Weight).Select(x => x.Weight)));
        Assert.That(last.Select(x => x.Weight), Is.EqualTo(rows.OrderBy(x => x.Weight is null).ThenBy(x => x.Weight).Select(x => x.Weight)));
        Assert.That(labels.Select(x => x.Grade), Is.EqualTo(rows.OrderBy(x => x.Grade).Select(x => x.Grade)));
    }

    /// <remarks>Cosmos DB orders by property paths alone, so what is computed is refused, not ordered some other way.</remarks>
    [Test]
    public void A_sort_by_HasValue_or_a_default_is_refused()
    {
        QueryOptions<Parcel> All() => new QueryOptions<Parcel>().Where(x => x.Category == Partition);

        Assert.CatchAsync(() => Parcels.GetAllAsync(All().OrderBy(x => x.Weight.HasValue)));
        Assert.CatchAsync(async () => await Parcels.GetAllAsync(All().OrderBy(x => x.Weight ?? 0)));
    }

    [Test]
    public async Task An_aggregate_reads_a_member_through_Value_and_a_default([Values] bool absent)
    {
        var partition = await ReadingAsync(absent);
        var rows = NegatedFilterShapes.Rows(partition);
        var weighed = rows.Where(x => x.Weight.HasValue).ToList();
        var aggregates = (IAggregateReadRepository<Parcel>)Parcels;
        QueryOptions<Parcel> All() => new QueryOptions<Parcel>().Where(x => x.Category == partition);
        QueryOptions<Parcel> Weighed() => new QueryOptions<Parcel>().Where(x => x.Category == partition && x.Weight.HasValue);

        Assert.That(await Parcels.SumAsync(x => x.Weight!.Value, Weighed()), Is.EqualTo(weighed.Sum(x => x.Weight!.Value)));
        Assert.That(await Parcels.SumAsync(x => x.Weight ?? 1, All()), Is.EqualTo(rows.Sum(x => x.Weight ?? 1)));
        Assert.That(Resolve<IRepository<Parcel, string>>().Sum(x => x.Weight ?? 1, All()), Is.EqualTo(rows.Sum(x => x.Weight ?? 1)));
        Assert.That(await aggregates.MinAsync(x => x.Weight!.Value, Weighed()), Is.EqualTo(3));
        Assert.That(await aggregates.MaxAsync(x => x.Weight ?? 9, All()), Is.EqualTo(9));
        Assert.That(await aggregates.AverageAsync(x => x.Weight ?? 0, All()), Is.EqualTo(rows.Average(x => x.Weight ?? 0)).Within(0.0001));
    }

    /// <remarks>The labels' text orders High, Low, Mid, and has no arithmetic: a default does not turn it into the enum's value.</remarks>
    [Test]
    public async Task An_aggregate_of_an_enum_with_a_default_compares_its_values([Values] bool absent)
    {
        var partition = await ReadingAsync(absent);
        var aggregates = (IAggregateReadRepository<Parcel>)Parcels;
        QueryOptions<Parcel> All() => new QueryOptions<Parcel>().Where(x => x.Category == partition);

        Assert.That(await aggregates.MinAsync(x => x.Grade ?? ParcelGrade.High, All()), Is.EqualTo(ParcelGrade.Low));
        Assert.That(await aggregates.MaxAsync(x => x.Grade ?? ParcelGrade.Mid, All()), Is.EqualTo(ParcelGrade.High));
        Assert.That(await aggregates.MaxAsync(x => (int)(x.Grade ?? ParcelGrade.Mid), All()), Is.EqualTo((int)ParcelGrade.High));
        Assert.That(await aggregates.MinAsync(x => x.Grade.HasValue ? x.Grade.Value : ParcelGrade.High, All()), Is.EqualTo(ParcelGrade.Low));
        Assert.ThrowsAsync<NotSupportedException>(() => Parcels.SumAsync(x => (int)(x.Grade ?? ParcelGrade.Low), All()));
        Assert.ThrowsAsync<NotSupportedException>(() => aggregates.AverageAsync(x => (int)(x.Grade ?? ParcelGrade.Low), All()));
    }

    /// <summary>A date compares by an operator of its own, which a number does not.</summary>
    [Test]
    public async Task A_date_that_may_be_null_is_read_through_Value_and_a_default([Values] bool absent)
    {
        var (early, late) = (new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        await WriteAsync("rel_mentions", Partition, absent, new DateTime?[] { null, early, late }.Select((at, index) => new Dictionary<string, object?>
        {
            ["id"] = $"m{index}", ["category"] = Partition, ["relItemId"] = "i", ["userId"] = "u", ["deletedAt"] = at,
        }));
        var mentions = Resolve<IAsyncRepository<RelMention, string>>();
        async Task<IEnumerable<string>> Ids(Expression<Func<RelMention, bool>> filter) =>
            (await mentions.GetFilteredAsync(filter, new QueryOptions<RelMention>().Where(x => x.Category == Partition))).Select(x => x.Id);

        Assert.That(await Ids(x => x.DeletedAt!.Value > early), Is.EquivalentTo(new[] { "m2" }));
        Assert.That(await Ids(x => x.DeletedAt!.Value == early), Is.EquivalentTo(new[] { "m1" }));
        Assert.That(await Ids(x => !(x.DeletedAt!.Value > early)), Is.EquivalentTo(new[] { "m0", "m1" }));
        Assert.That(await Ids(x => (x.DeletedAt ?? late) > early), Is.EquivalentTo(new[] { "m0", "m2" }));
    }

    /// <remarks>The city is never null, and the choice of the place it is read from can be.</remarks>
    [Test]
    public async Task A_member_of_an_object_with_a_default_is_negated_as_LINQ_to_Objects_does([Values] bool absent)
    {
        Place? In(string? city) => city is null ? null : new Place { City = city };
        var rows = (from to in new[] { null, "Lisbon", "Porto" } from @from in new[] { null, "Lisbon", "Porto" } select (To: In(to), From: In(@from)))
            .Select((places, index) => new Delivery { Id = $"d{index}", Category = Partition, To = places.To, From = places.From }).ToList();
        await WriteAsync("rel_mentions", Partition, absent, rows.Select(row => new Dictionary<string, object?>
        {
            ["id"] = row.Id, ["category"] = row.Category, ["to"] = Written(row.To), ["from"] = Written(row.From),
        }));
        static object? Written(Place? place) => place is null ? null : new Dictionary<string, object?> { ["city"] = place.City };
        async Task Same(Expression<Func<Delivery, bool>> filter, Func<Delivery, bool> inMemory) => Assert.That(
            (await Resolve<IAsyncRepository<Delivery, string>>().GetFilteredAsync(filter, new QueryOptions<Delivery>().Where(x => x.Category == Partition))).Select(x => x.Id),
            Is.EquivalentTo(rows.Where(inMemory).Select(x => x.Id)), filter.ToString());

        await Assert.MultipleAsync(async () =>
        {
            await Same(x => (x.To ?? x.From)!.City == "Lisbon", x => (x.To ?? x.From)?.City == "Lisbon");
            await Same(x => !((x.To ?? x.From)!.City == "Lisbon"), x => (x.To ?? x.From)?.City != "Lisbon");
            await Same(x => !((x.To ?? x.From)!.City.StartsWith("L")), x => (x.To ?? x.From)?.City.StartsWith('L') != true);
            await Same(x => !(x.To!.City == "Lisbon"), x => x.To?.City != "Lisbon");
        });
    }

    /// <remarks>What the guide gives for a document without the member, which <c>x.Name == null</c> leaves out.</remarks>
    [Test]
    public async Task The_negation_of_a_test_for_a_value_finds_the_documents_without_the_member([Values] bool absent)
    {
        var partition = await ReadingAsync(absent);

        var found = await Parcels.GetFilteredAsync(x => x.Category == partition && !(x.Name != null));

        Assert.That(found.Select(x => x.Id), Is.EquivalentTo(NegatedFilterShapes.Rows(partition).Where(x => x.Name is null).Select(x => x.Id)));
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
        Assert.That(Statement(x => x.Weight!.Value > 5), Does.EndWith("(root[\"weight\"] > 5))"), "a value is the member itself");
        Assert.That(Statement(x => !(x.Kind == 1 && x.Name == "beta")), Does.Contain("IS_DEFINED").And.Contain("IS_NULL"));
    }
}

/// <summary>A delivery, whose places are objects in its own document.</summary>
public sealed class Delivery : IEntity<string>
{
    public string Id { get; set; } = "";

    public string Category { get; set; } = "";

    public Place? To { get; set; }

    public Place? From { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>Where a delivery goes, or comes from.</summary>
public sealed class Place
{
    /// <summary>Never null.</summary>
    public string City { get; set; } = "";
}
