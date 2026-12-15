using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>Proves, against a real database, a baseline's adoption, a migration's transaction and the runner's lock.</summary>
[TestFixture]
public sealed class PostgreSqlMigrationRunTests : PostgreSqlIntegrationTest
{
    private IDisposable? _db;
    private Func<IServiceScope> _newScope = null!;

    /// <summary>A fresh database with no migration run, and the scenarios' entities in its model.</summary>
    [SetUp]
    public async Task CreateDatabase()
    {
        var db = await PostgreSqlTestServer.NewDatabaseAsync(MigrationRunScenarios.Register);
        _db = db;
        _newScope = db.NewScope;
    }

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    [Test]
    public Task A_baseline_adopts_tables_that_exist() => MigrationRunScenarios.ABaselineAdoptsTablesThatExist(_newScope);

    [Test]
    public Task A_baseline_of_indexes_alone_is_adopted_where_its_tables_exist() =>
        MigrationRunScenarios.ABaselineOfIndexesAloneIsAdoptedWhereItsTablesExist(_newScope);

    [Test]
    public Task A_baseline_runs_where_no_table_exists() => MigrationRunScenarios.ABaselineRunsWhereNoTableExists(_newScope);

    [Test]
    public Task A_baseline_finding_part_of_its_schema_is_refused() => MigrationRunScenarios.ABaselineFindingPartOfItsSchemaIsRefused(_newScope);

    [Test]
    public Task A_baseline_that_changes_data_is_refused() => MigrationRunScenarios.ABaselineThatChangesDataIsRefused(_newScope);

    [Test]
    public Task A_failing_migration_leaves_nothing_where_ddl_is_transactional() =>
        MigrationRunScenarios.AFailingMigrationLeavesNothingWhereDdlIsTransactional(_newScope);

    [Test]
    public Task Two_runners_started_together_apply_each_migration_once() =>
        MigrationRunScenarios.TwoRunnersStartedTogetherApplyEachMigrationOnce(_newScope);
}
