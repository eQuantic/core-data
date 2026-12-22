using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>Proves, against a real database, what an index over the rows a filter takes refuses, and what it lets through.</summary>
[TestFixture]
public sealed class PostgreSqlFilteredIndexTests : PostgreSqlIntegrationTest
{
    private IDisposable? _db;

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    private async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        var db = await PostgreSqlTestServer.NewDatabaseAsync(register);
        _db = db;
        return db.NewScope;
    }

    [Test]
    public async Task A_unique_index_compares_the_rows_its_filter_takes() =>
        await FilteredIndexScenarios.AUniqueIndexComparesTheRowsItsFilterTakes(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task A_row_that_stops_matching_the_filter_frees_its_key() =>
        await FilteredIndexScenarios.ARowThatStopsMatchingTheFilterFreesItsKey(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task An_index_is_created_over_the_rows_already_there() =>
        await FilteredIndexScenarios.AnIndexIsCreatedOverTheRowsAlreadyThere(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task What_holds_the_filter_is_no_column_of_the_model() =>
        await FilteredIndexScenarios.WhatHoldsTheFilterIsNoColumnOfTheModel(await NewDatabaseAsync(FilteredIndexScenarios.Register));

    [Test]
    public async Task A_column_under_the_index_is_restated() =>
        await FilteredIndexScenarios.AColumnUnderTheIndexIsRestated(await NewDatabaseAsync(FilteredIndexScenarios.Register));
}
