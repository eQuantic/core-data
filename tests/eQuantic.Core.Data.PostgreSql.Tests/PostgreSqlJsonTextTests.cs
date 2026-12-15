using eQuantic.Core.Data.PostgreSql.Extensions;
using eQuantic.Core.Data.Migration;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>The settings' table.</summary>
[Migration("JSON text", 2026, 12, 15, 0, 0, 1)]
public sealed class JsonTextMigration : Data.Migration.Migration
{
    /// <inheritdoc />
    public override void Up(IMigrationBuilder migration) => JsonTextSchema.Migrate(migration);
}

/// <summary>Proves, against a real database, that a string member declared stored as JSON is stored as JSON.</summary>
[TestFixture]
public sealed class PostgreSqlJsonTextTests : PostgreSqlIntegrationTest
{
    private PostgreSqlTestDatabase _db = null!;

    [SetUp]
    public async Task CreateDatabase() => _db = await NewSchemaAsync();

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    private IServiceScope NewScope() => _db.NewScope();

    [Test]
    public Task A_json_text_member_round_trips() => JsonTextScenarios.JsonTextRoundTrips(NewScope);

    [Test]
    public Task A_set_based_update_writes_json() => JsonTextScenarios.ASetBasedUpdateWritesJson(NewScope);

    [Test]
    public Task An_upsert_and_a_bulk_insert_write_json() => JsonTextScenarios.AnUpsertAndABulkInsertWriteJson(NewScope);

    [Test]
    public Task What_is_not_json_is_refused() => JsonTextScenarios.WhatIsNotJsonIsRefused(NewScope);

    [Test]
    public void A_member_that_is_not_a_string_is_refused_when_the_model_is_built() =>
        Assert.That(() => new ServiceCollection().AddPostgreSqlDatabase("Host=unused", model => model.Entity<Appointment>(entity => entity.Json(x => x.StartsAt))),
            Throws.InvalidOperationException.With.Message.Contain("'Appointment.StartsAt' is declared stored as JSON"));
}
