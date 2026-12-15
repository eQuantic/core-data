using System.Collections.Concurrent;
using System.Data.Common;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Relational.Migration;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>An account of the ledger a baseline adopts.</summary>
public sealed class LedgerAccount : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>An entry of the ledger a baseline adopts.</summary>
public sealed class LedgerEntry : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Account { get; set; } = "";

    public long Cents { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The table a migration that fails creates first.</summary>
public sealed class DoomedRecord : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Note { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     The scenario a test arms. The migrations below declare their steps only while it is armed, and none otherwise: the
///     assembly scan every test database runs finds them too, and records them empty.
/// </summary>
internal sealed class MigrationRunArm(string scenario)
{
    public static readonly AsyncLocal<MigrationRunArm?> Current = new();

    public string Scenario { get; } = scenario;

    /// <summary>How many times each migration's step ran, across every runner of the scenario.</summary>
    public ConcurrentDictionary<string, int> Runs { get; } = new();

    public static bool Armed(string scenario) => Current.Value?.Scenario == scenario;
}

[Migration("Ledger baseline", 2026, 12, 16, 0, 0, 1, Baseline = true)]
public sealed class LedgerBaseline : Data.Migration.Migration
{
    public override void Up(IMigrationBuilder migration)
    {
        if (!MigrationRunArm.Armed("baseline") && !MigrationRunArm.Armed("baseline-with-update"))
        {
            return;
        }

        migration.For<LedgerAccount>(account => account.EnsureCollection());
        migration.For<LedgerEntry>(entry => entry.EnsureCollection().Index(x => x.Account).Index(x => x.Cents));
        if (MigrationRunArm.Armed("baseline-with-update"))
        {
            migration.For<LedgerAccount>(account => account.Update(x => x.Name == "", set => set.Set(x => x.Name, "unnamed")));
        }
    }
}

[Migration("Ledger index baseline", 2026, 12, 16, 0, 0, 6, Baseline = true)]
public sealed class LedgerIndexBaseline : Data.Migration.Migration
{
    public override void Up(IMigrationBuilder migration)
    {
        if (MigrationRunArm.Armed("index-baseline"))
        {
            migration.For<LedgerEntry>(entry => entry.Index(x => x.Account));
        }
    }
}

[Migration("Doomed", 2026, 12, 16, 0, 0, 2)]
public sealed class DoomedMigration : Data.Migration.Migration
{
    public override void Up(IMigrationBuilder migration)
    {
        if (!MigrationRunArm.Armed("doomed"))
        {
            return;
        }

        migration.For<DoomedRecord>(record => record.EnsureCollection());
        migration.Run(async (context, cancellationToken) =>
        {
            // On SQL Server a command outside the migration's transaction is refused: this one is inside it.
            await using var command = context.AsRelational().CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(cancellationToken);
            throw new InvalidOperationException("The doomed migration fails here.");
        });
    }
}

[Migration("Race first", 2026, 12, 16, 0, 0, 3)]
public sealed class RaceFirstMigration : Data.Migration.Migration
{
    public override void Up(IMigrationBuilder migration) => MigrationRunScenarios.SlowStep(migration, "first");
}

[Migration("Race second", 2026, 12, 16, 0, 0, 4)]
public sealed class RaceSecondMigration : Data.Migration.Migration
{
    public override void Up(IMigrationBuilder migration) => MigrationRunScenarios.SlowStep(migration, "second");
}

/// <summary>
///     The migration runner on a shared database: a baseline adopts a schema that exists, a migration runs in one
///     transaction where the engine runs DDL in one, and runners started together apply each migration once. The same on
///     every relational engine.
/// </summary>
internal static class MigrationRunScenarios
{
    internal static void SlowStep(IMigrationBuilder migration, string name)
    {
        if (!MigrationRunArm.Armed("race"))
        {
            return;
        }

        var arm = MigrationRunArm.Current.Value!;
        migration.Run(async (context, cancellationToken) =>
        {
            arm.Runs.AddOrUpdate(name, 1, (_, runs) => runs + 1);
            await using var command = context.AsRelational().CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(cancellationToken);
            // Long enough for a runner started alongside to read the history meanwhile, were nothing to stop it.
            await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
        });
    }

    internal static void Register(IServiceCollection services) =>
        services.AddRelationalModel(model => model
            .Entity<LedgerAccount>(_ => { })
            .Entity<LedgerEntry>(_ => { })
            .Entity<DoomedRecord>(_ => { }));

    private static RelationalMigrationRunner Runner(IServiceScope scope, params Data.Migration.Migration[] migrations)
    {
        var source = new MigrationSource();
        foreach (var migration in migrations)
        {
            source.Add(migration);
        }

        return new RelationalMigrationRunner(scope.ServiceProvider.GetRequiredService<IMigrationExecutor>(),
            scope.ServiceProvider.GetRequiredService<IMigrationHistory>(), [], source);
    }

    /// <summary>Creates tables as another tool would: through the executor, outside the runner and its history.</summary>
    private static Task CreateOutsideAsync(IServiceScope scope, Action<IMigrationBuilder> steps)
    {
        var builder = new MigrationBuilder();
        steps(builder);
        return scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
    }

    private static string TableOf<TEntity>(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<RelationalModel>().For(typeof(TEntity)).TableName;

    private static string IndexOf<TEntity>(IServiceScope scope, string member)
    {
        var configuration = scope.ServiceProvider.GetRequiredService<RelationalModel>().For(typeof(TEntity));
        return $"ix_{configuration.TableName}_{configuration.ColumnFor(member)!.Name}";
    }

    private static async Task<IReadOnlySet<string>> TablesAsync(IServiceScope scope)
    {
        var dialect = scope.ServiceProvider.GetRequiredService<SqlDialect>();
        await using var connection = await scope.ServiceProvider.GetRequiredService<DbDataSource>().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = dialect.IntrospectColumnsSql!;
        await using var reader = await command.ExecuteReaderAsync();
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static async Task<bool> IndexExistsAsync(IServiceScope scope, string index)
    {
        var dialect = scope.ServiceProvider.GetRequiredService<SqlDialect>();
        await using var connection = await scope.ServiceProvider.GetRequiredService<DbDataSource>().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = dialect.System switch
        {
            "postgresql" => $"SELECT COUNT(*) FROM pg_indexes WHERE schemaname = current_schema() AND indexname = '{index}'",
            "mssql" => $"SELECT COUNT(*) FROM sys.indexes WHERE name = '{index}'",
            _ => $"SELECT COUNT(*) FROM information_schema.statistics WHERE table_schema = DATABASE() AND index_name = '{index}'",
        };
        return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
    }

    private static async Task<IReadOnlyCollection<string>> AppliedAsync(IServiceScope scope) =>
        await scope.ServiceProvider.GetRequiredService<IMigrationHistory>().GetAppliedIdsAsync();

    private static string IdOf<TMigration>() =>
        ((MigrationAttribute)Attribute.GetCustomAttribute(typeof(TMigration), typeof(MigrationAttribute))!).Id;

    public static async Task ABaselineAdoptsTablesThatExist(Func<IServiceScope> newScope)
    {
        MigrationRunArm.Current.Value = new MigrationRunArm("baseline");
        using var scope = newScope();
        // What another tool left: both tables, and the account index under the very name the baseline gives it (SQL
        // Server and MySQL have no CREATE INDEX IF NOT EXISTS), but not the cents index.
        await CreateOutsideAsync(scope, migration =>
        {
            migration.For<LedgerAccount>(account => account.EnsureCollection());
            migration.For<LedgerEntry>(entry => entry.EnsureCollection().Index(x => x.Account));
        });

        var applied = await Runner(scope, new LedgerBaseline()).RunAsync();

        Assert.That(applied, Is.EqualTo(1));
        Assert.That(await AppliedAsync(scope), Does.Contain(IdOf<LedgerBaseline>()), "the baseline is recorded");
        Assert.That(await IndexExistsAsync(scope, IndexOf<LedgerEntry>(scope, nameof(LedgerEntry.Cents))), Is.False,
            "an adopted baseline runs none of its steps: the index the schema lacked is not created");
    }

    public static async Task ABaselineOfIndexesAloneIsAdoptedWhereItsTablesExist(Func<IServiceScope> newScope)
    {
        MigrationRunArm.Current.Value = new MigrationRunArm("index-baseline");
        using var scope = newScope();
        // The index exists under the baseline's own name: running it would fail on SQL Server and MySQL.
        await CreateOutsideAsync(scope, migration => migration.For<LedgerEntry>(entry => entry.EnsureCollection().Index(x => x.Account)));

        Assert.That(await Runner(scope, new LedgerIndexBaseline()).RunAsync(), Is.EqualTo(1));
        Assert.That(await AppliedAsync(scope), Does.Contain(IdOf<LedgerIndexBaseline>()));
    }

    public static async Task ABaselineRunsWhereNoTableExists(Func<IServiceScope> newScope)
    {
        MigrationRunArm.Current.Value = new MigrationRunArm("baseline");
        using var scope = newScope();

        var applied = await Runner(scope, new LedgerBaseline()).RunAsync();

        Assert.That(applied, Is.EqualTo(1));
        Assert.That(await TablesAsync(scope), Is.SupersetOf(new[] { TableOf<LedgerAccount>(scope), TableOf<LedgerEntry>(scope) }));
        Assert.That(await IndexExistsAsync(scope, IndexOf<LedgerEntry>(scope, nameof(LedgerEntry.Cents))), Is.True);
        Assert.That(await AppliedAsync(scope), Does.Contain(IdOf<LedgerBaseline>()));
    }

    public static async Task ABaselineFindingPartOfItsSchemaIsRefused(Func<IServiceScope> newScope)
    {
        MigrationRunArm.Current.Value = new MigrationRunArm("baseline");
        using var scope = newScope();
        await CreateOutsideAsync(scope, migration => migration.For<LedgerAccount>(account => account.EnsureCollection()));

        Assert.That(() => Runner(scope, new LedgerBaseline()).RunAsync(),
            Throws.InvalidOperationException
                .With.Message.Contain(TableOf<LedgerAccount>(scope))
                .And.Message.Contain(TableOf<LedgerEntry>(scope)));

        Assert.That(await AppliedAsync(scope), Does.Not.Contain(IdOf<LedgerBaseline>()), "nothing is recorded");
        Assert.That(await TablesAsync(scope), Does.Not.Contain(TableOf<LedgerEntry>(scope)), "nothing is created");
    }

    public static async Task ABaselineThatChangesDataIsRefused(Func<IServiceScope> newScope)
    {
        MigrationRunArm.Current.Value = new MigrationRunArm("baseline-with-update");
        using var scope = newScope();

        Assert.That(() => Runner(scope, new LedgerBaseline()).RunAsync(),
            Throws.InvalidOperationException.With.Message.Contain("holds Update"));

        Assert.That(await TablesAsync(scope), Does.Not.Contain(TableOf<LedgerAccount>(scope)), "no step ran");
        Assert.That(await AppliedAsync(scope), Does.Not.Contain(IdOf<LedgerBaseline>()));
    }

    public static async Task AFailingMigrationLeavesNothingWhereDdlIsTransactional(Func<IServiceScope> newScope)
    {
        MigrationRunArm.Current.Value = new MigrationRunArm("doomed");
        using var scope = newScope();
        var transactional = scope.ServiceProvider.GetRequiredService<SqlDialect>().TransactionalDdl;

        Assert.That(() => Runner(scope, new DoomedMigration()).RunAsync(),
            Throws.InvalidOperationException.With.Message.EqualTo("The doomed migration fails here."),
            "the migration's own failure, not a command refused outside its transaction");

        Assert.That(await AppliedAsync(scope), Does.Not.Contain(IdOf<DoomedMigration>()), "a failed migration is not recorded");
        if (transactional)
        {
            Assert.That(await TablesAsync(scope), Does.Not.Contain(TableOf<DoomedRecord>(scope)),
                "the table the migration created before failing is rolled back with it");
        }
        else
        {
            Assert.That(await TablesAsync(scope), Does.Contain(TableOf<DoomedRecord>(scope)),
                "MySQL and MariaDB commit DDL as it runs");
        }
    }

    public static async Task TwoRunnersStartedTogetherApplyEachMigrationOnce(Func<IServiceScope> newScope)
    {
        var arm = new MigrationRunArm("race");
        MigrationRunArm.Current.Value = arm;
        using var first = newScope();
        using var second = newScope();

        var results = await Task.WhenAll(
            Runner(first, new RaceFirstMigration(), new RaceSecondMigration()).RunAsync(),
            Runner(second, new RaceFirstMigration(), new RaceSecondMigration()).RunAsync());

        Assert.That(results, Is.EquivalentTo(new[] { 2, 0 }), "one runner applies both, the other finds nothing pending");
        Assert.That(arm.Runs, Is.EquivalentTo(new Dictionary<string, int> { ["first"] = 1, ["second"] = 1 }),
            "each migration's step ran once");
        Assert.That(await AppliedAsync(first), Is.SupersetOf(new[] { IdOf<RaceFirstMigration>(), IdOf<RaceSecondMigration>() }));
    }
}
