using eQuantic.Core.Data.Migration;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>
///     Covers the Cassandra migration runner, executor and history against a real cluster: it creates the declared
///     tables (with their partition/clustering keys and column types) and a single-column secondary index, records
///     what it applied in the <c>schema_migrations</c> table, and is safe to re-run.
/// </summary>
[TestFixture]
public sealed class CassandraMigrationTests : CassandraIntegrationTest
{
    [Test]
    public async Task Runner_creates_the_declared_tables_and_records_history()
    {
        using var db = NewDatabase(typeof(SchemaSetupMigration).Assembly);

        // The setup migration, and the four probes, which declare nothing unless a test arms them.
        var applied = await db.Resolve<IMigrationRunner>().RunAsync();
        Assert.That(applied, Is.EqualTo(5));

        var tables = await TableNames(db);
        Assert.That(tables, Does.Contain("accounts"));
        Assert.That(tables, Does.Contain("readings"));

        var recorded = (await db.Session.ExecuteAsync(new SimpleStatement("SELECT id, title FROM schema_migrations")))
            .Select(row => row.GetValue<string>("title")).ToList();
        Assert.That(recorded, Is.EquivalentTo(new[] { "Cassandra schema setup", "Baseline that changes data", "Race", "Late answers", "Outlives its lock" }));
    }

    [Test]
    public async Task A_keyspace_without_a_history_has_no_applied_migration()
    {
        using var db = NewDatabase(typeof(SchemaSetupMigration).Assembly);

        Assert.That(await db.Resolve<IMigrationHistory>().GetAppliedIdsAsync(), Is.Empty);
        Assert.That(await TableNames(db), Does.Not.Contain("schema_migrations"), "reading it created nothing");
    }

    [Test]
    public async Task Runner_applies_pending_once_then_skips_on_the_second_run()
    {
        using var db = NewDatabase(typeof(SchemaSetupMigration).Assembly);
        var runner = db.Resolve<IMigrationRunner>();

        Assert.That(await runner.RunAsync(), Is.EqualTo(5), "the setup migration, and the four empty probes");
        Assert.That(await runner.RunAsync(), Is.EqualTo(0), "already recorded — nothing to re-apply");
    }

    [Test]
    public async Task Ensure_collection_creates_the_declared_primary_key()
    {
        using var db = NewDatabase(typeof(SchemaSetupMigration).Assembly);
        await db.Resolve<IMigrationRunner>().RunAsync();

        var kinds = (await db.Session.ExecuteAsync(new SimpleStatement(
                "SELECT column_name, kind FROM system_schema.columns WHERE keyspace_name = ? AND table_name = 'readings'",
                db.Keyspace)))
            .ToDictionary(row => row.GetValue<string>("column_name"), row => row.GetValue<string>("kind"));

        Assert.That(kinds["sensorid"], Is.EqualTo("partition_key"));
        Assert.That(kinds["at"], Is.EqualTo("clustering"));
        Assert.That(kinds["value"], Is.EqualTo("regular"));
    }

    [Test]
    public async Task Ensure_index_creates_a_secondary_index()
    {
        using var db = NewDatabase(typeof(SchemaSetupMigration).Assembly);
        await db.Resolve<IMigrationRunner>().RunAsync();

        var indexes = (await db.Session.ExecuteAsync(new SimpleStatement(
                "SELECT index_name FROM system_schema.indexes WHERE keyspace_name = ? AND table_name = 'accounts'",
                db.Keyspace)))
            .Select(row => row.GetValue<string>("index_name"))
            .ToList();

        Assert.That(indexes, Is.Not.Empty, "the migration declared an index on accounts(Owner)");
    }

    private static async Task<List<string>> TableNames(CassandraTestDatabase db) =>
        (await db.Session.ExecuteAsync(new SimpleStatement(
            "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ?", db.Keyspace)))
        .Select(row => row.GetValue<string>("table_name"))
        .ToList();
}
