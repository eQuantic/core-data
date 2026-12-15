using eQuantic.Core.Data.Migration;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>The queue's table.</summary>
[Migration("Row claims", 2026, 12, 15, 0, 0, 2)]
public sealed class RowClaimMigration : Data.Migration.Migration
{
    /// <inheritdoc />
    public override void Up(IMigrationBuilder migration) => RowClaimSchema.Migrate(migration);
}

/// <summary>Proves, against a real database, that a locking read claims its rows for the transaction.</summary>
[TestFixture]
public sealed class PostgreSqlRowClaimTests : PostgreSqlIntegrationTest
{
    private PostgreSqlTestDatabase _db = null!;

    [SetUp]
    public async Task CreateDatabase() => _db = await NewSchemaAsync();

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    private IServiceScope NewScope() => _db.NewScope();

    [Test]
    public Task Two_claims_never_share_a_row() => RowClaimScenarios.TwoClaimsNeverShareARow(NewScope);

    [Test]
    public Task A_claim_against_held_rows_returns_none_at_once() => RowClaimScenarios.AClaimAgainstHeldRowsReturnsNoneAtOnce(NewScope);

    [Test]
    public Task A_row_lock_on_a_read_that_returns_no_rows_is_refused() =>
        RowClaimScenarios.ARowLockOnAReadThatReturnsNoRowsIsRefused(NewScope);

    [Test]
    public Task A_locking_read_outside_a_transaction_is_refused() => RowClaimScenarios.ALockingReadOutsideATransactionIsRefused(NewScope);
}
