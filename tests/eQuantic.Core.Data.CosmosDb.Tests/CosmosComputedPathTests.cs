using System.Linq.Expressions;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.CosmosDb.Extensions;
using eQuantic.Core.Data.CosmosDb.Migration;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>
///     A filter that computes answers the same by every path that reads or writes by it: each runs the query itself, and one
///     that sent it as the SDK renders it would find nothing.
/// </summary>
[TestFixture]
public sealed class CosmosComputedPathTests : CosmosIntegrationTest
{
    private static readonly Expression<Func<Shipment, bool>> Computed = x => x.PlacedAt.Year == 2026 && x.Total * 2 > 3 || x.Name!.Trim() == "ab";

    private static string? _read;

    private IAsyncRepository<Shipment, string> Shipments => Resolve<IAsyncRepository<Shipment, string>>();

    private IAggregateReadRepository<Shipment> Aggregates => (IAggregateReadRepository<Shipment>)Shipments;

    private IDistinctReadRepository<Shipment> Distinct => (IDistinctReadRepository<Shipment>)Shipments;

    private IExplainableRepository<Shipment> Plans => (IExplainableRepository<Shipment>)Shipments;

    private async Task SeedAsync(string partition)
    {
        foreach (var carrier in ComputedFilterShapes.Carriers(partition))
        {
            await Resolve<IAsyncRepository<Carrier, string>>().AddAsync(carrier);
        }

        foreach (var leg in ComputedFilterShapes.Legs(partition))
        {
            await Resolve<IAsyncRepository<Leg, string>>().AddAsync(leg);
        }

        foreach (var row in ComputedFilterShapes.Rows(partition))
        {
            await Shipments.AddAsync(row);
        }

        await Uow.CommitAsync();
    }

    /// <summary>The partition the reads share, its rows in memory, and those the filter finds.</summary>
    private async Task<(QueryOptions<Shipment> Options, List<Shipment> Rows, List<Shipment> Expected)> ReadingAsync()
    {
        if (_read is null)
        {
            await SeedAsync(Partition);
            _read = Partition;
        }

        var rows = ComputedFilterShapes.Related(_read);
        var expected = rows.Where(row => row.PlacedAt.Year == 2026 && row.Total * 2 > 3 || row.Name?.Trim() == "ab").ToList();
        Assert.That(expected, Has.Count.GreaterThan(20).And.Count.LessThan(rows.Count - 20));
        return (Within(_read), rows, expected);
    }

    private static QueryOptions<Shipment> Within(string partition) => new QueryOptions<Shipment>().Where(In(partition, Computed));

    private static Expression<Func<T, bool>> In<T>(string partition, Expression<Func<T, bool>> filter) => Expression.Lambda<Func<T, bool>>(
        Expression.AndAlso(Expression.Equal(Expression.Property(filter.Parameters[0], "Category"), Expression.Constant(partition)), filter.Body), filter.Parameters);

    private static IEnumerable<string> Ids(IEnumerable<Shipment> rows) => rows.Select(row => row.Id);

    [Test]
    public async Task Every_read_of_the_documents_finds_them()
    {
        var (options, _, expected) = await ReadingAsync();
        var reads = Resolve<IRepository<Shipment, string>>();
        var one = expected[7].Id;

        Assert.That(Ids(await Shipments.GetAllAsync(options)), Is.EquivalentTo(Ids(expected)));
        Assert.That(Ids(reads.GetAll(options)), Is.EquivalentTo(Ids(expected)));
        Assert.That(await Shipments.GetMappedAsync(x => x.Code, options), Is.EquivalentTo(expected.Select(row => row.Code)));
        Assert.That((await Shipments.GetAsync(one, options))!.Id, Is.EqualTo(one));
        Assert.That(Ids([(await Shipments.GetFirstAsync(options))!]), Is.SubsetOf(Ids(expected)));
        Assert.That(await Distinct.GetDistinctAsync(x => x.Quantity, options: options), Is.EquivalentTo(expected.Select(row => row.Quantity).Distinct()));
        Assert.That(await Distinct.GetDistinctAsync(x => x.Quantity, x => x.Quantity * 2 > 4, options),
            Is.EquivalentTo(expected.Where(row => row.Quantity * 2 > 4).Select(row => row.Quantity).Distinct()));

        var streamed = new List<Shipment>();
        await foreach (var row in ((IStreamingReadRepository<Shipment>)Shipments).GetStreamAsync(options))
        {
            streamed.Add(row);
        }

        Assert.That(Ids(streamed), Is.EquivalentTo(Ids(expected)));
    }

    [Test]
    public async Task Every_page_continues_the_one_before_it()
    {
        var (options, _, expected) = await ReadingAsync();
        var pages = new List<Shipment>();
        string? continuation = null;
        do
        {
            var page = await ((IContinuationReadRepository<Shipment>)Shipments).GetPageAsync(7, continuation, options);
            Assert.That(page.Items, Has.Count.LessThanOrEqualTo(7));
            pages.AddRange(page.Items);
            continuation = page.ContinuationToken;
        }
        while (continuation is not null);

        Assert.That(Ids(pages), Is.Unique.And.EquivalentTo(Ids(expected)));

        var numbered = await Shipments.GetPagedAsync(new PageRequest(2, 10), Within(_read!).OrderBy(x => x.Id));
        Assert.That(numbered.TotalCount, Is.EqualTo(expected.Count));
        Assert.That(Ids(numbered.Items), Is.EqualTo(Ids(expected).Order(StringComparer.Ordinal).Skip(10).Take(10)));
    }

    /// <summary>Each beside the SDK's own over the same documents, named by their ids.</summary>
    [Test]
    public async Task Every_aggregate_is_the_one_of_the_documents_found()
    {
        var (options, rows, expected) = await ReadingAsync();
        var ids = Ids(expected).ToList();
        var partition = _read!;
        var named = new QueryOptions<Shipment>().Where(x => x.Category == partition && ids.Contains(x.Id));
        var sync = Resolve<IRepository<Shipment, string>>();

        Assert.That(await Shipments.CountAsync(options), Is.EqualTo(expected.Count));
        Assert.That(await Shipments.AnyAsync(options), Is.True);
        Assert.That(await Shipments.AnyAsync(new QueryOptions<Shipment>().Where(x => x.Category == partition && x.Total * 2 > 1000)), Is.False);
        Assert.That(await Shipments.AllAsync(x => x.Total * 2 > -50, options), Is.True);
        Assert.That(await Shipments.AllAsync(x => x.Quantity * 2 > 2, options), Is.False);

        Assert.That(await Shipments.SumAsync(x => x.Quantity, options), Is.EqualTo(expected.Sum(row => row.Quantity)).And.EqualTo(await Shipments.SumAsync(x => x.Quantity, named)));
        Assert.That(await Shipments.SumAsync(x => (long)x.Quantity, options), Is.EqualTo(await Shipments.SumAsync(x => (long)x.Quantity, named)));
        Assert.That(await Shipments.SumAsync(x => x.Weight, options), Is.EqualTo(await Shipments.SumAsync(x => x.Weight, named)).Within(1e-9));
        Assert.That(await Shipments.SumAsync(x => (float)x.Weight, options), Is.EqualTo(await Shipments.SumAsync(x => (float)x.Weight, named)).Within(1e-3));
        Assert.That(await Shipments.SumAsync(x => x.Total, options), Is.EqualTo(expected.Sum(row => row.Total)).Within(1e-9m));
        Assert.That(sync.Sum(x => x.Quantity, options), Is.EqualTo(expected.Sum(row => row.Quantity)));
        Assert.That(sync.Sum(x => x.Packs, options), Is.EqualTo(expected.Sum(row => row.Packs)));
        Assert.That(sync.Sum(x => x.Total, options), Is.EqualTo(expected.Sum(row => row.Total)));

        Assert.That(await Aggregates.MinAsync(x => x.Total, options), Is.EqualTo(expected.Min(row => row.Total)));
        Assert.That(await Aggregates.MaxAsync(x => x.Total, options), Is.EqualTo(expected.Max(row => row.Total)));
        Assert.That(await Aggregates.MaxAsync(x => x.PlacedAt, options), Is.EqualTo(expected.Max(row => row.PlacedAt)));
        Assert.That(await Aggregates.AverageAsync(x => x.Quantity, options), Is.EqualTo(expected.Average(row => row.Quantity)).Within(1e-9));
        Assert.That(await Aggregates.AverageAsync(x => x.Total, options), Is.EqualTo((double)expected.Average(row => row.Total)).Within(1e-9));
        Assert.That(await Aggregates.AverageAsync(x => (float)x.Weight, options), Is.EqualTo(expected.Average(row => (float)row.Weight)).Within(1e-4));
        Assert.That(rows, Has.Count.GreaterThan(expected.Count));
    }

    /// <summary>What an aggregate answers over no document, or over nulls, is the SDK's answer whatever the filter.</summary>
    [Test]
    public async Task An_aggregate_over_nothing_answers_what_one_by_a_plain_filter_does()
    {
        await ReadingAsync();
        var partition = _read!;
        QueryOptions<Shipment> computed = new QueryOptions<Shipment>().Where(x => x.Category == partition && x.Total * 2 > 1000),
            plain = new QueryOptions<Shipment>().Where(x => x.Category == partition && x.Total > 500);

        await SameAsync(options => Shipments.SumAsync(x => x.Quantity, options));
        await SameAsync(options => Shipments.SumAsync(x => x.Packs, options));
        await SameAsync(options => Shipments.SumAsync(x => x.Total, options));
        await SameAsync(options => Shipments.SumAsync(x => x.Discount, options));
        await SameAsync(options => Shipments.SumAsync(x => x.Volume, options));
        await SameAsync(options => Aggregates.MinAsync(x => x.Total, options));
        await SameAsync(options => Aggregates.MaxAsync(x => x.ShippedAt, options));
        await SameAsync(options => Aggregates.AverageAsync(x => x.Total, options));
        await SameAsync(options => Aggregates.AverageAsync(x => x.Packs, options));
        await SameAsync(options => Shipments.CountAsync(options));

        async Task SameAsync<T>(Func<QueryOptions<Shipment>, Task<T>> read) => Assert.That(await Outcome(() => read(computed)), Is.EqualTo(await Outcome(() => read(plain))));

        static async Task<string> Outcome<T>(Func<Task<T>> read)
        {
            try
            {
                return (await read())?.ToString() ?? "null";
            }
            catch (Exception exception)
            {
                return exception.GetType().Name;
            }
        }
    }

    [Test]
    public async Task What_a_read_brings_with_it_computes_too()
    {
        var (options, rows, expected) = await ReadingAsync();
        var partition = _read!;

        var included = await Shipments.GetAllAsync(Within(partition).Include(x => x.Legs, legs => legs.Where(leg => leg.Distance * 2 > 3)).Include("Carrier"));
        Assert.That(included.SelectMany(row => row.Legs!).Select(leg => leg.Id),
            Is.EquivalentTo(expected.SelectMany(row => row.Legs!).Where(leg => leg.Distance * 2 > 3).Select(leg => leg.Id)).And.Not.Empty);

        var counted = await Shipments.GetMappedAsync(x => new { x.Id, Far = x.Legs!.Count(leg => leg.Distance * 2 > 3), All = x.Legs!.Count() }, options);
        Assert.That(counted.Select(row => (row.Id, row.Far, row.All)),
            Is.EquivalentTo(expected.Select(row => (row.Id, row.Legs!.Count(leg => leg.Distance * 2 > 3), row.Legs!.Count))));

        Expression<Func<Shipment, bool>> related = x => x.Legs!.Any(leg => leg.Distance * 2 > 9 && leg.Carrier!.Name!.Length == 5) || x.Carrier!.Name!.Trim().Length == 2;
        var expectedByRelation = rows.Where(row => row.Legs!.Any(leg => leg.Distance * 2 > 9 && leg.Carrier?.Name?.Length == 5) || row.Carrier?.Name?.Trim().Length == 2).ToList();
        Assert.That(Ids(await Shipments.GetAllAsync(new QueryOptions<Shipment>().Where(In(partition, related)))), Is.EquivalentTo(Ids(expectedByRelation)).And.Not.Empty);
    }

    [Test]
    public async Task A_global_filter_computes_in_every_read_and_write_of_its_entity()
    {
        await SeedAsync(Partition);
        var partition = Partition;
        var services = new ServiceCollection();
        services.AddSingleton(Resolve<CosmosClient>());
        services.AddSingleton(Resolve<CosmosModel>());
        services.AddCosmosDatabase("emulator", CosmosTestServer.DatabaseName, _ => { });
        services.AddCosmosRepositories();
        services.AddSingleton(new QueryFilters().For<Shipment>(x => x.PlacedAt.Year == 2026).For<Leg>(leg => leg.Distance * 2 > 3));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var filtered = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Shipment, string>>();
        var rows = ComputedFilterShapes.Related(partition);
        var expected = rows.Where(row => row.PlacedAt.Year == 2026).ToList();
        QueryOptions<Shipment> Options() => new QueryOptions<Shipment>().Where(x => x.Category == partition);

        var read = (await filtered.GetAllAsync(Options().Include(x => x.Legs))).ToList();
        Assert.That(Ids(read), Is.EquivalentTo(Ids(expected)));
        Assert.That(read.SelectMany(row => row.Legs!).Select(leg => leg.Id), Is.EquivalentTo(expected.SelectMany(row => row.Legs!).Where(leg => leg.Distance * 2 > 3).Select(leg => leg.Id)));
        Assert.That(await filtered.CountAsync(Options()), Is.EqualTo(expected.Count));

        Assert.That(await filtered.UpdateManyAsync(x => x.Category == partition, x => new Shipment { Marked = true }), Is.EqualTo(expected.Count));
        Assert.That(Ids(await Shipments.GetAllAsync(new QueryOptions<Shipment>().Where(x => x.Category == partition && x.Marked))), Is.EquivalentTo(Ids(expected)));
        Assert.That(await filtered.DeleteManyAsync(x => x.Category == partition), Is.EqualTo(expected.Count));
        Assert.That(await Shipments.CountAsync(Options()), Is.EqualTo(rows.Count - expected.Count));
    }

    [Test]
    public async Task An_upsert_s_conflict_filter_computes()
    {
        var upserts = Resolve<IUpsertRepository<Shipment, string>>();
        var partition = Partition;
        await Shipments.AddAsync(new Shipment { Id = partition + "a", Category = partition, Code = "k", Total = 10, PlacedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        await Uow.CommitAsync();

        Shipment Again(string id) => new() { Id = partition + id, Category = partition, Code = "k", Total = 1, PlacedAt = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        await upserts.UpsertAsync(Again("b"), x => x.Code, x => new Shipment { Marked = true }, x => x.Total * 2 > 15 && x.PlacedAt.Year == 2026);
        Assert.That((await Shipments.GetFilteredAsync(x => x.Category == partition)).Select(row => (row.Id, row.Marked)), Is.EqualTo(new[] { (partition + "a", true) }));

        await upserts.UpsertAsync(Again("c"), x => x.Code, x => new Shipment { Marked = true }, x => x.Total * 2 > 25);
        Assert.That(await Shipments.CountAsync(new QueryOptions<Shipment>().Where(x => x.Category == partition)), Is.EqualTo(2), "no document meets the filter, so the row is a new one");
    }

    [Test]
    public async Task A_migration_s_update_computes()
    {
        await SeedAsync(Partition);
        var partition = Partition;
        var builder = new MigrationBuilder();
        builder.For<Shipment>(shipments => shipments.Update(In<Shipment>(partition, x => x.PlacedAt.Year == 2026 && x.Total * 2 > 3 && x.Name != null), set => set.Set(x => x.Marked, true)));

        await new CosmosMigrationExecutor(Database, Resolve<CosmosModel>()).ApplyAsync(builder.Operations);

        var marked = await Shipments.GetAllAsync(new QueryOptions<Shipment>().Where(x => x.Category == partition && x.Marked));
        Assert.That(Ids(marked), Is.EquivalentTo(Ids(ComputedFilterShapes.Rows(partition).Where(row => row.PlacedAt.Year == 2026 && row.Total * 2 > 3 && row.Name != null))).And.Not.Empty);
    }

    [Test]
    public async Task A_plan_shows_the_query_that_runs()
    {
        var (options, _, expected) = await ReadingAsync();

        var plan = Plans.Explain(options);
        TestContext.Out.WriteLine(plan.Statement);

        Assert.That(plan.Statement, Does.Not.Contain("RegexMatch").And.Not.Contain("\\u0001"));
        var ids = new List<string>();
        using var feed = Database.GetContainer(CosmosTestServer.ShipmentsContainer).GetItemQueryIterator<Shipment>(plan.Statement);
        while (feed.HasMoreResults)
        {
            ids.AddRange(Ids(await feed.ReadNextAsync()));
        }

        Assert.That(ids, Is.EquivalentTo(Ids(expected)));
    }

    /// <summary>A date's year is a range of the property itself, which an index serves, and so may still be the condition of a patch.</summary>
    [Test]
    public void A_date_against_a_value_names_the_property_alone()
    {
        foreach (var filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => x.PlacedAt.Year == 2026, x => x.PlacedAt.Year != 2026, x => x.PlacedAt.Date == new DateTime(2026, 3, 8), x => x.PlacedAt.AddDays(10) > new DateTime(2026, 3, 8),
                     x => !(x.PlacedAt.Year >= 2026), x => new[] { 2024, 2026 }.Contains(x.PlacedAt.Year),
                 })
        {
            var statement = Plans.Explain(new QueryOptions<Shipment>().Where(filter)).Statement;
            Assert.That(statement, Does.Contain("root[\"placedAt\"] >= \"").Or.Contain("root[\"placedAt\"] < \""), filter.ToString());
            Assert.That(statement[statement.IndexOf("WHERE", StringComparison.Ordinal)..], Does.Not.Match(@"[A-Z]{3,}\("), statement);
        }
    }
}
