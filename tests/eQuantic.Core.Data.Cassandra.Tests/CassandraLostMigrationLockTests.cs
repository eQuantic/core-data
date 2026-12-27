using eQuantic.Core.Data.Cassandra.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>A migration run that loses its lease, against a real Cassandra paused for longer than the lease lasts.</summary>
[TestFixture]
public sealed class CassandraLostMigrationLockTests : CassandraIntegrationTest
{
    [Test]
    public async Task A_run_that_loses_the_lock_stops_before_its_next_step()
    {
        using var db = Database();
        await Scenarios(db).TheRunStopsBeforeItsNextStep();
    }

    [Test]
    public async Task A_run_that_loses_the_lock_records_nothing()
    {
        using var db = Database();
        await Scenarios(db).TheRunRecordsNothing();
    }

    [Test]
    public async Task A_step_under_way_when_the_lock_is_lost_is_told_to_stop()
    {
        using var db = Database();
        await Scenarios(db).TheStepUnderWayIsToldToStop();
    }

    private static CassandraTestDatabase Database() => CassandraTestServer.NewDatabase(services =>
    {
        services.AddSingleton(new NamedLockOptions { LeaseDuration = LostMigrationLockScenarios.Lease });
        services.AddCassandraMigrations(source => source.Add<OutlivesItsLockMigration>());
    });

    private static LostMigrationLockScenarios Scenarios(CassandraTestDatabase db) => new(db.NewScope, CassandraTestServer.StallAsync,
        migration => migration.For<Account>(account => account.EnsureCollection()));
}
