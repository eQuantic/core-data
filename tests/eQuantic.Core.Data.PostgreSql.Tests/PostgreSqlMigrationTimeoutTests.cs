using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.MigrationTimeouts.Suite;
using eQuantic.Core.Data.PostgreSql.Extensions;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Migration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>How long a migration waits, against a real PostgreSQL.</summary>
[TestFixture]
public sealed class PostgreSqlMigrationTimeoutTests : MigrationTimeoutSuite
{
    protected override Task<string> NewDatabaseAsync() => PostgreSqlTestServer.NewConnectionStringAsync();

    protected override void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model) =>
        services.AddPostgreSqlDatabase(connectionString, model);

    protected override string WithCommandTimeout(string connectionString, int seconds) =>
        new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = seconds }.ConnectionString;

    protected override string Take(string table) => $"BEGIN; LOCK TABLE {table}";

    protected override string TakeHistoryName => "BEGIN; CREATE TABLE _migrations (id text)";

    protected override string Release => "ROLLBACK";

    protected override string CountIndexes(string name) => $"SELECT COUNT(*) FROM pg_indexes WHERE indexname = '{name}'";

    protected override string SessionId => "SELECT pg_backend_pid()";

    protected override string EndSession(string id) => $"SELECT pg_terminate_backend({id})";

    // A frozen server would show nothing here: Npgsql asks it to cancel, waits until it takes that, and by then has the answer.
    protected override async Task<IAsyncDisposable> HoldCatalogueAsync() =>
        (await HoldAsync("BEGIN; LOCK TABLE pg_catalog.pg_class IN ACCESS EXCLUSIVE MODE", Release)).For(Late);

    // Where the server looks up the function that takes the lock.
    protected override async Task<IAsyncDisposable> HoldLocksAsync() =>
        (await HoldAsync("BEGIN; LOCK TABLE pg_catalog.pg_proc IN ACCESS EXCLUSIVE MODE", Release)).For(Late);

    [Test]
    public async Task What_is_deferred_to_the_commit_waits_as_long()
    {
        await PrepareAsync(migration => migration.For<Cargo>(cargo => cargo.EnsureCollection()));

        // A constraint checked at the commit, whose check takes longer than the connection string allows.
        Assert.That(await RunAsync(Open(WithCommandTimeout(Database, Impatience), migration => migration.Run(async (context, cancellationToken) =>
        {
            foreach (var sql in new[]
                     {
                         $"CREATE FUNCTION slow_check() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep({(int)Late.TotalSeconds}); RETURN NULL; END $$",
                         "CREATE CONSTRAINT TRIGGER slow_check AFTER INSERT ON cargo DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION slow_check()",
                         "INSERT INTO cargo (id, weight) VALUES (gen_random_uuid(), 1)",
                     })
            {
                await using var command = context.AsRelational().CreateCommand(sql);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }))), Is.EqualTo(1));

        Assert.That(await RecordedAsync(), Is.True);
        Assert.That(await AnyAsync("SELECT COUNT(*) FROM cargo"), Is.True);
    }

    [Test]
    public async Task A_deferred_check_that_fails_rolls_the_migration_back()
    {
        await PrepareAsync(migration => migration.For<Cargo>(cargo => cargo.EnsureCollection()));

        Assert.That(() => RunAsync(Open(Database, migration => migration
                .For<Deck>(deck => deck.EnsureCollection())
                .Run(async (context, cancellationToken) =>
                {
                    await using var command = context.AsRelational().CreateCommand(
                        "ALTER TABLE cargo ADD COLUMN deck_id uuid REFERENCES decks (id) DEFERRABLE INITIALLY DEFERRED; " +
                        "INSERT INTO cargo (id, weight, deck_id) VALUES (gen_random_uuid(), 1, gen_random_uuid())");
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }))),
            Throws.InstanceOf<PostgresException>().With.Property(nameof(PostgresException.SqlState)).EqualTo(PostgresErrorCodes.ForeignKeyViolation));

        Assert.That(await RecordedAsync(), Is.False);
        Assert.That(await ScalarAsync("SELECT to_regclass('decks')::text"), Is.EqualTo(DBNull.Value), "the table went with it");
    }
}
