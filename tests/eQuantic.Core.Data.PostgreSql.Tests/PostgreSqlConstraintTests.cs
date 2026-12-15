using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>Proves, against a real database, the model's constraints, composite index options and evolution steps.</summary>
[TestFixture]
public sealed class PostgreSqlConstraintTests : PostgreSqlIntegrationTest
{
    private IDisposable? _db;
    private Func<IServiceScope> _newScope = null!;

    [SetUp]
    public async Task CreateDatabase()
    {
        var db = await PostgreSqlTestServer.NewDatabaseAsync(ConstraintScenarios.Register);
        _db = db;
        _newScope = db.NewScope;
    }

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    [Test]
    public Task A_cascade_deletes_the_dependents() => ConstraintScenarios.ACascadeDeletesTheDependents(_newScope);

    [Test]
    public Task Set_null_keeps_the_dependent() => ConstraintScenarios.SetNullKeepsTheDependent(_newScope);

    [Test]
    public Task A_row_that_points_nowhere_is_refused() => ConstraintScenarios.ARowThatPointsNowhereIsRefused(_newScope);

    [Test]
    public Task A_flush_deletes_dependents_before_their_principal() => ConstraintScenarios.AFlushDeletesDependentsBeforeTheirPrincipal(_newScope);

    [Test]
    public Task A_flush_moves_a_reference_off_a_row_before_deleting_it() =>
        ConstraintScenarios.AFlushMovesAReferenceOffARowBeforeDeletingIt(_newScope);

    [Test]
    public Task A_check_refuses_a_write_that_breaks_it() => ConstraintScenarios.ACheckRefusesAWriteThatBreaksIt(_newScope);

    [Test]
    public Task A_named_filtered_composite_index() => ConstraintScenarios.ANamedFilteredCompositeIndex(_newScope);

    [Test]
    public Task Evolution_steps_hold_on_a_database_created_from_the_newer_model() =>
        ConstraintScenarios.EvolutionStepsHoldOnADatabaseCreatedFromTheNewerModel(_newScope);

    [Test]
    public Task Evolution_steps_still_apply_on_a_database_created_from_the_older_model() =>
        ConstraintScenarios.EvolutionStepsStillApplyOnADatabaseCreatedFromTheOlderModel(_newScope);
}
