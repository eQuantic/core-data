using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.MongoDb.Extensions;
using eQuantic.Core.Data.MongoDb.Migration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>
///     A migration of an application that writes with <c>w=1</c>, on real replica sets. A write the primary alone has is gone
///     when another node is elected, so a step or a record that did not wait for a majority goes without the other: the
///     migration is recorded and its change is not there, or it is there and runs again.
/// </summary>
[TestFixture]
public sealed class MongoMigrationFailoverTests
{
    private readonly MongoLaggingReplicaSet _lagging = new(voting: true);

    [OneTimeSetUp]
    public Task StartAsync() => _lagging.StartAsync();

    [OneTimeTearDown]
    public async Task StopAsync() => await _lagging.DisposeAsync();

    // ---------------------------------------------------------------- the primary is lost

    [Test]
    public async Task A_step_the_lost_primary_alone_had_is_not_recorded_without_it()
    {
        await using var set = await StartThreeAsync();
        var failedOver = new TaskCompletionSource();
        using var db = await OpenAsync(set, migration => migration
            .Run((_, _) => failedOver.Task.IsCompleted ? Task.CompletedTask : set.LagAsync())
            .For<Voucher>(voucher => voucher.Update(x => x.Series == "a", update => update.Set(x => x.Series, "z")))
            .Run((_, _) => failedOver.Task)); // Where a step that did not wait for a majority goes on to, and is recorded after.

        var run = AttemptAsync(db);
        await LoseThePrimaryOnceItHasAsync(set, db, (Made: true, Recorded: false));
        failedOver.SetResult();
        await run;

        Assert.That(await StateAsync(set, db), Is.EqualTo((Made: false, Recorded: false)), "the change was lost with the primary, and so is the record");

        Assert.That(await AttemptAsync(db), Is.EqualTo(1), "the next run applies it");
        Assert.That(await StateAsync(set, db), Is.EqualTo((Made: true, Recorded: true)));
    }

    [Test]
    public async Task A_record_the_lost_primary_alone_had_is_written_again_on_the_elected_one()
    {
        await using var set = await StartThreeAsync();
        var runs = 0;
        using var db = await OpenAsync(set, migration => migration
            .For<Voucher>(voucher => voucher.Update(x => x.Series == "a", update => update.Set(x => x.Series, "z")))
            .Run((_, _) => runs++ == 0 ? set.LagAsync() : Task.CompletedTask));

        var run = AttemptAsync(db);
        await LoseThePrimaryOnceItHasAsync(set, db, (Made: true, Recorded: true));

        Assert.That(await run, Is.EqualTo(1));
        Assert.That(await StateAsync(set, db), Is.EqualTo((Made: true, Recorded: true)), "the change outlived the primary, and so did the record");
        Assert.That(await AttemptAsync(db), Is.Zero, "nothing is pending");
        Assert.That(runs, Is.EqualTo(1));
    }

    /// <summary>
    ///     Kills the primary once it has what no other node has, and a second later: a write that asks for no more than the
    ///     primary is long acknowledged by then, and one that asks for a majority still waits.
    /// </summary>
    private static async Task LoseThePrimaryOnceItHasAsync(MongoLaggingReplicaSet set, MongoTestDatabase db, (bool Made, bool Recorded) state)
    {
        Assert.That(() => StateAsync(set, db), Is.EqualTo(state).After(60_000, 50), "the primary alone has it");
        await Task.Delay(TimeSpan.FromSeconds(1));
        await set.FailOverAsync();
    }

    private static async Task<MongoLaggingReplicaSet> StartThreeAsync()
    {
        var set = new MongoLaggingReplicaSet(voting: true, secondaries: 2);
        await set.StartAsync();
        set.EnsureAvailable();
        await set.CatchUpAsync();
        return set;
    }

    private static async Task<MongoTestDatabase> OpenAsync(MongoLaggingReplicaSet set, Action<IMigrationBuilder> steps)
    {
        var db = new MongoTestDatabase(set.Client("w=1"), "test_" + Guid.NewGuid().ToString("N"), [],
            services => services.AddMongoMigrations(source => source.Add(new RerunMigration { Steps = steps })));
        await db.Database.GetCollection<BsonDocument>("vouchers").WithWriteConcern(WriteConcern.WMajority)
            .InsertOneAsync(new BsonDocument { { "_id", "1" }, { "Series", "a" } });
        return db;
    }

    /// <summary>A run of the registered runner, with its lock: how many migrations it applied, or null when it failed.</summary>
    private static async Task<int?> AttemptAsync(MongoTestDatabase db)
    {
        using var scope = db.NewScope();
        using var limit = new CancellationTokenSource(4 * Patience);
        try
        {
            return await scope.ServiceProvider.GetRequiredService<IMigrationRunner>().RunAsync(limit.Token);
        }
        catch (MongoException exception)
        {
            await TestContext.Out.WriteLineAsync($"The run failed: {exception.Message}");
            return null;
        }
    }

    private static async Task<(bool Made, bool Recorded)> StateAsync(MongoLaggingReplicaSet set, MongoTestDatabase db)
    {
        var elected = set.OnPrimaryNode(db.Database.DatabaseNamespace.DatabaseName);
        return (await elected.GetCollection<BsonDocument>("vouchers").Find(new BsonDocument("Series", "z")).AnyAsync(),
            await elected.GetCollection<BsonDocument>(MongoMigrationHistory.DefaultCollectionName).Find(FilterDefinition<BsonDocument>.Empty).AnyAsync());
    }

    // ---------------------------------------------------------------- no majority answers

    private static IEnumerable<RerunStep> Steps =>
    [
        .. MongoMigrationRerunTests.Steps,
        new("Run, a write through the handle", migration => migration.Run((context, cancellationToken) => context.AsMongo().Database
            .GetCollection<BsonDocument>("vouchers").InsertOneAsync(new BsonDocument("_id", "3"), cancellationToken: cancellationToken))),
        new("Run, a command through the handle", migration => migration.Run((context, cancellationToken) =>
            context.AsMongo().Database.CreateCollectionAsync("stubs", cancellationToken: cancellationToken))),
    ];

    [TestCaseSource(nameof(Steps))]
    public async Task A_step_is_not_done_until_a_majority_has_it(RerunStep step)
    {
        var database = await NewVouchersAsync();
        bool started = false, wentOn = false;

        Assert.That(() => ApplyAsync(database, migration =>
        {
            migration.Run(async (_, _) =>
            {
                await _lagging.LagAsync();
                started = true;
            });
            step.Declare(migration);
            migration.Run((_, _) =>
            {
                wentOn = true;
                return Task.CompletedTask;
            });
        }), Throws.InstanceOf<MongoServerException>().And.Matches<MongoServerException>(StoppedWaiting));
        Assert.That((started, wentOn), Is.EqualTo((true, false)), "it is the step that waited, and the one after it did not start");
    }

    [Test]
    public async Task A_migration_is_not_recorded_until_a_majority_has_the_record()
    {
        var database = await NewVouchersAsync();
        await _lagging.LagAsync();
        var history = new MongoMigrationHistory(database);
        using var limit = new CancellationTokenSource(Patience);

        Assert.That(() => history.EnsureCreatedAsync(limit.Token), Throws.InstanceOf<MongoServerException>().And.Matches<MongoServerException>(StoppedWaiting));
        Assert.That(() => history.RecordAsync(new AppliedMigration("20261226000001_Recorded", "Recorded", DateTime.UtcNow, DateTime.UtcNow), limit.Token),
            Throws.InstanceOf<MongoServerException>().And.Matches<MongoServerException>(StoppedWaiting));
    }

    [Test]
    public async Task A_step_found_made_is_not_passed_over_until_a_majority_has_it()
    {
        var database = await NewVouchersAsync();
        await _lagging.LagAsync();
        await database.CreateCollectionAsync("coupons"); // What an earlier run left, on the primary alone.
        await database.RenameCollectionAsync("vouchers", "slips");

        Assert.Multiple(() =>
        {
            Assert.That(() => ApplyAsync(database, migration => migration.For<Coupon>(coupon => coupon.EnsureCollection())),
                Throws.InstanceOf<MongoServerException>().And.Matches<MongoServerException>(StoppedWaiting));
            Assert.That(() => ApplyAsync(database, migration => migration.For<Voucher>(voucher => voucher.RenameCollection("vouchers", "slips"))),
                Throws.InstanceOf<MongoServerException>().And.Matches<MongoServerException>(StoppedWaiting));
        });
    }

    [Test]
    public async Task A_run_that_waits_for_a_majority_stops_when_it_is_cancelled()
    {
        var database = await NewVouchersAsync("w=1");
        using var limit = new CancellationTokenSource();

        var run = ApplyAsync(database, migration => migration
            .Run(async (_, _) =>
            {
                await _lagging.LagAsync();
                limit.CancelAfter(TimeSpan.FromSeconds(1));
            })
            .For<Voucher>(voucher => voucher.RenameCollection("vouchers", "slips")), limit.Token);

        Assert.That(() => run.WaitAsync(Patience), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task A_step_that_names_its_own_write_concern_gets_it()
    {
        var database = await NewVouchersAsync();

        await ApplyAsync(database, migration => migration
            .Run((_, _) => _lagging.LagAsync())
            .Run((context, cancellationToken) => context.AsMongo().Database.GetCollection<BsonDocument>("vouchers")
                .WithWriteConcern(WriteConcern.W1).InsertOneAsync(new BsonDocument("_id", "3"), cancellationToken: cancellationToken)));
    }

    /// <summary>
    ///     A database with the collection the steps evolve, on every node, through a client that waits a second at most. The
    ///     collection is empty: an index over documents is built by every voting node together, whatever the write concern.
    /// </summary>
    private async Task<IMongoDatabase> NewVouchersAsync(string options = "w=1&wtimeoutMS=1000")
    {
        _lagging.EnsureAvailable();
        await _lagging.CatchUpAsync();
        var database = _lagging.Client(options).GetDatabase("test_" + Guid.NewGuid().ToString("N"));
        await database.CreateCollectionAsync("vouchers");
        return database;
    }

    private static async Task ApplyAsync(IMongoDatabase database, Action<IMigrationBuilder> steps, CancellationToken cancellationToken = default)
    {
        var builder = new MigrationBuilder();
        steps(builder);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Patience);
        await new MongoMigrationExecutor(database).ApplyAsync(builder.Operations, limit.Token);
    }

    /// <summary>Whether the server made the write and stopped waiting for a majority after the client's <c>wtimeout</c>.</summary>
    private static bool StoppedWaiting(MongoServerException exception) => exception switch
    {
        MongoWriteException write => write.WriteConcernError is { Code: WriteConcernFailed },
        MongoWriteConcernException command => command.WriteConcernResult.Response["writeConcernError"]["code"] == WriteConcernFailed,
        _ => false,
    };

    private const int WriteConcernFailed = 64;

    /// <summary>How long a run may take before its test gives it up: one that waits for a majority with no limit never ends.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
}
