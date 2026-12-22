using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>Proves, against a real database, the order a commit writes in.</summary>
[TestFixture]
public sealed class PostgreSqlFlushOrderTests : PostgreSqlIntegrationTest
{
    private IDisposable? _db;
    private Func<IServiceScope> _newScope = null!;

    [SetUp]
    public async Task CreateDatabase()
    {
        var db = await PostgreSqlTestServer.NewDatabaseAsync(FlushOrderScenarios.Register);
        _db = db;
        _newScope = db.NewScope;
    }

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    [Test]
    public Task An_insert_waits_for_the_update_that_frees_its_value() => FlushOrderScenarios.AnInsertWaitsForTheUpdateThatFreesItsValue(_newScope);

    [Test]
    public Task An_insert_waits_for_the_delete_that_frees_its_value() => FlushOrderScenarios.AnInsertWaitsForTheDeleteThatFreesItsValue(_newScope);

    [Test]
    public Task A_filtered_value_is_freed_before_it_is_taken() => FlushOrderScenarios.AFilteredValueIsFreedBeforeItIsTaken(_newScope);

    [Test]
    public Task The_rows_that_reference_a_waiting_insert_wait_with_it() => FlushOrderScenarios.TheRowsThatReferenceAWaitingInsertWaitWithIt(_newScope);

    [Test]
    public Task An_update_that_needs_the_new_row_runs_after_it() => FlushOrderScenarios.AnUpdateThatNeedsTheNewRowRunsAfterIt(_newScope);

    [Test]
    public Task A_row_is_replaced_and_the_old_one_deleted() => FlushOrderScenarios.ARowIsReplacedAndTheOldOneDeleted(_newScope);

    [Test]
    public Task A_row_added_and_then_modified_in_one_commit() => FlushOrderScenarios.ARowAddedAndThenModifiedInOneCommit(_newScope);

    [Test]
    public Task Two_rows_that_exchange_a_value_are_refused() => FlushOrderScenarios.TwoRowsThatExchangeAValueAreRefused(_newScope);

    [Test]
    public Task A_taken_value_nothing_frees_is_refused_plainly() => FlushOrderScenarios.ATakenValueNothingFreesIsRefusedPlainly(_newScope);
}
