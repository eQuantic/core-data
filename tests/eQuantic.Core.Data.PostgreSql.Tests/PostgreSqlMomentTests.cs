using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>The appointments' table.</summary>
[Migration("Moments", 2026, 12, 15, 0, 0, 0)]
public sealed class MomentMigration : Data.Migration.Migration
{
    /// <inheritdoc />
    public override void Up(IMigrationBuilder migration)
    {
        MomentSchema.Migrate(migration);
        migration.For<Schedule>(schedule => schedule.EnsureCollection());
    }
}

/// <summary>A list of instants: a <c>timestamptz[]</c>, which only PostgreSQL has among the relational engines.</summary>
public sealed class Schedule : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public List<DateTimeOffset> Reminders { get; set; } = [];

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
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

    [Test]
    public async Task A_list_of_date_time_offsets_round_trips()
    {
        var lisbon = new DateTimeOffset(2026, 12, 15, 10, 30, 0, TimeSpan.FromHours(1));
        var schedule = new Schedule { Reminders = [lisbon, lisbon.AddDays(1)] };

        using (var scope = NewScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Schedule, Guid>>().AddAsync(schedule);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using (var scope = NewScope())
        {
            var read = await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Schedule, Guid>>().GetAsync(schedule.Id);
            Assert.That(read!.Reminders.Select(each => each.UtcDateTime),
                Is.EqualTo(new[] { lisbon.UtcDateTime, lisbon.AddDays(1).UtcDateTime }), "each instant comes back");
        }
    }
}
