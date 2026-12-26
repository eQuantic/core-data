using System.Data.Common;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.MigrationTimeouts.Suite;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Migration;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>The row whose table the cut migrations evolve.</summary>
public sealed class Voyage : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 40)]
    public string Name { get; set; } = "";

    public int Stops { get; set; }

    [Facet(Length = 40)]
    public string? Log { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The voyages' table as an older model had it.</summary>
public sealed class VoyageBefore : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 20)]
    public string Name { get; set; } = "";

    [Facet(Length = 40)]
    public string? Legacy { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A row read in a declared order, which its table has an index for.</summary>
public sealed class Leg : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public int Position { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The legs' table before their order was declared.</summary>
public sealed class LegBefore : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public int Position { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A row the store numbers: on MariaDB its table needs a sequence first.</summary>
public sealed class Manifest : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [StoreGenerated]
    public long Number { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

public sealed class Port : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>References its port.</summary>
public sealed class Berth : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PortId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The berths' table before its reference was declared.</summary>
public sealed class BerthBefore : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PortId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>References itself, and the mate that references it.</summary>
public sealed class Sailor : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? CaptainId { get; set; }

    public Guid? MateId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

public sealed class Mate : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? SailorId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A step a migration is cut at, and how the server shows it was made.</summary>
/// <param name="Name">What the step is.</param>
/// <param name="Prepare">What is there before the migration.</param>
/// <param name="Step">The migration's step.</param>
/// <param name="Made">A query that counts something once the step is made (or nothing, for <paramref name="Removes" />).</param>
/// <param name="Removes">Whether the step takes away what <paramref name="Made" /> counts.</param>
/// <param name="Reading">Whether a session reading the table is what the step waits for, and not a lock over the whole server.</param>
public sealed record Cut(string Name, Action<IMigrationBuilder> Prepare, Action<IMigrationBuilder> Step, string Made, bool Removes = false,
    string? Reading = null)
{
    public override string ToString() => Name;
}

/// <summary>
///     A migration cut by its timeout, on the engines that keep each step of a migration that fails. The client walks away
///     from the step it waits for (it closes the connection, without asking the server to stop), the server finishes the step,
///     and the migration runs again.
/// </summary>
public abstract class CutMigrationTests : MigrationDatabaseSuite
{
    private static readonly Guid Known = Guid.Parse("5f0c8a52-7f0e-4f0e-9c0a-6c1d1f0b7a11");

    private static readonly Action<IMigrationBuilder> Voyages = migration => migration.For<Voyage>(voyage => voyage.EnsureCollection());

    private static readonly Action<IMigrationBuilder> OlderVoyages = migration => migration.For<VoyageBefore>(voyage => voyage.EnsureCollection());

    private static readonly Cut[] Cuts =
    [
        new("EnsureCollection", _ => { }, Voyages, Table("voyages")),
        new("EnsureCollection of a numbered row", _ => { }, migration => migration.For<Manifest>(manifest => manifest.EnsureCollection()),
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name LIKE 'manifests%'"),
        new("EnsureCollection at the index of its order", migration => migration.For<LegBefore>(leg => leg.EnsureCollection()),
            migration => migration.For<Leg>(leg => leg.EnsureCollection()), IndexNamed("ix_legs_clustering"), Reading: "legs"),
        new("EnsureCollection of a table that references one to come", _ => { }, BerthsThenPorts, Table("berths")),
        new("Index", Voyages, migration => migration.For<Voyage>(voyage => voyage.Index(x => x.Stops)), IndexNamed("ix_voyages_stops")),
        new("Index, descending and unique", Voyages, migration => migration.For<Voyage>(voyage => voyage.Index(x => x.Stops, true, true)),
            IndexNamed("ix_voyages_stops")),
        new("Index, unique with a filter", Voyages, migration => migration.For<Voyage>(voyage => voyage.Index(x => x.Stops,
            index => index.Unique().Filtered(x => x.Log == null))), IndexNamed("ix_voyages_stops")),
        new("CompositeIndex", Voyages, migration => migration.For<Voyage>(voyage => voyage.CompositeIndex(
            keys => keys.Descending(x => x.Stops).Ascending(x => x.Name))), IndexNamed("ix_voyages_stops_name")),
        new("AddField", OlderVoyages, migration => migration.For<Voyage>(voyage => voyage.AddField(x => x.Stops)), Column("stops")),
        new("DropField", OlderVoyages, migration => migration.For<Voyage>(voyage => voyage.DropField("legacy")), Column("legacy"), Removes: true),
        new("RenameField", OlderVoyages, migration => migration.For<Voyage>(voyage => voyage.RenameField("legacy", "log")), Column("log")),
        new("ResizeField", OlderVoyages, migration => migration.For<Voyage>(voyage => voyage.ResizeField(x => x.Name)),
            Column("name") + " AND character_maximum_length = 40"),
        new("ConvertField", Voyages, migration => migration.For<Voyage>(voyage => voyage.ConvertField(x => x.Stops,
            MigrationFieldType.Int32, MigrationFieldType.Int64)), Column("stops") + " AND data_type = 'bigint'"),
        new("RenameCollection", Voyages, migration => migration.For<Voyage>(voyage => voyage.RenameCollection("voyages", "journeys")), Table("journeys")),
        new("DropCollection", Voyages, migration => migration.For<Voyage>(voyage => voyage.DropCollection("voyages")), Table("voyages"), Removes: true),
        new("Update", Voyages, migration => migration.For<Voyage>(voyage => voyage.Update(x => x.Name == "",
            set => set.Set(x => x.Name, "unnamed"))), "SELECT COUNT(*) FROM voyages WHERE name = 'unnamed'"),
    ];

    private static string Table(string name) =>
        $"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = '{name}'";

    private static string Column(string name) =>
        $"SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = 'voyages' AND column_name = '{name}'";

    private static string IndexNamed(string name) =>
        $"SELECT COUNT(*) FROM information_schema.statistics WHERE table_schema = DATABASE() AND index_name = '{name}'";

    private static string ForeignKeys(string table) =>
        $"SELECT COUNT(*) FROM information_schema.referential_constraints WHERE constraint_schema = DATABASE() AND table_name = '{table}'";

    private static void BerthsThenPorts(IMigrationBuilder migration) => migration
        .For<Berth>(berth => berth.EnsureCollection())
        .For<Port>(port => port.EnsureCollection());

    protected override void Model(RelationalModelBuilder model) => model
        .Entity<Voyage>(voyage => voyage.Table("voyages"))
        .Entity<VoyageBefore>(voyage => voyage.Table("voyages"))
        .Entity<Leg>(leg => leg.Table("legs").ClusteringKey(x => x.Position, descending: true))
        .Entity<LegBefore>(leg => leg.Table("legs"))
        .Entity<Manifest>(manifest => manifest.Table("manifests"))
        .Entity<Port>(port => port.Table("ports"))
        .Entity<Berth>(berth => berth.Table("berths").ForeignKey<Port>(x => x.PortId, OnDelete.Cascade))
        .Entity<BerthBefore>(berth => berth.Table("berths"))
        .Entity<Sailor>(sailor => sailor.Table("sailors").ForeignKey<Sailor>(x => x.CaptainId).ForeignKey<Mate>(x => x.MateId))
        .Entity<Mate>(mate => mate.Table("mates").ForeignKey<Sailor>(x => x.SailorId));

    protected override string WithCommandTimeout(string connectionString, int seconds) =>
        new MySqlConnectionStringBuilder(connectionString) { DefaultCommandTimeout = (uint)seconds }.ConnectionString;

    private AbsenceRelay? _relay;

    [TearDown]
    public void EndRelay()
    {
        _relay?.Dispose();
        _relay = null;
    }

    /// <summary>
    ///     An application that gives a step a second, then closes the connection and leaves the server at it, which learns that
    ///     the client is gone when it answers.
    /// </summary>
    private ServiceProvider OpenAbsent(Action<IMigrationBuilder> steps) => OpenThroughRelay(
        new MySqlConnectionStringBuilder(WithCommandTimeout(Database, Impatience)) { CancellationTimeout = -1 }, steps,
        new RelationalMigrationOptions { CommandTimeout = TimeSpan.FromSeconds(Impatience) });

    private ServiceProvider OpenThroughRelay(MySqlConnectionStringBuilder way, Action<IMigrationBuilder> steps,
        RelationalMigrationOptions? options = null)
    {
        _relay = new AbsenceRelay(way.Server, (int)way.Port);
        way.Server = "127.0.0.1";
        way.Port = (uint)_relay.Port;
        return Open(way.ConnectionString, steps, options);
    }

    /// <summary>Holds back every change on the server, or those of a table that a session is reading.</summary>
    private Task<Held> HoldAsync(string? reading = null) => reading is null
        ? HoldAsync("FLUSH TABLES WITH READ LOCK", "UNLOCK TABLES")
        : HoldAsync($"START TRANSACTION; SELECT COUNT(*) FROM {reading}", "ROLLBACK");

    /// <summary>
    ///     Runs a migration that is cut where <paramref name="steps" /> calls for it, and answers the application, to run it
    ///     again, once the server has finished what the client gave up on.
    /// </summary>
    private async Task<ServiceProvider> CutAsync(Action<IMigrationBuilder, Action<IMigrationBuilder>> steps, string made, bool removes = false,
        string? reading = null)
    {
        Held? held = null;
        var application = OpenAbsent(migration => steps(migration, at => at.Run(async (_, _) => held ??= await HoldAsync(reading))));

        Assert.That(() => RunAsync(application), Throws.InstanceOf<DbException>(), "the client gave up");
        await held!.DisposeAsync();
        Assert.That(() => AnyAsync(made).GetAwaiter().GetResult(), Is.EqualTo(!removes).After(10_000, 100), "the server finished the step");
        Assert.That(await RecordedAsync(), Is.False, "nothing recorded the migration");
        return application;
    }

    [TestCaseSource(nameof(Cuts))]
    public async Task A_step_the_server_finished_after_the_client_gave_up_runs_again(Cut cut)
    {
        await PrepareAsync(cut.Prepare);
        if (cut.Name == "Update")
        {
            await ScalarAsync($"INSERT INTO voyages (id, name, stops) VALUES ('{Known}', '', 1)");
        }

        var application = await CutAsync((migration, here) =>
        {
            here(migration);
            cut.Step(migration);
        }, cut.Made, cut.Removes, cut.Reading);

        Assert.That(await RunAsync(application), Is.EqualTo(1));

        Assert.That(await RecordedAsync(), Is.True);
        Assert.That(await AnyAsync(cut.Made), Is.EqualTo(!cut.Removes));
        Assert.That(await RunAsync(application), Is.Zero);
    }

    [Test]
    public async Task A_migration_run_again_at_once_waits_for_the_server_to_finish()
    {
        await PrepareAsync(Voyages);
        Held? held = null;
        var application = OpenAbsent(migration => migration
            .Run(async (_, _) => held ??= await HoldAsync())
            .For<Voyage>(voyage => voyage.Index(x => x.Stops)));
        Assert.That(() => RunAsync(application), Throws.InstanceOf<DbException>());

        var again = RunAsync(application);
        await Task.Delay(TimeSpan.FromSeconds(2 * Impatience));
        Assert.That(again.IsCompleted, Is.False, "the session the client left still holds the run's lock");
        Assert.That(await AnyAsync(IndexNamed("ix_voyages_stops")), Is.False);
        await held!.DisposeAsync();

        Assert.That(await again, Is.EqualTo(1));
        Assert.That(await AnyAsync(IndexNamed("ix_voyages_stops")), Is.True);
    }

    [Test]
    public async Task A_migration_cut_between_two_tables_creates_the_foreign_key()
    {
        var application = await CutAsync((migration, here) =>
        {
            migration.For<Berth>(berth => berth.EnsureCollection());
            here(migration);
            migration.For<Port>(port => port.EnsureCollection());
        }, Table("ports"));

        Assert.That(await RunAsync(application), Is.EqualTo(1));

        await AssertBerthsReferencePortsAsync();
    }

    [Test]
    public async Task A_migration_cut_at_the_table_that_references_another_creates_the_foreign_key()
    {
        var application = await CutAsync((migration, here) =>
        {
            here(migration);
            BerthsThenPorts(migration);
        }, Table("berths"));

        Assert.That(await RunAsync(application), Is.EqualTo(1));

        await AssertBerthsReferencePortsAsync();
    }

    private async Task AssertBerthsReferencePortsAsync()
    {
        Assert.That(await ScalarAsync(ForeignKeys("berths")), Is.EqualTo(1));
        Assert.That(() => ScalarAsync($"INSERT INTO berths (id, port_id) VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}')"),
            Throws.InstanceOf<MySqlException>(), "a berth of no port");
        await ScalarAsync($"INSERT INTO ports (id) VALUES ('{Known}')");
        await ScalarAsync($"INSERT INTO berths (id, port_id) VALUES ('{Guid.NewGuid()}', '{Known}')");
        await ScalarAsync("DELETE FROM ports");
        Assert.That(await AnyAsync("SELECT COUNT(*) FROM berths"), Is.False, "the berth went with its port");
    }

    [Test]
    public async Task A_referenced_table_nobody_creates_is_refused_every_time()
    {
        var application = Open(Database, migration => migration.For<Berth>(berth => berth.EnsureCollection()));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.That(() => RunAsync(application), Throws.InvalidOperationException
                .With.Message.Contain("'berths'").And.Message.Contain("'ports'"));
            Assert.That(await RecordedAsync(), Is.False);
        }

        await PrepareAsync(migration => migration.For<Port>(port => port.EnsureCollection()));

        Assert.That(await RunAsync(application), Is.EqualTo(1));
        await AssertBerthsReferencePortsAsync();
    }

    [Test]
    public async Task A_view_does_not_stand_for_the_referenced_table()
    {
        Assert.That(() => RunAsync(Open(Database, migration => migration
                .For<Berth>(berth => berth.EnsureCollection())
                .Run(async (context, cancellationToken) =>
                {
                    await using var command = context.AsRelational().CreateCommand("CREATE VIEW ports AS SELECT id FROM berths");
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }))),
            Throws.InvalidOperationException.With.Message.Contain("'ports'"));
    }

    [TestCase("a Run step")]
    [TestCase("a rename")]
    public async Task A_referenced_table_a_later_step_brings_is_referenced(string how)
    {
        if (how == "a rename")
        {
            await ScalarAsync("CREATE TABLE harbours (id char(36) PRIMARY KEY)");
        }

        Assert.That(await RunAsync(Open(Database, migration =>
        {
            migration.For<Berth>(berth => berth.EnsureCollection());
            if (how == "a rename")
            {
                migration.For<Port>(port => port.RenameCollection("harbours", "ports"));
                return;
            }

            migration.Run(async (context, cancellationToken) =>
            {
                await using var command = context.AsRelational().CreateCommand("CREATE TABLE ports (id char(36) PRIMARY KEY)");
                await command.ExecuteNonQueryAsync(cancellationToken);
            });
        })), Is.EqualTo(1));

        await AssertBerthsReferencePortsAsync();
    }

    [Test]
    public async Task Tables_that_reference_themselves_and_each_other_are_created()
    {
        Assert.That(await RunAsync(Open(Database, migration => migration
            .For<Sailor>(sailor => sailor.EnsureCollection())
            .For<Mate>(mate => mate.EnsureCollection()))), Is.EqualTo(1));

        Assert.That(await ScalarAsync(ForeignKeys("sailors")), Is.EqualTo(2));
        Assert.That(await ScalarAsync(ForeignKeys("mates")), Is.EqualTo(1));
        foreach (var column in new[] { "captain_id", "mate_id" })
        {
            Assert.That(() => ScalarAsync($"INSERT INTO sailors (id, {column}) VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}')"),
                Throws.InstanceOf<MySqlException>(), column);
        }
    }

    [Test]
    public async Task A_table_that_was_there_is_left_as_it_is()
    {
        await PrepareAsync(migration => migration.For<BerthBefore>(berth => berth.EnsureCollection()));

        Assert.That(await RunAsync(Open(Database, BerthsThenPorts)), Is.EqualTo(1));

        Assert.That(await ScalarAsync(ForeignKeys("berths")), Is.Zero);
    }

    [TestCase(0)]
    [TestCase(1)]
    public async Task The_sessions_foreign_key_checks_are_left_as_they_were(int checks)
    {
        var after = -1;
        await RunAsync(Open(Database, migration =>
        {
            migration.Run(async (context, cancellationToken) =>
            {
                await using var command = context.AsRelational().CreateCommand($"SET foreign_key_checks = {checks}");
                await command.ExecuteNonQueryAsync(cancellationToken);
            });
            BerthsThenPorts(migration);
            migration.Run(async (context, cancellationToken) =>
            {
                await using var command = context.AsRelational().CreateCommand("SELECT @@foreign_key_checks");
                after = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
            });
        }));

        Assert.That(after, Is.EqualTo(checks));
    }

    [Test]
    public async Task A_table_that_cannot_be_created_leaves_the_sessions_foreign_key_checks_on()
    {
        // A constraint's name is the schema's: the berths' own is taken.
        await ScalarAsync("CREATE TABLE harbours (id char(36) PRIMARY KEY)");
        await ScalarAsync("CREATE TABLE piers (id char(36) PRIMARY KEY, harbour_id char(36), " +
                          "CONSTRAINT fk_berths_ports_port_id FOREIGN KEY (harbour_id) REFERENCES harbours (id))");
        var application = Open(
            new MySqlConnectionStringBuilder(Database) { ConnectionReset = false, MaximumPoolSize = 1 }.ConnectionString, BerthsThenPorts);

        Assert.That(() => RunAsync(application), Throws.InstanceOf<MySqlException>().With.Message.Contain("berths"));

        // The pool's one connection, which the run gave back.
        await using var connection = await application.GetRequiredService<DbDataSource>().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@foreign_key_checks";
        Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync()), Is.EqualTo(1));
    }

    [Test]
    public async Task A_table_that_cannot_be_created_says_why_when_the_session_ends_with_it()
    {
        Held? held = null;
        string? session = null;
        var run = RunAsync(OpenThroughRelay(new MySqlConnectionStringBuilder(Database), migration =>
        {
            migration.Run(async (context, cancellationToken) =>
            {
                await using var command = context.AsRelational().CreateCommand("SELECT CONNECTION_ID()");
                session = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken));
                held = await HoldAsync();
            });
            BerthsThenPorts(migration);
        }));
        Assert.That(() => held is null ? 0 : ScalarAsync(
                $"SELECT COUNT(*) FROM information_schema.processlist WHERE id = {session} AND info LIKE 'CREATE TABLE%berths%'").GetAwaiter().GetResult(),
            Is.EqualTo(1).After(10_000, 100), "the table waits to be created");

        // The server answers that the statement was interrupted, and nothing after it.
        _relay!.EndsWithNextAnswer = true;
        await ScalarAsync($"KILL QUERY {session}");

        Assert.That(async () => await run, Throws.InstanceOf<MySqlException>()
            .With.Property(nameof(MySqlException.ErrorCode)).EqualTo(MySqlErrorCode.QueryInterrupted));
    }

    private static readonly Action<IMigrationBuilder> OverStops =
        migration => migration.For<Voyage>(voyage => voyage.Index(x => x.Stops, index => index.Named("ix_v")));

    private static readonly Action<IMigrationBuilder> OverOpenStops =
        migration => migration.For<Voyage>(voyage => voyage.Index(x => x.Stops, index => index.Unique().Named("ix_v").Filtered(x => x.Log == null)));

    private static readonly Action<IMigrationBuilder> OverStopsAndName =
        migration => migration.For<Voyage>(voyage => voyage.CompositeIndex(keys => keys.Ascending(x => x.Stops).Ascending(x => x.Name),
            index => index.Named("ix_v")));

    private static IEnumerable<TestCaseData> OtherIndexes()
    {
        yield return new TestCaseData("CREATE INDEX ix_v ON voyages (name)", OverStops).SetArgDisplayNames("another column");
        yield return new TestCaseData("CREATE UNIQUE INDEX ix_v ON voyages (stops)", OverStops).SetArgDisplayNames("a unique one");
        yield return new TestCaseData("CREATE INDEX ix_v ON voyages (stops, name)", OverStops).SetArgDisplayNames("one column more");
        yield return new TestCaseData("CREATE INDEX ix_v ON voyages (stops)", OverStopsAndName).SetArgDisplayNames("one column less");
        yield return new TestCaseData("CREATE INDEX ix_v ON voyages (name, stops)", OverStopsAndName).SetArgDisplayNames("another order");
        yield return new TestCaseData("CREATE INDEX ix_v ON voyages (stops DESC)", OverStops).SetArgDisplayNames("another direction");
        yield return new TestCaseData("CREATE UNIQUE INDEX ix_v ON voyages (stops)", OverOpenStops).SetArgDisplayNames("no filter");
    }

    [TestCaseSource(nameof(OtherIndexes))]
    public async Task Another_index_of_the_same_name_is_refused(string existing, Action<IMigrationBuilder> step)
    {
        await PrepareAsync(Voyages);
        await ScalarAsync(existing);

        Assert.That(() => RunAsync(Open(Database, step)), Throws.InstanceOf<MySqlException>().With.Message.Contain("ix_v"));

        Assert.That(await RecordedAsync(), Is.False);
    }

    [Test]
    public async Task A_unique_index_without_the_filter_the_table_has_is_refused()
    {
        await PrepareAsync(migration =>
        {
            Voyages(migration);
            OverOpenStops(migration);
        });

        Assert.That(() => RunAsync(Open(Database, migration => migration.For<Voyage>(voyage =>
                voyage.Index(x => x.Stops, index => index.Unique().Named("ix_v"))))),
            Throws.InstanceOf<MySqlException>().With.Message.Contain("ix_v"));
    }

    [Test]
    public async Task A_unique_index_with_another_filter_is_refused()
    {
        await PrepareAsync(migration =>
        {
            Voyages(migration);
            OverOpenStops(migration);
        });

        Assert.That(() => RunAsync(Open(Database, migration => migration.For<Voyage>(voyage =>
                voyage.Index(x => x.Stops, index => index.Unique().Named("ix_v").Filtered(x => x.Log == "open"))))),
            Throws.InstanceOf<MySqlException>().With.Message.Contain("ix_v"));

        Assert.That(await RecordedAsync(), Is.False);
    }

    [Test]
    public async Task Every_index_an_earlier_run_left_is_passed()
    {
        Action<IMigrationBuilder> indexes = migration => migration.For<Voyage>(voyage => voyage
            .Index(x => x.Name)
            .CompositeIndex(keys => keys.Descending(x => x.Stops).Ascending(x => x.Name))
            .Index(x => x.Stops, index => index.Unique().Named("ux_open").Filtered(x => x.Name != "it's \\ 100%" && !(x.Log == "a" || x.Stops > 3)))
            .Index(x => x.Name, index => index.Named("ix_filtered").Filtered(x => x.Stops > 3)));
        await PrepareAsync(migration =>
        {
            Voyages(migration);
            indexes(migration);
        });

        Assert.That(await RunAsync(Open(Database, indexes)), Is.EqualTo(1));
    }

    [Test]
    public async Task An_index_an_earlier_run_left_on_a_partitioned_table_is_passed()
    {
        await PrepareAsync(Voyages);
        await ScalarAsync("ALTER TABLE voyages PARTITION BY KEY (id) PARTITIONS 4");
        await ScalarAsync("CREATE INDEX ix_v ON voyages (stops)");

        Assert.That(await RunAsync(Open(Database, OverStops)), Is.EqualTo(1));
    }

    [Test]
    public async Task An_index_of_the_same_name_on_another_table_does_not_stand_for_it()
    {
        await PrepareAsync(migration =>
        {
            Voyages(migration);
            migration.For<LegBefore>(leg => leg.EnsureCollection().Index(x => x.Position, index => index.Named("ix_v")));
        });

        Assert.That(await RunAsync(Open(Database, OverStops)), Is.EqualTo(1));

        Assert.That(await AnyAsync(IndexNamed("ix_v") + " AND table_name = 'voyages'"), Is.True);
    }
}

/// <summary>Migrations cut on a real MySQL.</summary>
[TestFixture]
public sealed class MySqlCutMigrationTests : CutMigrationTests
{
    protected override Task<string> NewDatabaseAsync() => MySqlTestServer.NewConnectionStringAsync();

    protected override void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model) =>
        services.AddMySqlDatabase(connectionString, model);
}

/// <summary>Migrations cut on a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbCutMigrationTests : CutMigrationTests
{
    protected override Task<string> NewDatabaseAsync() => MariaDbSuiteServer.NewConnectionStringAsync();

    protected override void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model) =>
        services.AddMariaDbDatabase(connectionString, model);
}
