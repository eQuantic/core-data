using System.Net.Sockets;
using eQuantic.Core.Data.Cassandra.Extensions;
using eQuantic.Core.Data.Cassandra.Migration;
using eQuantic.Core.Data.Cassandra.Repository;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>A clustered row whose table the migrations of these tests evolve.</summary>
public sealed class Waybill : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public int Leg { get; set; }

    public string Carrier { get; set; } = "";

    public int Stops { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A row whose table the migrations of these tests create, with its search index.</summary>
public sealed class Crate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Label { get; set; } = "";
}

/// <summary>A row numbered by a sequence, whose table the provider creates by itself.</summary>
public sealed class Docket : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public long Number { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     A migration whose steps a test states. It declares none unless one does: the assembly scan of every test database
///     finds it too, and records it empty.
/// </summary>
[Migration("Late answers", 2026, 12, 26, 0, 0, 0)]
public sealed class LateAnswersMigration : Data.Migration.Migration
{
    internal static readonly AsyncLocal<Action<IMigrationBuilder>?> Steps = new();

    public override void Up(IMigrationBuilder migration) => Steps.Value?.Invoke(migration);
}

/// <summary>A change a migration makes to the tables of these tests, and how the cluster shows it was made.</summary>
/// <param name="Name">What the change is.</param>
/// <param name="Declare">The migration's step.</param>
/// <param name="Evidence">A query that answers a row once the change is made (or none, for <paramref name="Removes" />).</param>
/// <param name="Removes">Whether the change takes away what <paramref name="Evidence" /> finds.</param>
public sealed record LateChange(string Name, Action<IMigrationBuilder> Declare, string Evidence, bool Removes = false)
{
    public override string ToString() => Name;
}

/// <summary>
///     Migrations against a real cluster that answers late: the server's container is paused, so what is sent meanwhile is
///     run once it resumes, as on a node too loaded to answer in time. A migration waits longer than the session does for a
///     query, and one whose change landed after the client stopped waiting runs again and is recorded.
/// </summary>
[TestFixture]
public sealed class CassandraMigrationTimeoutTests : CassandraIntegrationTest
{
    /// <summary>How long a client that will not wait waits.</summary>
    private static readonly TimeSpan Impatience = TimeSpan.FromSeconds(1);

    /// <summary>How long the server answers nothing.</summary>
    private static readonly TimeSpan Late = TimeSpan.FromSeconds(3);

    private static readonly Guid Known = Guid.Parse("5f0c8a52-7f0e-4f0e-9c0a-6c1d1f0b7a11");

    private static readonly LateChange[] SchemaChanges =
    [
        new("EnsureCollection", migration => migration.For<Crate>(crate => crate.EnsureCollection()),
            "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ? AND table_name = 'crates'"),
        new("Index", migration => migration.For<Waybill>(waybill => waybill.Index(x => x.Carrier)),
            "SELECT index_name FROM system_schema.indexes WHERE keyspace_name = ? AND table_name = 'waybills'"),
        new("AddField", migration => migration.For<Waybill>(waybill => waybill.AddField(x => x.Stops)),
            Column("stops")),
        new("DropField", migration => migration.For<Waybill>(waybill => waybill.DropField("legacy")),
            Column("legacy"), Removes: true),
        new("RenameField", migration => migration.For<Waybill>(waybill => waybill.RenameField(x => x.Leg, "Stage")),
            Column("stage")),
        new("DropCollection", migration => migration.For<Waybill>(waybill => waybill.DropCollection("waybills")),
            "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ? AND table_name = 'waybills'", Removes: true),
    ];

    private static readonly LateChange[] Changes =
    [
        .. SchemaChanges,
        new("Update", migration => migration.For<Waybill>(waybill =>
                waybill.Update(x => x.Id == Known && x.Leg == 1, set => set.Set(x => x.Carrier, "late"))),
            $"SELECT carrier FROM waybills WHERE id = {Known} AND leg = 1 AND carrier = 'late' ALLOW FILTERING"),
        new("Run", migration => migration.Run((context, _) =>
                context.AsCassandra().ExecuteAsync("CREATE TABLE by_hand (id int PRIMARY KEY)")),
            "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ? AND table_name = 'by_hand'"),
    ];

    private static string Column(string name) =>
        $"SELECT column_name FROM system_schema.columns WHERE keyspace_name = ? AND table_name = 'waybills' AND column_name = '{name}'";

    private static void Configure(CassandraModelBuilder builder) => builder
        .Entity<Waybill>(entity => entity.Table("waybills").PartitionKey(x => x.Id).ClusteringKey(x => x.Leg))
        .Entity<Crate>(entity => entity.Table("crates").PartitionKey(x => x.Id).SearchIndex(x => x.Label))
        .Entity<Docket>(entity => entity.Table("dockets").PartitionKey(x => x.Id).Generated(x => x.Number));

    [TestCaseSource(nameof(Changes))]
    public async Task A_step_waits_longer_than_the_session_waits_for_a_query(LateChange change)
    {
        using var db = await NewWaybillsAsync();
        using var impatient = new ImpatientSession(db.Keyspace);
        var executor = new CassandraMigrationExecutor(impatient.Session, db.Resolve<CassandraModel>());

        await using (await CassandraTestServer.StallAsync(Late))
        {
            await executor.ApplyAsync(Operations(change.Declare));
        }

        Assert.That(await MadeAsync(db, change), Is.True);
    }

    [Test]
    public async Task A_step_waits_on_a_connection_that_is_not_in_the_keyspace_yet()
    {
        using var db = await NewWaybillsAsync();
        using var impatient = new ImpatientSession(db.Keyspace);
        var executor = new CassandraMigrationExecutor(impatient.Session, db.Resolve<CassandraModel>());
        var update = Changes.Single(change => change.Name == "Update");

        await using (await CassandraTestServer.StallAsync(Late))
        {
            // The driver takes a node's connections in turn, and tells each the keyspace (USE) before its first statement:
            // a query of its own, which waits as long as the session does.
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => executor.ApplyAsync(Operations(update.Declare))));
        }

        Assert.That(await MadeAsync(db, update), Is.True);
    }

    [Test]
    public async Task A_step_whose_connection_closes_before_the_answer_is_not_sent_again()
    {
        using var db = await NewWaybillsAsync();
        using var impatient = new ImpatientSession(db.Keyspace, heartbeat: TimeSpan.FromMilliseconds(500));
        var executor = new CassandraMigrationExecutor(impatient.Session, db.Resolve<CassandraModel>());
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            impatient.Session.ExecuteAsync(new SimpleStatement("SELECT id FROM waybills")))); // Every connection is in the keyspace.

        await using (await CassandraTestServer.StallAsync(Late))
        {
            // The heartbeat gets no answer either, and the driver closes the connection. The error itself, not the
            // NoHostAvailableException of a driver that went on to ask every other node.
            Assert.That(() => executor.ApplyAsync(Operations(Changes[0].Declare)), Throws.InstanceOf<SocketException>());
        }
    }

    [Test]
    public async Task The_history_waits_longer_than_the_session_waits_for_a_query()
    {
        using var db = await NewWaybillsAsync();
        using var impatient = new ImpatientSession(db.Keyspace);
        var history = new CassandraMigrationHistory(impatient.Session);

        await using (await CassandraTestServer.StallAsync(Late))
        {
            await history.EnsureCreatedAsync();
        }

        await using (await CassandraTestServer.StallAsync(Late))
        {
            await history.RecordAsync(new AppliedMigration("late", "Late", DateTime.UtcNow, DateTime.UtcNow));
        }

        await using (await CassandraTestServer.StallAsync(Late))
        {
            Assert.That(await history.GetAppliedIdsAsync(), Is.EqualTo(new[] { "late" }));
        }
    }

    [Test]
    public async Task The_providers_own_tables_and_the_keyspace_wait_longer_than_the_session_waits_for_a_query()
    {
        using var db = await NewWaybillsAsync();
        using var impatient = new ImpatientSession(db.Keyspace);
        var keyspace = db.Keyspace + "_n";

        await using (await CassandraTestServer.StallAsync(Late))
        {
            await Task.WhenAll(
                CassandraNamedLocks.EnsureTableAsync(impatient.Session, null),
                CassandraServiceCollectionExtensions.CreateKeyspaceAsync(impatient.Session, keyspace, 1, null));
        }

        Assert.That((await db.Session.ExecuteAsync(new SimpleStatement(
            "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ? AND table_name = ?",
            db.Keyspace, CassandraNamedLocks.TableName))).Any(), Is.True);
        Assert.That((await db.Session.ExecuteAsync(new SimpleStatement(
            "SELECT keyspace_name FROM system_schema.keyspaces WHERE keyspace_name = ?", keyspace))).Any(), Is.True);
        await db.Session.ExecuteAsync(new SimpleStatement($"DROP KEYSPACE {keyspace}").SetReadTimeoutMillis(60_000));
    }

    [TestCaseSource(nameof(SchemaChanges))]
    public async Task A_migration_whose_change_landed_after_the_client_stopped_waiting_runs_again_and_is_recorded(LateChange change)
    {
        var options = new CassandraMigrationOptions();
        using var db = await NewWaybillsAsync(services =>
        {
            services.AddSingleton(options);
            services.AddCassandraMigrations(source => source.Add<LateAnswersMigration>());
        });
        IAsyncDisposable? stall = null;
        LateAnswersMigration.Steps.Value = migration =>
        {
            // The cluster stops answering between the start of the run and the change, the first time only.
            migration.Run(async (_, _) =>
            {
                if (stall is null)
                {
                    options.StatementTimeout = Impatience;
                    stall = await CassandraTestServer.StallAsync(Late);
                }
            });
            change.Declare(migration);
        };

        // The timeout itself, not the NoHostAvailableException of a driver that went on to ask every other node.
        Assert.That(() => db.Resolve<IMigrationRunner>().RunAsync(), Throws.InstanceOf<OperationTimedOutException>());
        await stall!.DisposeAsync();
        options.StatementTimeout = new CassandraMigrationOptions().StatementTimeout;
        Assert.That(await db.Resolve<IMigrationHistory>().GetAppliedIdsAsync(), Is.Empty, "the run failed before it recorded anything");
        Assert.That(() => MadeAsync(db, change), Is.True.After(15_000, 100), "the cluster made the change all the same");

        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.EqualTo(1));

        Assert.That(await db.Resolve<IMigrationHistory>().GetAppliedIdsAsync(), Has.Count.EqualTo(1));
        Assert.That(await MadeAsync(db, change), Is.True);
        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.Zero, "and nothing is pending any more");
    }

    [Test]
    public async Task A_step_refused_for_another_reason_still_fails()
    {
        using var db = await NewWaybillsAsync();
        await db.Session.ExecuteAsync(new SimpleStatement("ALTER TABLE waybills ADD stops text"));
        await db.Session.ExecuteAsync(new SimpleStatement("ALTER TABLE waybills ADD \"Quoted\" text"));
        var executor = new CassandraMigrationExecutor(db.Session, db.Resolve<CassandraModel>());

        Assert.Multiple(() =>
        {
            Assert.That(() => Apply(waybill => waybill.AddField(x => x.Stops)), Throws.InstanceOf<InvalidQueryException>(),
                "the column is there with another type");
            Assert.That(() => Apply(waybill => waybill.DropField("leg")), Throws.InstanceOf<InvalidQueryException>(),
                "a primary key column cannot go, and it is still there");
            Assert.That(() => Apply(waybill => waybill.RenameField("nowhere", "somewhere")), Throws.InstanceOf<InvalidQueryException>(),
                "neither name is there");
            Assert.That(() => Apply(waybill => waybill.RenameField("carrier", "legacy")), Throws.InstanceOf<InvalidQueryException>(),
                "both names are there");
            Assert.That(() => Apply(waybill => waybill.RenameField("\"Quoted\"", "legacy")), Throws.InstanceOf<InvalidQueryException>(),
                "a quoted name keeps its case, and the column is there under it");
        });

        Task Apply(Action<ICollectionMigration<Waybill>> step) => executor.ApplyAsync(Operations(migration => migration.For(step)));
    }

    [Test]
    public async Task The_registered_timeout_reaches_every_statement_the_registrations_make()
    {
        var options = new CassandraMigrationOptions();
        using var db = await NewWaybillsAsync(services =>
        {
            services.AddSingleton(options);
            services.AddCassandraMigrations(typeof(LateAnswersMigration).Assembly);
        });
        options.StatementTimeout = Impatience;
        await db.Resolve<IAsyncRepository<Docket, Guid>>().AddAsync(new Docket());

        await using (await CassandraTestServer.StallAsync(Late))
        {
            // All at once, each asked of the same stalled server by a session that itself waits for twelve seconds.
            var asked = new Dictionary<string, Task>
            {
                ["the executor"] = db.Resolve<IMigrationExecutor>().ApplyAsync(Operations(Changes[0].Declare)),
                ["the history"] = db.Resolve<IMigrationHistory>().EnsureCreatedAsync(),
                ["the table of the named locks"] = db.Resolve<ILockingUnitOfWork>().AcquireLockAsync("late", TimeSpan.FromSeconds(30)),
                ["the table of the sequences"] = db.Resolve<CassandraDefaultUnitOfWork>().CommitAsync(),
            };
            Assert.Multiple(() =>
            {
                foreach (var (who, task) in asked)
                {
                    Assert.That(() => task, Throws.InstanceOf<OperationTimedOutException>(), who);
                }
            });
        }
    }

    private static IReadOnlyList<MigrationOperation> Operations(Action<IMigrationBuilder> declare)
    {
        var builder = new MigrationBuilder();
        declare(builder);
        return builder.Operations;
    }

    /// <summary>A keyspace with the waybills' table as an earlier version of the model left it.</summary>
    private static async Task<CassandraTestDatabase> NewWaybillsAsync(Action<IServiceCollection>? configure = null)
    {
        var db = new CassandraTestDatabase(CassandraTestServer.Host, CassandraTestServer.Port, "ks_" + Guid.NewGuid().ToString("N"),
            Configure, [], configure);
        await db.Session.ExecuteAsync(new SimpleStatement(
            "CREATE TABLE waybills (id uuid, leg int, carrier text, legacy text, PRIMARY KEY (id, leg))").SetReadTimeoutMillis(60_000));
        return db;
    }

    private static async Task<bool> MadeAsync(CassandraTestDatabase db, LateChange change)
    {
        var evidence = change.Evidence.Contains('?') ? new SimpleStatement(change.Evidence, db.Keyspace) : new SimpleStatement(change.Evidence);
        return (await db.Session.ExecuteAsync(evidence)).Any() != change.Removes;
    }

    /// <summary>A session of its own cluster over a keyspace, which waits for an answer no longer than <see cref="Impatience" />.</summary>
    private sealed class ImpatientSession(string keyspace, TimeSpan? heartbeat = null) : IDisposable
    {
        public ISession Session { get; } = Cluster.Builder()
            .AddContactPoint(CassandraTestServer.Host).WithPort(CassandraTestServer.Port)
            .WithSocketOptions(new SocketOptions().SetReadTimeoutMillis((int)Impatience.TotalMilliseconds))
            .WithPoolingOptions(new PoolingOptions().SetHeartBeatInterval(
                (int)(heartbeat?.TotalMilliseconds ?? PoolingOptions.DefaultHeartBeatInterval)))
            .Build()
            .Connect(keyspace);

        public void Dispose() => Session.Cluster.Dispose();
    }
}

/// <summary>What a migration's timeout may be.</summary>
[TestFixture]
public sealed class CassandraMigrationOptionsTests
{
    [Test]
    public void A_statement_waits_two_minutes_by_default() =>
        Assert.That(new CassandraMigrationOptions().StatementTimeout, Is.EqualTo(TimeSpan.FromMinutes(2)));

    [Test]
    public void A_timeout_the_driver_would_read_as_another_is_refused()
    {
        var options = new CassandraMigrationOptions();

        Assert.Multiple(() =>
        {
            Assert.That(() => options.StatementTimeout = TimeSpan.Zero, Throws.InstanceOf<ArgumentOutOfRangeException>(),
                "the driver would wait as long as the session's");
            Assert.That(() => options.StatementTimeout = Timeout.InfiniteTimeSpan, Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => options.StatementTimeout = TimeSpan.FromTicks(1), Throws.InstanceOf<ArgumentOutOfRangeException>(),
                "less than the millisecond it counts in");
            Assert.That(() => options.StatementTimeout = TimeSpan.FromDays(30), Throws.InstanceOf<ArgumentOutOfRangeException>(),
                "more milliseconds than it can count");
            Assert.That(options.StatementTimeout, Is.EqualTo(TimeSpan.FromMinutes(2)), "a refused value changes nothing");
        });
    }
}
