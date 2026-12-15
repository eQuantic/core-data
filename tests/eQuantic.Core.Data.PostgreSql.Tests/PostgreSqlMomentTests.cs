using eQuantic.Core.Data.Migration;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>The appointments' table.</summary>
[Migration("Moments", 2026, 12, 15, 0, 0, 0)]
public sealed class MomentMigration : Data.Migration.Migration
{
    /// <inheritdoc />
    public override void Up(IMigrationBuilder migration) => MomentSchema.Migrate(migration);
}

/// <summary>Proves, against a real database, that a <see cref="DateTimeOffset" /> member round-trips.</summary>
[TestFixture]
public sealed class PostgreSqlMomentTests : PostgreSqlIntegrationTest
{
    private PostgreSqlTestDatabase _db = null!;

    [SetUp]
    public async Task CreateDatabase() => _db = await NewSchemaAsync();

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    private IServiceScope NewScope() => _db.NewScope();

    [Test]
    public Task A_date_time_offset_member_round_trips() => MomentScenarios.ADateTimeOffsetRoundTrips(NewScope);
}
