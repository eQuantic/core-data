using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>Proves, against a real database, how text compares, what a size becomes, and what a unique index holds.</summary>
[TestFixture]
public sealed class SqlServerTextAndSizeTests : SqlServerIntegrationTest
{
    private IDisposable? _db;

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    private async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        var db = await SqlServerTestServer.NewDatabaseAsync(register);
        _db = db;
        return db.NewScope;
    }

    [Test]
    public async Task Text_that_differs_by_case_or_accent_is_two_texts() =>
        await TextAndSizeScenarios.TextThatDiffersByCaseOrAccentIsTwoTexts(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task Text_sorts_as_its_comparison_says() =>
        await TextAndSizeScenarios.TextSortsAsItsComparisonSays(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task Text_that_only_looks_the_same_is_another_text() =>
        await TextAndSizeScenarios.TextThatOnlyLooksTheSameIsAnotherText(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task An_upsert_finds_the_text_it_was_given() =>
        await TextAndSizeScenarios.AnUpsertFindsTheTextItWasGiven(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task A_unique_index_keeps_missing_values_apart() =>
        await TextAndSizeScenarios.AUniqueIndexKeepsMissingValuesApart(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task Sizes_the_engine_cannot_keep_are_its_unbounded_types() =>
        await TextAndSizeScenarios.SizesTheEngineCannotKeepAreItsUnboundedTypes(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task The_drift_check_knows_what_the_migrations_create() =>
        await TextAndSizeScenarios.TheDriftCheckKnowsWhatTheMigrationsCreate(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task An_empty_database_has_no_applied_migration() =>
        await TextAndSizeScenarios.AnEmptyDatabaseHasNoAppliedMigration(await NewDatabaseAsync(TextAndSizeScenarios.Register));

    [Test]
    public async Task A_resized_column_takes_its_comparison_and_stays_required() =>
        await TextAndSizeScenarios.AResizedColumnTakesItsComparisonAndStaysRequired(
            await NewDatabaseAsync(TextAndSizeScenarios.RegisterBefore));
}
