using eQuantic.Core.Data.Migration;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>The mailings' table.</summary>
[Migration("Scalar lists", 2026, 12, 21, 0, 0, 1)]
public sealed class ScalarListMigration : Data.Migration.Migration
{
    /// <inheritdoc />
    public override void Up(IMigrationBuilder migration) => ScalarListSchema.Migrate(migration);
}

/// <summary>Proves, against a real database, that a list of scalars is stored, read and searched as a JSON array in checked text.</summary>
[TestFixture]
public sealed class SqlServerScalarListTests : SqlServerIntegrationTest
{
    private SqlServerTestDatabase _db = null!;

    [SetUp]
    public async Task CreateDatabase() => _db = await NewSchemaAsync();

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    private IServiceScope NewScope() => _db.NewScope();

    [Test]
    public Task Every_scalar_round_trips() => ScalarListScenarios.EveryScalarRoundTrips(NewScope);

    [Test]
    public Task Null_stays_null_and_empty_stays_empty() => ScalarListScenarios.NullStaysNullAndEmptyStaysEmpty(NewScope);

    [Test]
    public Task A_set_based_update_replaces_the_list() => ScalarListScenarios.ASetBasedUpdateReplacesTheList(NewScope);

    [Test]
    public Task Adding_to_a_json_list_in_a_set_based_update_is_refused() => ScalarListScenarios.AddingToAJsonListInASetBasedUpdateIsRefused(NewScope);

    [Test]
    public Task An_upsert_and_a_bulk_insert_write_lists() => ScalarListScenarios.AnUpsertAndABulkInsertWriteLists(NewScope);

    [Test]
    public Task A_projection_and_raw_sql_read_lists() => ScalarListScenarios.AProjectionAndRawSqlReadLists(NewScope);

    [Test]
    public Task An_array_member_takes_contains() => ScalarListScenarios.AnArrayMemberTakesContains(NewScope);

    [Test]
    public Task Text_compares_exactly() => ScalarListScenarios.TextComparesExactly(NewScope);

    [Test]
    public Task A_null_list_matches_neither_the_test_nor_its_negation() => ScalarListScenarios.ANullListMatchesNeitherTheTestNorItsNegation(NewScope);

    [Test]
    public Task Every_scalar_is_found_in_its_list() => ScalarListScenarios.EveryScalarIsFoundInItsList(NewScope);

    [Test]
    public Task What_is_not_a_list_is_not_searched() => ScalarListScenarios.WhatIsNotAListIsNotSearched(NewScope);

    [Test]
    public async Task A_required_list_is_added_with_its_default()
    {
        using var db = await SqlServerTestServer.NewDatabaseAsync(ScalarListScenarios.RegisterPreset);
        await ScalarListScenarios.ARequiredListIsAddedWithItsDefault(db.NewScope);
    }
}
