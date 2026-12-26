using System.Collections.Concurrent;
using eQuantic.Core.Data.MongoDb.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>
///     What an explicit transaction reads, on a real replica set whose secondary does not have the last writes: the primary,
///     wherever the client sends its other reads, since MongoDB takes a transaction nowhere else. And what it keeps of the
///     client's settings: the read concern it begins at and the write concern it commits at. The commands are the ones the
///     driver sent, with the node that got each.
/// </summary>
[TestFixture]
public sealed class MongoTransactionReadTests
{
    private readonly MongoLaggingReplicaSet _set = new(voting: false);
    private readonly ConcurrentQueue<(string Name, BsonDocument Body, bool OnPrimary)> _sent = new();
    private IMongoDatabase _primary = null!;

    [OneTimeSetUp]
    public Task StartAsync() => _set.StartAsync();

    [OneTimeTearDown]
    public async Task StopAsync() => await _set.DisposeAsync();

    /// <summary>The provider over a client with these connection string options, its commands watched.</summary>
    private MongoTestDatabase Open(string options, Func<IMongoDatabase, IMongoDatabase>? handle = null)
    {
        _set.EnsureAvailable();
        _sent.Clear();
        var name = "test_" + Guid.NewGuid().ToString("N");
        _primary = _set.OnPrimaryNode(name);
        var client = _set.Client(options, (command, onPrimary) => _sent.Enqueue((command.GetElement(0).Name, command, onPrimary)));
        return new MongoTestDatabase(client, name, [], handle is null ? null : services => services.AddSingleton(handle(client.GetDatabase(name))));
    }

    private static IAsyncRepository<Product, string> Products(MongoTestDatabase db) => db.Resolve<IAsyncRepository<Product, string>>();

    private static MongoDefaultUnitOfWork UnitOfWork(MongoTestDatabase db) => db.Resolve<MongoDefaultUnitOfWork>();

    private Task PrimaryHas(params string[] names) =>
        _primary.GetCollection<Product>(nameof(Product)).InsertManyAsync(names.Select(name => new Product { Id = name, Name = name }));

    private async Task<IEnumerable<string>> Stored() =>
        (await _primary.GetCollection<Product>(nameof(Product)).Find(FilterDefinition<Product>.Empty).ToListAsync()).Select(product => product.Id);

    private IEnumerable<BsonDocument> Sent(string command) => _sent.Where(sent => sent.Name == command).Select(sent => sent.Body);

    /// <summary>One transaction that reads and writes: begun, one insert flushed, the collection listed, committed.</summary>
    private static async Task<IEnumerable<string>> InsertAndListAsync(MongoTestDatabase db, string id)
    {
        var unitOfWork = UnitOfWork(db);
        await unitOfWork.BeginTransactionAsync();
        await Products(db).AddAsync(new Product { Id = id, Name = id });
        await unitOfWork.CommitAsync();
        var listed = (await Products(db).GetAllAsync()).Select(product => product.Id).ToList();
        await unitOfWork.CommitTransactionAsync();
        return listed;
    }

    // ---------------------------------------------------------------- where a transaction reads

    [TestCase("primaryPreferred")]
    [TestCase("secondary")]
    [TestCase("secondaryPreferred")]
    [TestCase("nearest")]
    [TestCase("secondary&maxStalenessSeconds=120")]
    public async Task A_transaction_reads_what_the_primary_holds_wherever_its_client_reads(string preference)
    {
        using var db = Open("readPreference=" + preference);
        await PrimaryHas("before");

        Assert.That(await InsertAndListAsync(db, "inside"), Is.EquivalentTo(new[] { "before", "inside" }),
            "what the secondary does not have, and the transaction's own write");
        Assert.That(_sent.Select(sent => sent.OnPrimary), Is.All.True);
        Assert.That(await Stored(), Is.EquivalentTo(new[] { "before", "inside" }));
    }

    [Test]
    public async Task Everything_a_repository_does_in_a_transaction_goes_to_the_primary()
    {
        using var db = Open("readPreference=secondary");
        await PrimaryHas("a", "b");
        await _primary.GetCollection<BsonDocument>(nameof(WideOwner)).InsertManyAsync(
            [new BsonDocument("_id", "with"), new BsonDocument("_id", "without")]);
        await _primary.GetCollection<BsonDocument>(nameof(WideChild)).InsertOneAsync(
            new BsonDocument { { "_id", "child" }, { nameof(WideChild.WideOwnerId), "with" } });

        var products = Products(db);
        var synchronous = db.Resolve<IRepository<Product, string>>();
        var owners = db.Resolve<IAsyncRepository<WideOwner, string>>();
        var tickets = db.Resolve<IAsyncRepository<Ticket, string>>();
        var unitOfWork = UnitOfWork(db);
        await unitOfWork.BeginTransactionAsync();
        await using var held = await unitOfWork.AcquireLockAsync("inside", TimeSpan.FromSeconds(10));

        // Reads, through the asynchronous API and the synchronous one.
        Assert.That(await products.GetAsync("a"), Is.Not.Null);
        Assert.That(synchronous.Get("a"), Is.Not.Null);
        Assert.That(await products.CountAsync(), Is.EqualTo(2));
        Assert.That(synchronous.Count(), Is.EqualTo(2));
        Assert.That((await products.GetPagedAsync(new PageRequest(1, 1))).TotalCount, Is.EqualTo(2));
        Assert.That(await ((IAggregateReadRepository<Product>)products).MaxAsync(product => product.Name), Is.EqualTo("b"));
        Assert.That(await ((IGroupedReadRepository<Product>)products).GroupByAsync(product => product.Name, group => new { group.Key }),
            Has.Count.EqualTo(2));
        Assert.That(await ((IDistinctReadRepository<Product>)products).GetDistinctAsync(product => product.Name), Has.Count.EqualTo(2));
        var streamed = 0;
        await foreach (var _ in ((IStreamingReadRepository<Product>)products).GetStreamAsync())
        {
            streamed++;
        }

        Assert.That(streamed, Is.EqualTo(2));

        // Reads across a relation: the join of an include, and the keys a filter stands for.
        var joined = (await owners.GetAllAsync(new QueryOptions<WideOwner>().Include(owner => owner.Children))).ToList();
        Assert.That(joined.Single(owner => owner.Id == "with").Children, Has.Count.EqualTo(1));
        Assert.That(await owners.CountAsync(new QueryOptions<WideOwner>().Where(owner => owner.Children!.Any())), Is.EqualTo(1));

        // Writes that read first.
        Assert.That(await owners.DeleteManyAsync(owner => !owner.Children!.Any()), Is.EqualTo(1));
        Assert.That(await db.Resolve<IReturningUpdateRepository<Product, string>>()
            .UpdateAndGetAsync(product => product.Name == "a", product => new Product { Name = "c" }), Has.Count.EqualTo(1));
        var upserts = db.Resolve<IUpsertRepository<Product, string>>();
        Assert.That((await upserts.UpsertAsync(new Product { Id = "b", Name = "d" })).Name, Is.EqualTo("d"));
        Assert.That(await upserts.InsertManyAsync([new Product { Id = "b", Name = "e" }, new Product { Id = "f", Name = "f" }], skipDuplicates: true),
            Is.EqualTo(1));
        var ticket = new Ticket { Title = "numbered, and dated by the server's clock" };
        await tickets.AddAsync(ticket);
        await unitOfWork.CommitAsync();
        Assert.That(ticket.Number, Is.EqualTo(1));
        await unitOfWork.CommitTransactionAsync();

        Assert.That(_sent.Where(sent => !sent.OnPrimary).Select(sent => sent.Name), Is.Empty, "commands the secondary got");
        Assert.That(await Stored(), Is.EquivalentTo(new[] { "a", "b", "f" }));
    }

    [Test]
    public async Task A_transaction_that_rolls_back_leaves_nothing_and_the_next_one_reads_the_primary_too()
    {
        using var db = Open("readPreference=secondary");
        await PrimaryHas("before");
        var unitOfWork = UnitOfWork(db);
        await unitOfWork.BeginTransactionAsync();
        await Products(db).AddAsync(new Product { Id = "undone", Name = "undone" });
        await unitOfWork.CommitAsync();
        Assert.That(await Products(db).CountAsync(), Is.EqualTo(2));
        await unitOfWork.RollbackTransactionAsync();

        Assert.That(await InsertAndListAsync(db, "kept"), Is.EquivalentTo(new[] { "before", "kept" }), "in the same session");
        Assert.That(_sent.Select(sent => sent.OnPrimary), Is.All.True);
    }

    [Test]
    public async Task A_read_outside_the_transaction_still_goes_where_its_client_sends_it()
    {
        using var db = Open("readPreference=secondary");
        await PrimaryHas("before");
        await UnitOfWork(db).BeginTransactionAsync();
        Assert.That(await Products(db).CountAsync(), Is.EqualTo(1), "the transaction reads the primary");

        using var other = db.NewScope();
        Assert.That(await other.ServiceProvider.GetRequiredService<IAsyncRepository<Product, string>>().CountAsync(), Is.Zero,
            "and another unit of work the secondary");
        await UnitOfWork(db).RollbackTransactionAsync();
    }

    [Test]
    public async Task A_read_after_the_transaction_waits_for_the_secondary_to_have_what_it_wrote()
    {
        using var db = Open("readPreference=secondary");
        await InsertAndListAsync(db, "inside");
        _sent.Clear();

        var read = Products(db).GetAllAsync();
        await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(1)));
        Assert.That(read.IsCompleted, Is.False, "the secondary does not have it yet");

        await _set.CatchUpAsync(_primary.DatabaseNamespace.DatabaseName, nameof(Product), "inside");
        Assert.That((await read.WaitAsync(TimeSpan.FromSeconds(30))).Select(product => product.Id), Is.EqualTo(new[] { "inside" }));
        Assert.That(_sent.Select(sent => (sent.Name, sent.OnPrimary)), Is.EqualTo(new[] { ("aggregate", false) }), "the secondary answered");
    }

    // ---------------------------------------------------------------- what a transaction keeps of its client's settings

    [TestCase("readConcernLevel=majority&w=majority", "majority", "majority")]
    [TestCase("readConcernLevel=snapshot&w=1", "snapshot", 1)]
    [TestCase("readConcernLevel=local", "local", null)]
    public async Task A_transaction_begins_and_commits_at_the_concerns_its_client_asks_for(string concerns, string level, object? acknowledged)
    {
        using var db = Open("readPreference=secondary&" + concerns);
        await PrimaryHas("before");

        Assert.That(await InsertAndListAsync(db, "inside"), Is.EquivalentTo(new[] { "before", "inside" }));

        Assert.That(_sent.First().Body["readConcern"], Is.EqualTo(new BsonDocument("level", level)));
        var commit = Sent("commitTransaction").Single();
        Assert.That(commit.TryGetValue("writeConcern", out var concern) ? concern["w"] : null,
            Is.EqualTo(acknowledged is null ? null : BsonValue.Create(acknowledged)));
    }

    [Test]
    public async Task A_client_that_reads_whatever_is_available_reads_and_writes_in_a_transaction_and_after_it()
    {
        using var db = Open("readPreference=secondary&readConcernLevel=available");
        await PrimaryHas("before");

        Assert.That(await InsertAndListAsync(db, "inside"), Is.EquivalentTo(new[] { "before", "inside" }));
        Assert.That(_sent.First().Body["readConcern"], Is.EqualTo(new BsonDocument("level", "local")),
            "the nearest level MongoDB takes in a transaction");

        _sent.Clear();
        Assert.That(await Products(db).CountAsync(), Is.Zero, "what the secondary has, without waiting: that is what 'available' asks for");
        Assert.That(_sent.Single().Body["readConcern"], Is.EqualTo(new BsonDocument("level", "available")));

        Assert.That(await InsertAndListAsync(db, "again"), Is.EquivalentTo(new[] { "before", "inside", "again" }), "and in the next transaction");
    }

    [Test]
    public async Task A_database_handle_that_reads_whatever_is_available_reads_after_a_transaction()
    {
        using var db = Open("", database => database.WithReadPreference(ReadPreference.Secondary).WithReadConcern(ReadConcern.Available));
        await PrimaryHas("before");

        Assert.That(await InsertAndListAsync(db, "inside"), Is.EquivalentTo(new[] { "before", "inside" }));
        Assert.That(await Products(db).CountAsync(), Is.Zero, "the secondary answered");
    }

    [Test]
    public async Task A_linearizable_client_is_refused_by_the_server_rather_than_given_less()
    {
        using var db = Open("readConcernLevel=linearizable");
        await UnitOfWork(db).BeginTransactionAsync();

        Assert.That(async () => await Products(db).CountAsync(),
            Throws.InstanceOf<MongoCommandException>().With.Message.Contains("'local' (default), 'majority' or 'snapshot'"));
    }

    [Test]
    public async Task A_client_that_reads_from_the_primary_sends_what_it_always_sent()
    {
        using var db = Open("");
        await PrimaryHas("before");

        Assert.That(await InsertAndListAsync(db, "inside"), Is.EquivalentTo(new[] { "before", "inside" }));

        Assert.That(_sent.Select(sent => (sent.Name, sent.OnPrimary)),
            Is.EqualTo(new[] { ("insert", true), ("aggregate", true), ("commitTransaction", true) }));
        Assert.That(_sent.First().Body["startTransaction"].ToBoolean(), Is.True);
        Assert.That(_sent.SelectMany(sent => sent.Body.Names).Intersect(["$readPreference", "readConcern", "writeConcern"]), Is.Empty,
            "nothing the client did not ask for");

        // The session stays causally consistent: the read after the transaction asks for its writes.
        _sent.Clear();
        Assert.That(await Products(db).CountAsync(), Is.EqualTo(2));
        Assert.That(_sent.Single().Body["readConcern"].AsBsonDocument.Names, Is.EqualTo(new[] { "afterClusterTime" }));
    }

    // ---------------------------------------------------------------- the unique indexes a batch skips duplicates by

    [Test]
    public async Task Skipping_duplicates_in_a_transaction_knows_a_unique_index_a_lagging_secondary_does_not_have()
    {
        using var db = Open("readPreference=secondary");
        await AssertTheTakenNameIsLeftOut(db);
    }

    [Test]
    public async Task Skipping_duplicates_in_a_transaction_knows_it_when_only_the_database_handle_reads_from_secondaries()
    {
        using var db = Open("", database => database.WithReadPreference(ReadPreference.Secondary));
        await AssertTheTakenNameIsLeftOut(db);
    }

    private async Task AssertTheTakenNameIsLeftOut(MongoTestDatabase db)
    {
        await PrimaryHas("taken");
        await _set.CatchUpAsync(_primary.DatabaseNamespace.DatabaseName, nameof(Product), "taken");
        await _primary.GetCollection<Product>(nameof(Product)).Indexes.CreateOneAsync(new CreateIndexModel<Product>(
            Builders<Product>.IndexKeys.Ascending(product => product.Name), new CreateIndexOptions { Unique = true, Name = "ux_product_name" }));
        var behind = await db.Database.WithReadPreference(ReadPreference.Secondary).GetCollection<Product>(nameof(Product)).Indexes.ListAsync();
        Assert.That((await behind.ToListAsync()).Select(index => index["name"].AsString), Is.EqualTo(new[] { "_id_" }),
            "the secondary has the collection, and not the index");

        var unitOfWork = UnitOfWork(db);
        await unitOfWork.BeginTransactionAsync();
        var inserted = await db.Resolve<IUpsertRepository<Product, string>>().InsertManyAsync(
            [new Product { Id = "again", Name = "taken" }, new Product { Id = "free", Name = "free" }], skipDuplicates: true);
        await unitOfWork.CommitTransactionAsync();

        Assert.That(inserted, Is.EqualTo(1));
        Assert.That(await Stored(), Is.EquivalentTo(new[] { "taken", "free" }));
    }
}
