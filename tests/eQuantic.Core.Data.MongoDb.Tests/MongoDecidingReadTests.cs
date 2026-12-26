using eQuantic.Core.Data.Evolution;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.MongoDb.Evolution;
using eQuantic.Core.Data.MongoDb.Extensions;
using eQuantic.Core.Data.MongoDb.Migration;
using eQuantic.Core.Data.MongoDb.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>
///     A migration whose steps the test that registers it gives. The assembly scan of every other test database finds it
///     too, and records it empty.
/// </summary>
[Migration("Replace the catalogue", 2026, 12, 26, 0, 0, 2)]
public sealed class CatalogueMigration : Data.Migration.Migration
{
    public Action<IMigrationBuilder>? Steps { get; init; }

    public override void Up(IMigrationBuilder migration) => Steps?.Invoke(migration);
}

/// <summary>
///     What the provider reads to decide a write, on a real replica set whose secondary does not have the last writes,
///     through a client that asks for its reads there (<c>readPreference=secondary</c>), or that asks the primary for what a
///     majority has (<c>readConcernLevel=majority</c>). The write is decided by what the primary holds all the same, and
///     the application's own reads still go where the client sends them.
/// </summary>
[TestFixture]
public sealed class MongoDecidingReadTests
{
    private readonly MongoLaggingReplicaSet _behind = new(voting: false);
    private readonly MongoLaggingReplicaSet _uncommitted = new(voting: true);
    private IMongoDatabase _primary = null!;

    [OneTimeSetUp]
    public Task StartAsync() => Task.WhenAll(_behind.StartAsync(), _uncommitted.StartAsync());

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        await _behind.DisposeAsync();
        await _uncommitted.DisposeAsync();
    }

    /// <summary>The provider over a client that reads from the secondary that lags.</summary>
    private MongoTestDatabase ReadingFromTheSecondary(Action<IServiceCollection>? configure = null) =>
        Open(_behind, "readPreference=secondary", configure);

    /// <summary>The provider over a client that reads what a majority has, where a majority has nothing yet.</summary>
    private MongoTestDatabase ReadingAtMajority(Action<IServiceCollection>? configure = null) =>
        Open(_uncommitted, "w=1&readConcernLevel=majority", configure);

    private MongoTestDatabase Open(MongoLaggingReplicaSet set, string options, Action<IServiceCollection>? configure)
    {
        set.EnsureAvailable();
        var name = "test_" + Guid.NewGuid().ToString("N");
        _primary = set.OnPrimaryNode(name);
        return new MongoTestDatabase(set.Client(options), name, [], configure);
    }

    private Task<long> OnPrimary(string collection) =>
        _primary.GetCollection<BsonDocument>(collection).CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);

    /// <summary>The set-up a test stands on: the primary has documents that the client's own read does not find.</summary>
    private async Task AssertTheClientMisses(MongoTestDatabase db, string collection)
    {
        Assert.That(await OnPrimary(collection), Is.GreaterThan(0), $"the primary holds documents of {collection}");
        Assert.That(await db.Database.GetCollection<BsonDocument>(collection).CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty),
            Is.Zero, $"and the client's own read of {collection} does not find them");
    }

    // ---------------------------------------------------------------- the migration history

    [Test]
    public async Task A_recorded_migration_does_not_run_again_for_a_client_that_reads_from_a_lagging_secondary()
    {
        using var db = ReadingFromTheSecondary(services => services.AddMongoMigrations(source => source.Add(new CatalogueMigration
        {
            Steps = migration => migration.For<Product>(product =>
                product.DropCollection("catalogue").RenameCollection("catalogue_next", "catalogue")),
        })));
        await _primary.GetCollection<BsonDocument>("catalogue").InsertOneAsync(new BsonDocument("_id", "old"));
        await _primary.GetCollection<BsonDocument>("catalogue_next").InsertOneAsync(new BsonDocument("_id", "next"));

        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.EqualTo(1));
        await AssertTheClientMisses(db, MongoMigrationHistory.DefaultCollectionName);

        // A second run would drop the collection the first one renamed.
        using var next = db.NewScope();
        Assert.That(await next.ServiceProvider.GetRequiredService<IMigrationRunner>().RunAsync(), Is.Zero);
        var catalogue = await _primary.GetCollection<BsonDocument>("catalogue").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        Assert.That(catalogue.Select(document => document["_id"].AsString), Is.EqualTo(new[] { "next" }));
    }

    [Test]
    public async Task A_recorded_migration_does_not_run_again_for_a_client_that_reads_at_majority()
    {
        using var db = ReadingAtMajority();
        // A run records with a majority. This record is one that stopped waiting for it, or that an earlier version wrote.
        await _primary.GetCollection<BsonDocument>(MongoMigrationHistory.DefaultCollectionName)
            .InsertOneAsync(new BsonDocument("_id", "20261226000001_Recorded"));
        await AssertTheClientMisses(db, MongoMigrationHistory.DefaultCollectionName);

        Assert.That(await new MongoMigrationHistory(db.Database).GetAppliedIdsAsync(), Is.EqualTo(new[] { "20261226000001_Recorded" }));
    }

    // ---------------------------------------------------------------- a counter's start

    [Test]
    public async Task A_counter_starts_above_the_numbers_a_lagging_secondary_does_not_have()
    {
        using var db = ReadingFromTheSecondary();
        await _primary.GetCollection<BsonDocument>(nameof(Ticket)).InsertManyAsync(
            [new BsonDocument { { "_id", "one" }, { "Number", 1L } }, new BsonDocument { { "_id", "two" }, { "Number", 2L } }]);
        await AssertTheClientMisses(db, nameof(Ticket));

        var ticket = new Ticket { Title = "numbered by the store" };
        await db.Resolve<IAsyncRepository<Ticket, string>>().AddAsync(ticket);
        await db.Resolve<MongoDefaultUnitOfWork>().CommitAsync();

        Assert.That(ticket.Number, Is.EqualTo(3), "1 and 2 are taken");
    }

    // ---------------------------------------------------------------- set-based writes

    [Test]
    public async Task An_update_that_returns_what_it_wrote_reaches_the_documents_a_lagging_secondary_does_not_have()
    {
        using var db = ReadingFromTheSecondary();
        await _primary.GetCollection<Product>(nameof(Product)).InsertManyAsync(
            [new Product { Id = "a", Name = "old" }, new Product { Id = "b", Name = "old" }]);
        await AssertTheClientMisses(db, nameof(Product));

        var updated = await db.Resolve<IReturningUpdateRepository<Product, string>>()
            .UpdateAndGetAsync(product => product.Name == "old", product => new Product { Name = "new" });

        Assert.That(updated.Select(product => (product.Id, product.Name)), Is.EquivalentTo(new[] { ("a", "new"), ("b", "new") }));
    }

    [Test]
    public async Task A_delete_across_a_relation_keeps_the_documents_whose_related_ones_a_lagging_secondary_does_not_have()
    {
        using var db = ReadingFromTheSecondary();
        await AssertOnlyTheOwnerWithoutChildrenIsDeleted(db);
    }

    [Test]
    public async Task A_delete_across_a_relation_keeps_the_documents_whose_related_ones_no_majority_has()
    {
        using var db = ReadingAtMajority();
        await AssertOnlyTheOwnerWithoutChildrenIsDeleted(db);
    }

    private async Task AssertOnlyTheOwnerWithoutChildrenIsDeleted(MongoTestDatabase db)
    {
        await _primary.GetCollection<BsonDocument>(nameof(WideOwner)).InsertManyAsync(
            [new BsonDocument("_id", "with"), new BsonDocument("_id", "without")]);
        await _primary.GetCollection<BsonDocument>(nameof(WideChild)).InsertOneAsync(
            new BsonDocument { { "_id", "child" }, { nameof(WideChild.WideOwnerId), "with" } });
        await AssertTheClientMisses(db, nameof(WideChild));

        var deleted = await db.Resolve<IAsyncRepository<WideOwner, string>>().DeleteManyAsync(owner => !owner.Children!.Any());

        var left = await _primary.GetCollection<BsonDocument>(nameof(WideOwner)).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        Assert.That(left.Select(owner => owner["_id"].AsString), Is.EqualTo(new[] { "with" }));
        Assert.That(deleted, Is.EqualTo(1));
    }

    [Test]
    public async Task A_delete_whose_related_keys_outgrow_an_in_reaches_the_documents_a_lagging_secondary_does_not_have()
    {
        // Past 1 MiB of related keys the documents' ids are read first, by an aggregation of their own.
        var padding = new string('k', 2_000);
        using var db = ReadingFromTheSecondary();
        var owners = Enumerable.Range(0, 600).Select(number => $"{number:D3}{padding}").ToList();
        await _primary.GetCollection<BsonDocument>(nameof(WideOwner)).InsertManyAsync(
            owners.Append("without").Select(id => new BsonDocument("_id", id)));
        await _primary.GetCollection<BsonDocument>(nameof(WideChild)).Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument(nameof(WideChild.WideOwnerId), 1)));
        await _primary.GetCollection<BsonDocument>(nameof(WideChild)).InsertManyAsync(
            owners.Select(id => new BsonDocument(nameof(WideChild.WideOwnerId), id)));
        await AssertTheClientMisses(db, nameof(WideOwner));

        var deleted = await db.Resolve<IAsyncRepository<WideOwner, string>>().DeleteManyAsync(owner => !owner.Children!.Any());

        Assert.That(deleted, Is.EqualTo(1));
        Assert.That(await OnPrimary(nameof(WideOwner)), Is.EqualTo(owners.Count));
    }

    // ---------------------------------------------------------------- the drift check

    [Test]
    public async Task The_drift_check_sees_the_indexes_a_lagging_secondary_does_not_have()
    {
        using var db = ReadingFromTheSecondary();
        var builder = new MigrationBuilder();
        builder.For<ExpiringDoc>(doc => doc.EnsureCollection());
        builder.For<RankedDoc>(doc => doc.EnsureCollection());
        await new MongoMigrationExecutor(db.Database).ApplyAsync(builder.Operations);

        var model = new MongoModelBuilder();
        model.Entity<ExpiringDoc>(_ => { });
        model.Entity<RankedDoc>(_ => { });
        var source = new MongoDatabaseSnapshotSource(model.Build(), db.Database);

        Assert.That(DriftComparer.Compare(source.Expect(), await source.ObserveAsync()).Findings, Is.Empty);
    }

    // ---------------------------------------------------------------- the application's own reads

    [Test]
    public async Task A_read_of_the_application_still_goes_where_its_client_sends_it()
    {
        using var db = ReadingFromTheSecondary();
        await _primary.GetCollection<Product>(nameof(Product)).InsertOneAsync(new Product { Id = "a", Name = "new" });

        Assert.That(await db.Resolve<IAsyncRepository<Product, string>>().CountAsync(), Is.Zero, "the secondary answered");
    }

    [Test]
    public async Task A_read_across_a_relation_takes_both_sides_from_where_its_client_sends_it()
    {
        using var db = ReadingFromTheSecondary();
        await _primary.GetCollection<BsonDocument>(nameof(WideOwner)).InsertOneAsync(new BsonDocument("_id", "with"));
        await _behind.LagAsync(); // The secondary has the owner now, and nothing written from here on.
        await _primary.GetCollection<BsonDocument>(nameof(WideChild)).InsertOneAsync(
            new BsonDocument { { "_id", "child" }, { nameof(WideChild.WideOwnerId), "with" } });

        var owners = db.Resolve<IAsyncRepository<WideOwner, string>>();
        Assert.That(await owners.CountAsync(), Is.EqualTo(1), "the secondary has the owner");
        Assert.That(await owners.CountAsync(new QueryOptions<WideOwner>().Where(owner => owner.Children!.Any())), Is.Zero,
            "and not its child, which the read is not told of from anywhere else");
    }
}
