using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson.Serialization.Attributes;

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
    public async Task A_key_the_application_chooses_is_what_it_chose([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        await Reads(scope).OrderByWhatTheApplicationChoosesAsync();

        var plan = ((IExplainableRepository<Shipment>)Shipments(scope)).Explain(new QueryOptions<Shipment>().OrderBy(x => absent ? x.Id : x.Code));
        Assert.That(plan.Statement, Does.Contain("$sort").And.Not.Contain("$addFields"), "the field alone, which an index serves");
    }

    [Test]
    public async Task A_cast_alone_orders_by_what_it_gives()
    {
        using var scope = await ReadingAsync(absent: false);
        await Reads(scope).OrderByACastAloneAsync();
    }

    [Test]
    public async Task A_filtered_include_is_ordered_and_cut_by_a_computed_key()
    {
        using var scope = await ReadingAsync(absent: false);
        await Reads(scope).OrderAnIncludeAsync();
    }

    [Test]
    public async Task An_includes_order_MongoDB_does_not_compute_is_refused_as_a_reads_is()
    {
        using var scope = await ReadingAsync(absent: false);

        var refusal = Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetAllAsync(
            new QueryOptions<Shipment>().Include(x => x.Legs, legs => legs.OrderBy(leg => Rank(leg.Id)).Take(1))));

        Assert.That(refusal!.Message, Does.Contain("Rank").And.Contain("MongoDB cannot order by"));
    }

    /// <summary>Keys this library reads no value in, and the driver has an expression for.</summary>
    public static IEnumerable<TestCaseData> KeysOfTheDriver()
    {
        yield return Of("an item of a list", options => options.OrderBy(x => x.Marks[0]), sail => sail.Marks[0]);
        yield return Of("a sum over a list", options => options.OrderByDescending(x => x.Decks.Sum(deck => deck.Cabins)), sail => -sail.Decks.Sum(deck => deck.Cabins));
        yield return Of("where a text is in another", options => options.OrderBy(x => x.Name.IndexOf("-")), sail => sail.Name.IndexOf('-'));
        yield return Of("beside a member", options => options.OrderBy(x => x.Name.Length).ThenBy(x => x.Marks[0]), sail => (sail.Name.Length, sail.Marks[0]));
        yield return Of("its nulls placed", options => options.OrderBy(x => x.Marks[0], NullsOrder.Last), sail => sail.Marks[0]);

        static TestCaseData Of(string text, Func<QueryOptions<Sail>, QueryOptions<Sail>> order, Func<Sail, object> key) => new TestCaseData(order, key).SetArgDisplayNames(text);
    }

    [TestCaseSource(nameof(KeysOfTheDriver))]
    public async Task A_key_only_the_driver_computes_is_the_drivers(Func<QueryOptions<Sail>, QueryOptions<Sail>> order, Func<Sail, object> key)
    {
        var (sails, rows) = await SailsAsync();

        var read = await sails.GetAllAsync(order(new QueryOptions<Sail>()));

        var expected = rows.OrderBy(key).Select(sail => sail.Id).ToList();
        Assert.That(expected, Is.Not.EqualTo(rows.Select(sail => sail.Id)), "rows already in the order prove nothing");
        Assert.That(read.Select(sail => sail.Id), Is.EqualTo(expected));
    }

    [Test]
    public async Task A_member_of_a_derived_document_orders_beside_a_computed_key_and_with_its_nulls_placed()
    {
        var (sails, _) = await SailsAsync();

        var placed = await sails.GetAllAsync(new QueryOptions<Sail>().OrderBy(x => ((Cruise)x).Boards, NullsOrder.Last));
        var beside = await sails.GetAllAsync(new QueryOptions<Sail>().OrderByDescending(x => ((Cruise)x).Boards).ThenBy(x => x.Name.Length * 2));

        Assert.That(placed.Select(sail => sail.Id), Is.EqualTo(new[] { "2", "3", "1" }), "a sail that is no cruise has no boards");
        Assert.That(beside.Select(sail => sail.Id), Is.EqualTo(new[] { "3", "2", "1" }));
    }

    private async Task<(IAsyncRepository<Sail, string> Sails, List<Sail> Rows)> SailsAsync()
    {
        var database = NewDatabase(_ => { });
        _databases.Add(database);
        var scope = database.NewScope();
        var sails = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Sail, string>>();
        List<Sail> rows =
        [
            new() { Id = "1", Name = "abc-d", Marks = ["z"], Decks = [new Deck { Cabins = 1 }] },
            new Cruise { Id = "2", Name = "ab-", Marks = ["m", "a"], Decks = [new Deck { Cabins = 3 }, new Deck { Cabins = 4 }], Boards = 4 },
            new Cruise { Id = "3", Name = "a-", Marks = ["b"], Decks = [new Deck { Cabins = 2 }], Boards = 9 },
        ];
        await sails.AddRangeAsync(rows);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return (sails, rows);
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

/// <summary>A sail with documents inside it, which a document of a derived type may be.</summary>
[BsonKnownTypes(typeof(Cruise))]
public class Sail : IEntity<string>
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public List<string> Marks { get; set; } = [];

    public List<Deck> Decks { get; set; } = [];

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A sail that takes passengers.</summary>
public sealed class Cruise : Sail
{
    public int Boards { get; set; }
}

/// <summary>A part of a sail, inside its document.</summary>
public sealed class Deck
{
    public int Cabins { get; set; }
}
