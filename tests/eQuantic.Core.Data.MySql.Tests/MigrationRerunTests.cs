using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>What a freight is, stored as its labels.</summary>
[EnumType]
public enum FreightKind
{
    Letter,
    Crate,
}

/// <summary>A row whose table the migrations of these tests evolve, as the model has it now.</summary>
public sealed class Freight : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 40)]
    public string Code { get; set; } = "";

    public int Weight { get; set; }

    [Facet(Length = 60)]
    public string? Note { get; set; }

    [Facet(Length = 60)]
    public string? Holder { get; set; }

    [Facet(Length = 10), DefaultValue("web")]
    public string Channel { get; set; } = "";

    public FreightKind? Kind { get; set; }

    public System.Text.Json.JsonDocument? Payload { get; set; }

    [StoreGenerated]
    public long Number { get; set; }

    [StoreGenerated]
    public DateTime SeenAt { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The freights' table as an older model had it.</summary>
public sealed class FreightBefore : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 20)]
    public string Code { get; set; } = "";

    [Facet(Length = 20)]
    public string Weight { get; set; } = "";

    [Facet(Length = 60)]
    public string? Note { get; set; }

    [Facet(Length = 60)]
    public string? Bearer { get; set; }

    [Facet(Length = 20)]
    public string? Legacy { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A row with everything a model declares about a table: its order, its checks, its references.</summary>
public sealed class Waybill : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid FreightId { get; set; }

    public Guid? IssuerId { get; set; }

    public Guid? ReplacesId { get; set; }

    [Facet(Length = 20)]
    public string Series { get; set; } = "";

    public int Cents { get; set; }

    public bool Used { get; set; }

    [StoreGenerated]
    public long Number { get; set; }

    public FreightKind Kind { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>References the waybills that reference it.</summary>
public sealed class Issuer : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? FirstWaybillId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>References a freight, and declares nothing else.</summary>
public sealed class Seal : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid FreightId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A migration whose steps a test states: every other test database's scan finds it, and records it empty.</summary>
[Migration("Runs again", 2026, 12, 26, 0, 0, 1)]
public sealed class RerunMigration : Data.Migration.Migration
{
    public Action<IMigrationBuilder>? Steps { get; init; }

    public override void Up(IMigrationBuilder migration) => Steps?.Invoke(migration);
}

/// <summary>A step of a migration, by name.</summary>
/// <param name="Name">What the step is.</param>
/// <param name="Declare">Declares it.</param>
public sealed record RerunStep(string Name, Action<IMigrationBuilder> Declare)
{
    public override string ToString() => Name;
}

/// <summary>
///     A migration that made some of its changes and stopped before it was recorded, on the engines that keep them (MySQL and
///     MariaDB commit DDL as it runs). It runs again whole, and the database ends as a run that never stopped leaves it.
/// </summary>
public abstract class MigrationRerunTests
{
    private const string First = "00000000-0000-0000-0000-000000000001";

    private const string Second = "00000000-0000-0000-0000-000000000002";

    private readonly List<ServiceProvider> _providers = [];

    private static readonly RerunStep[] Steps =
    [
        new("EnsureCollection, of a table that references one that was there", migration => migration
            .For<Seal>(seal => seal.EnsureCollection())),
        new("EnsureCollection, of tables that reference each other", migration => migration
            .For<Waybill>(waybill => waybill.EnsureCollection())
            .For<Issuer>(issuer => issuer.EnsureCollection())),
        new("EnsureCollection, the other way around", migration => migration
            .For<Issuer>(issuer => issuer.EnsureCollection())
            .For<Waybill>(waybill => waybill.EnsureCollection())),
        new("EnsureCollection, with an index over a reference", migration => migration
            .For<Issuer>(issuer => issuer.EnsureCollection().Index(x => x.FirstWaybillId, unique: true))
            .For<Waybill>(waybill => waybill.EnsureCollection()
                .Index(x => x.FreightId)
                .CompositeIndex(keys => keys.Ascending(x => x.IssuerId).Descending(x => x.Cents)))),
        new("EnsureCollection, of a table that was there", migration => migration.For<FreightBefore>(freight => freight.EnsureCollection())
            .For<FreightBefore>(freight => freight.Update(x => x.Note == null, set => set.Set(x => x.Note, "none")))),
        Of("Index", freight => freight.Index(x => x.Code)),
        Of("Index, descending", freight => freight.Index(x => x.Note, descending: true)),
        Of("Index, unique and named", freight => freight.Index(x => x.Code, index => index.Unique().Named("ux_code"))),
        Of("Index, unique over a member that may be missing", freight => freight.Index(x => x.Note, unique: true)),
        Of("Index, filtered", freight => freight.Index(x => x.Code, index => index.Filtered(x => x.Note != null))),
        Of("Index, unique with a filter", freight => freight.Index(x => x.Code, index => index.Unique().Filtered(x => x.Note == null))),
        Of("Index, unique with a filter over text", freight => freight.Index(x => x.Code, index => index.Unique().Named("ux_text")
            .Filtered(x => x.Note != "it's \\ 100% \"ação\"" && !(x.Note == "a" || x.Code == "b")))),
        Of("Index, unique with a filter over its own member", freight => freight.Index(x => x.Note, index => index.Unique().Filtered(x => x.Note != null))),
        Of("CompositeIndex", freight => freight.CompositeIndex(keys => keys.Descending(x => x.Code).Ascending(x => x.Note))),
        Of("CompositeIndex, unique with a filter", freight => freight.CompositeIndex(
            keys => keys.Descending(x => x.Code).Ascending(x => x.Note), index => index.Unique().Named("ux_pair").Filtered(x => x.Code != ""))),
        Of("AddField", freight => freight.AddField(x => x.Holder)),
        Of("AddField, required", freight => freight.AddField(x => x.Channel)),
        Of("AddField, stored as its labels", freight => freight.AddField(x => x.Kind)),
        Of("AddField, a document", freight => freight.AddField(x => x.Payload)),
        Of("AddField, the store's next number", freight => freight.AddField(x => x.Number)),
        Of("AddField, then what it takes", freight => freight.AddField(x => x.Holder)
            .Index(x => x.Holder).Update(x => x.Holder == null, set => set.Set(x => x.Holder, "nobody"))),
        Of("DropField", freight => freight.DropField("legacy")),
        Of("RenameField", freight => freight.RenameField("bearer", "holder")),
        Of("RenameField, then its index", freight => freight.RenameField("bearer", "holder").Index(x => x.Holder)),
        Of("ConvertField, to a number", freight => freight.ConvertField(x => x.Weight, MigrationFieldType.String, MigrationFieldType.Int32)),
        Of("ConvertField, to a text", freight => freight.ConvertField(x => x.Code, MigrationFieldType.String, MigrationFieldType.String)),
        Of("ResizeField", freight => freight.ResizeField(x => x.Code)),
        Of("Update", freight => freight.Update(x => x.Code == "a", set => set.Set(x => x.Code, "z"))),
        Of("RenameCollection", freight => freight.RenameCollection("freights", "packages")),
        Of("DropCollection", freight => freight.DropCollection("freights")),
    ];

    /// <summary>A migration of several steps, each of which a run may be the last to make.</summary>
    private static readonly Action<IMigrationBuilder>[] Several =
    [
        migration => migration.For<Waybill>(waybill => waybill.EnsureCollection()),
        migration => migration.For<Waybill>(waybill => waybill.Index(x => x.FreightId)),
        migration => migration.For<Freight>(freight => freight.RenameField("bearer", "holder")),
        migration => migration.For<Freight>(freight => freight.ConvertField(x => x.Weight, MigrationFieldType.String, MigrationFieldType.Int32)),
        migration => migration.For<Freight>(freight => freight.AddField(x => x.Number)),
        migration => migration.For<Freight>(freight => freight.AddField(x => x.Channel)),
        migration => migration.For<Issuer>(issuer => issuer.EnsureCollection()),
        migration => migration.For<Freight>(freight => freight.Index(x => x.Code, index => index.Unique().Named("ux_open").Filtered(x => x.Holder == null))),
        migration => migration.For<Freight>(freight => freight.ResizeField(x => x.Code)),
        migration => migration.For<Freight>(freight => freight.DropField("legacy")),
        migration => migration.For<Waybill>(waybill => waybill.CompositeIndex(keys => keys.Ascending(x => x.Series).Descending(x => x.Cents), unique: true)),
        migration => migration.For<Freight>(freight => freight.Update(x => x.Holder == null, set => set.Set(x => x.Holder, "nobody"))),
    ];

    private static RerunStep Of(string name, Action<ICollectionMigration<Freight>> declare) => new(name, migration => migration.For(declare));

    protected abstract Task<string> NewDatabaseAsync();

    protected abstract void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model);

    [TearDown]
    public void CloseDatabases()
    {
        _providers.ForEach(provider => provider.Dispose());
        _providers.Clear();
    }

    [TestCaseSource(nameof(Steps))]
    public async Task A_migration_stopped_before_it_was_recorded_runs_again_and_ends_as_one_that_never_stopped(RerunStep step)
    {
        var database = await NewFreightsAsync();
        var before = await ContentsAsync(database);
        var stops = true;
        var application = Open(database, migration =>
        {
            step.Declare(migration);
            StopOnce(migration, () => stops, () => stops = false);
        });

        Assert.That(() => RunAsync(application), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await ContentsAsync(database), Is.Not.EqualTo(before), "the step made its change");
        Assert.That(await RecordedAsync(database), Is.False, "and nothing recorded it");

        Assert.That(await RunAsync(application), Is.EqualTo(1));

        Assert.That(await RecordedAsync(database), Is.True);
        Assert.That(await ContentsAsync(database), Is.EqualTo(await UnstoppedAsync(step.Declare)), "as a run that never stopped leaves it");
        Assert.That(await RunAsync(application), Is.Zero, "and nothing is pending any more");
    }

    [Test]
    public async Task A_migration_stopped_after_any_of_its_steps_ends_as_one_that_never_stopped()
    {
        var unstopped = await UnstoppedAsync(migration => Array.ForEach(Several, step => step(migration)));
        var failures = new List<string>();
        for (var last = 0; last < Several.Length; last++)
        {
            var database = await NewFreightsAsync();
            var stops = true;
            var application = Open(database, migration =>
            {
                for (var index = 0; index < Several.Length; index++)
                {
                    Several[index](migration);
                    if (index == last)
                    {
                        StopOnce(migration, () => stops, () => stops = false);
                    }
                }
            });
            Assert.That(() => RunAsync(application), Throws.InstanceOf<OperationCanceledException>());
            await CompareAsync($"after step {last}", application, database);
        }

        // And one that stops after each of them in turn.
        {
            var database = await NewFreightsAsync();
            var made = 0;
            var application = Open(database, migration =>
            {
                for (var index = 0; index < Several.Length; index++)
                {
                    var at = index;
                    Several[index](migration);
                    StopOnce(migration, () => made == at, () => made++);
                }
            });
            for (var attempt = 0; attempt < Several.Length; attempt++)
            {
                Assert.That(() => RunAsync(application), Throws.InstanceOf<OperationCanceledException>(), $"attempt {attempt}");
            }

            await CompareAsync("after each in turn", application, database);
        }

        Assert.That(failures, Is.Empty);

        async Task CompareAsync(string where, ServiceProvider application, string database)
        {
            try
            {
                await RunAsync(application);
                if (await ContentsAsync(database) != unstopped)
                {
                    failures.Add($"{where}: ends different");
                }
            }
            catch (DbException refused)
            {
                failures.Add($"{where}: {refused.Message}");
            }
        }
    }

    [Test]
    public async Task A_table_adopted_from_elsewhere_gets_no_foreign_key_however_often_the_migration_stops()
    {
        var database = await NewFreightsAsync();
        // As another tool left it: the model's columns, and none of its references.
        await ExecuteAsync(database, "CREATE TABLE seals (id char(36) PRIMARY KEY, freight_id char(36) NOT NULL)");
        var stops = true;
        var application = Open(database, migration =>
        {
            migration.For<Seal>(seal => seal.EnsureCollection());
            StopOnce(migration, () => stops, () => stops = false);
        });

        Assert.That(() => RunAsync(application), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await RunAsync(application), Is.EqualTo(1));

        Assert.That(await ContentsAsync(database), Does.Not.Contain("FOREIGN KEY"));
    }

    private static void StopOnce(IMigrationBuilder migration, Func<bool> stops, Action stopped) => migration.Run((_, _) =>
    {
        if (!stops())
        {
            return Task.CompletedTask;
        }

        stopped();
        throw new OperationCanceledException("the process stopped");
    });

    /// <summary>What a database holds after a run of the same steps that nothing stopped.</summary>
    private async Task<string> UnstoppedAsync(Action<IMigrationBuilder> steps)
    {
        var database = await NewFreightsAsync();
        await RunAsync(Open(database, steps));
        return await ContentsAsync(database);
    }

    private static void Model(RelationalModelBuilder model) => model
        .Entity<Freight>(freight => freight.Table("freights"))
        .Entity<FreightBefore>(freight => freight.Table("freights"))
        .Entity<Waybill>(waybill => waybill.Table("waybills")
            .ClusteringKey(x => x.Series)
            .ClusteringKey(x => x.Cents, descending: true)
            .Check("ck_waybills_cents", x => x.Cents > 0)
            .ForeignKey<Freight>(x => x.FreightId, OnDelete.Cascade)
            .ForeignKey<Issuer>(x => x.IssuerId, OnDelete.SetNull)
            .ForeignKey<Waybill>(x => x.ReplacesId))
        .Entity<Seal>(seal => seal.Table("seals").ForeignKey<Freight>(x => x.FreightId, OnDelete.Cascade))
        .Entity<Issuer>(issuer => issuer.Table("issuers").ForeignKey<Waybill>(x => x.FirstWaybillId, OnDelete.Restrict));

    private ServiceProvider Open(string database, Action<IMigrationBuilder> steps)
    {
        var services = new ServiceCollection();
        AddDatabase(services, database, Model);
        services.AddRelationalMigrations(source => source.Add(new RerunMigration { Steps = steps }));
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    private static async Task<int> RunAsync(ServiceProvider application)
    {
        using var scope = application.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IMigrationRunner>().RunAsync();
    }

    /// <summary>A database whose freights an older model created, with two rows.</summary>
    private async Task<string> NewFreightsAsync()
    {
        var database = await NewDatabaseAsync();
        using (var scope = Open(database, _ => { }).CreateScope())
        {
            var builder = new MigrationBuilder();
            builder.For<FreightBefore>(freight => freight.EnsureCollection());
            await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
        }

        await ExecuteAsync(database, "INSERT INTO freights (id, code, weight, note, bearer, legacy) VALUES " +
                                     $"('{First}', 'a', '10', NULL, 'ana', 'x'), ('{Second}', 'b', '20', 'fragile', NULL, NULL)");
        return database;
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new MySqlConnection(database);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> RecordedAsync(string database)
    {
        await using var connection = new MySqlConnection(database);
        await connection.OpenAsync();
        await using var command = new MySqlCommand("SELECT COUNT(*) FROM _migrations", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
    }

    /// <summary>
    ///     Everything a database holds but the migrations' own history: each table as the server states it (its columns, its
    ///     indexes, its constraints), and its rows.
    /// </summary>
    private static async Task<string> ContentsAsync(string database)
    {
        await using var connection = new MySqlConnection(database);
        await connection.OpenAsync();
        var contents = new StringBuilder();
        foreach (var table in (await RowsAsync(connection, "SHOW TABLES")).Where(table => table != "_migrations").Order(StringComparer.Ordinal))
        {
            // The next number a table gives moves with a restated table, and is no part of what the model declares.
            var definition = (await RowsAsync(connection, $"SHOW CREATE TABLE `{table}`")).Single();
            contents.AppendLine(Regex.Replace(definition, @" AUTO_INCREMENT=\d+", "").Replace($"`{connection.Database}`.", ""));
            contents.AppendLine(string.Join("\n", (await RowsAsync(connection, $"SELECT * FROM `{table}`")).Order(StringComparer.Ordinal)));
        }

        return contents.ToString();
    }

    private static async Task<List<string>> RowsAsync(MySqlConnection connection, string sql)
    {
        await using var command = new MySqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? "∅" : reader.GetValue(index))));
        }

        return rows;
    }
}

/// <summary>A migration that runs again on a real MySQL.</summary>
[TestFixture]
public sealed class MySqlMigrationRerunTests : MigrationRerunTests
{
    protected override async Task<string> NewDatabaseAsync()
    {
        MySqlTestServer.EnsureAvailable();
        using var db = await MySqlTestServer.NewDatabaseAsync();
        return new MySqlConnectionStringBuilder(db.ConnectionString) { ConnectionIdleTimeout = 10 }.ConnectionString;
    }

    protected override void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model) =>
        services.AddMySqlDatabase(connectionString, model);
}

/// <summary>A migration that runs again on a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbMigrationRerunTests : MigrationRerunTests
{
    protected override Task<string> NewDatabaseAsync() => MariaDbSuiteServer.NewConnectionStringAsync();

    protected override void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model) =>
        services.AddMariaDbDatabase(connectionString, model);
}
